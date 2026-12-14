using System;
using System.Collections.Generic;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace NetPulse
{
    /// <summary>
    /// 基于 Windows ETW (SystemTraceProvider / TcpIp + UdpIp) 的零轮询进程级流量统计。
    /// 需要管理员权限；若未提权或系统不支持，会静默降级为 Available = false，不影响主流程。
    ///
    /// 重点解决代理场景（如 FlClash 7890 系统代理）：
    /// 区分「发往外网的流量」与「发往本机代理端口（127.0.0.1:7890 / ::1:7890）的流量」，
    /// 从而在开着系统代理时依然能看到每个软件各自的真实上下行速率，而不是只看到代理内核。
    /// </summary>
    public sealed class TrafficTracker : IDisposable
    {
        private const string SessionName = "NetPulse-NetTrace";

        // SystemTraceControlGuid: {9e814aad-3204-11d2-9a82-006008a86939}
        private static readonly Guid SystemTraceControlGuid = new Guid("9e814aad-3204-11d2-9a82-006008a86939");
        private static readonly Guid TcpIpGuid = new Guid("9a280ac0-c8e0-11d1-84e2-00c04fb998a2");
        private static readonly Guid UdpIpGuid = new Guid("bf3a50c5-a9c9-4988-a005-2df0b7c80f80");

        private const uint EVENT_TRACE_FLAG_NETWORK_TCPIP = 0x00010000;
        private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
        private const uint EVENT_TRACE_SYSTEM_LOGGER_MODE = 0x02000000;
        private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
        private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
        private const uint EVENT_TRACE_CONTROL_STOP = 1;
        private const ulong INVALID_TRACE_HANDLE = ulong.MaxValue;

        [StructLayout(LayoutKind.Sequential)]
        private struct WNODE_HEADER
        {
            public uint BufferSize;
            public uint ProviderId;
            public ulong HistoricalContext;
            public long TimeStamp;
            public Guid Guid;
            public uint ClientContext;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE_PROPERTIES
        {
            public WNODE_HEADER Wnode;
            public uint BufferSize;
            public uint MinimumBuffers;
            public uint MaximumBuffers;
            public uint MaximumFileSize;
            public uint LogFileMode;
            public uint FlushTimer;
            public uint EnableFlags;
            public int AgeLimit;
            public uint NumberOfBuffers;
            public uint FreeBuffers;
            public uint EventsLost;
            public uint BuffersWritten;
            public uint LogBuffersLost;
            public uint RealTimeBuffersLost;
            public IntPtr LoggerThreadId;
            public uint LogFileNameOffset;
            public uint LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_DESCRIPTOR
        {
            public ushort Id;
            public byte Version;
            public byte Channel;
            public byte Level;
            public byte Opcode;
            public ushort Task;
            public ulong Keyword;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_HEADER
        {
            public ushort Size;
            public ushort HeaderType;
            public ushort Flags;
            public ushort EventProperty;
            public uint ThreadId;
            public uint ProcessId;
            public long TimeStamp;
            public Guid ProviderId;
            public EVENT_DESCRIPTOR EventDescriptor;
            public uint KernelTime;
            public uint UserTime;
            public Guid ActivityId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_RECORD
        {
            public EVENT_HEADER EventHeader;
            public uint BufferContext;
            public ushort ExtendedDataCount;
            public ushort UserDataLength;
            public IntPtr ExtendedData;
            public IntPtr UserData;
            public IntPtr UserContext;
        }

        private delegate void EventRecordCallback(ref EVENT_RECORD eventRecord);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct EVENT_TRACE_LOGFILEW
        {
            public IntPtr LogFileName;
            public IntPtr LoggerName;
            public long CurrentTime;
            public uint BuffersRead;
            public uint ProcessTraceMode;
            // EVENT_TRACE (88 bytes on x64):
            //   EVENT_TRACE_HEADER (48 bytes) + InstanceId(4) + ParentInstanceId(4) + ParentGuid(16) + MofData(8) + MofLength(4) + ClientContext(4) = 88 bytes
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 88)]
            public byte[] CurrentEvent;
            // TRACE_LOGFILE_HEADER (280 bytes on x64)
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 280)]
            public byte[] LogfileHeader;
            public IntPtr BufferCallback;
            public uint BufferSize;
            public uint Filled;
            public uint EventsLost;
            public EventRecordCallback EventRecordCallback;
            public uint IsKernelTrace;
            public IntPtr Context;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int StartTraceW(out ulong sessionHandle, string sessionName, IntPtr properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int ControlTraceW(ulong sessionHandle, string sessionName, IntPtr properties, uint controlCode);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

        [DllImport("advapi32.dll")]
        private static extern int ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll")]
        private static extern int CloseTrace(ulong traceHandle);

        public sealed class PidFlow
        {
            public long DirectDown;
            public long DirectUp;
            public long ProxyDown;
            public long ProxyUp;
            public int ProxyPort;
            public long LastSeenTick;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<int, PidFlow> _accum = new Dictionary<int, PidFlow>();
        private HashSet<int> _proxyPorts = new HashSet<int>();
        private ulong _sessionHandle;
        private ulong _traceHandle = INVALID_TRACE_HANDLE;
        private Thread _thread;
        private volatile bool _running;
        private EventRecordCallback _callbackKeepAlive;

        public bool Available { get; private set; }

        public void SetProxyPorts(IEnumerable<int> ports)
        {
            var next = new HashSet<int>(ports);
            lock (_lock) _proxyPorts = next;
        }

        public void Start()
        {
            if (_running) return;
            try
            {
                StopExistingSession();

                int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
                int totalSize = propsSize + 512;
                IntPtr pProps = Marshal.AllocHGlobal(totalSize);
                try
                {
                    ZeroMem(pProps, totalSize);
                    var props = new EVENT_TRACE_PROPERTIES
                    {
                        Wnode = new WNODE_HEADER
                        {
                            BufferSize = (uint)totalSize,
                            Guid = SystemTraceControlGuid,
                            ClientContext = 1,
                            Flags = WNODE_FLAG_TRACED_GUID
                        },
                        BufferSize = 64,
                        MinimumBuffers = 2,
                        MaximumBuffers = 16,
                        LogFileMode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE,
                        FlushTimer = 1,
                        EnableFlags = EVENT_TRACE_FLAG_NETWORK_TCPIP,
                        LoggerNameOffset = (uint)propsSize
                    };
                    Marshal.StructureToPtr(props, pProps, false);

                    int rc = StartTraceW(out _sessionHandle, SessionName, pProps);
                    if (rc != 0)
                    {
                        Available = false;
                        return;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pProps);
                }

                _callbackKeepAlive = OnEventRecord;
                IntPtr loggerNamePtr = Marshal.StringToHGlobalUni(SessionName);
                var logfile = new EVENT_TRACE_LOGFILEW
                {
                    LoggerName = loggerNamePtr,
                    ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                    CurrentEvent = new byte[88],
                    LogfileHeader = new byte[280],
                    EventRecordCallback = _callbackKeepAlive
                };

                _traceHandle = OpenTraceW(ref logfile);
                Marshal.FreeHGlobal(loggerNamePtr);

                if (_traceHandle == INVALID_TRACE_HANDLE)
                {
                    StopSession();
                    Available = false;
                    return;
                }

                _running = true;
                Available = true;
                _thread = new Thread(TraceLoop)
                {
                    IsBackground = true,
                    Name = "NetPulse-ETW",
                    Priority = ThreadPriority.BelowNormal
                };
                _thread.Start();
            }
            catch
            {
                Available = false;
                StopSession();
            }
        }

        private void TraceLoop()
        {
            try
            {
                ProcessTrace(new[] { _traceHandle }, 1, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
        }

        private void OnEventRecord(ref EVENT_RECORD rec)
        {
            if (!_running) return;
            var prov = rec.EventHeader.ProviderId;
            if (prov != TcpIpGuid && prov != UdpIpGuid) return;

            byte op = rec.EventHeader.EventDescriptor.Opcode;
            bool isSend;
            bool isV6;
            if (op == 10) { isSend = true; isV6 = false; }
            else if (op == 11) { isSend = false; isV6 = false; }
            else if (op == 26) { isSend = true; isV6 = true; }
            else if (op == 27) { isSend = false; isV6 = true; }
            else return;

            int minLen = isV6 ? 44 : 20;
            if (rec.UserData == IntPtr.Zero || rec.UserDataLength < minLen) return;

            int pid = Marshal.ReadInt32(rec.UserData, 0);
            int size = Marshal.ReadInt32(rec.UserData, 4);
            if (pid <= 0 || size <= 0) return;

            bool isLoopback;
            int dport, sport;
            if (!isV6)
            {
                uint daddr = (uint)Marshal.ReadInt32(rec.UserData, 8);
                uint saddr = (uint)Marshal.ReadInt32(rec.UserData, 12);
                // 127.0.0.0/8 in network byte order: first byte is lowest byte in little-endian uint
                isLoopback = (daddr & 0xFF) == 127 || (saddr & 0xFF) == 127;
                dport = Ntohs((ushort)Marshal.ReadInt16(rec.UserData, 16));
                sport = Ntohs((ushort)Marshal.ReadInt16(rec.UserData, 18));
            }
            else
            {
                isLoopback = IsV6Loopback(rec.UserData, 8) || IsV6Loopback(rec.UserData, 24);
                dport = Ntohs((ushort)Marshal.ReadInt16(rec.UserData, 40));
                sport = Ntohs((ushort)Marshal.ReadInt16(rec.UserData, 42));
            }

            long nowTick = Environment.TickCount64;
            lock (_lock)
            {
                int matchedProxyPort = 0;
                if (isLoopback)
                {
                    if (_proxyPorts.Contains(dport)) matchedProxyPort = dport;
                    else if (_proxyPorts.Contains(sport)) matchedProxyPort = sport;
                    else return; // 纯本地回环 IPC，不计入网络流量
                }

                if (!_accum.TryGetValue(pid, out var f))
                {
                    f = new PidFlow();
                    _accum[pid] = f;
                }
                f.LastSeenTick = nowTick;

                if (isLoopback)
                {
                    if (isSend) f.ProxyUp += size;
                    else f.ProxyDown += size;
                    if (matchedProxyPort > 0) f.ProxyPort = matchedProxyPort;
                }
                else
                {
                    if (isSend) f.DirectUp += size;
                    else f.DirectDown += size;
                }
            }
        }

        /// <summary>取出自上次调用以来各 PID 的字节增量并清零计数器。</summary>
        public Dictionary<int, PidFlow> DrainDeltas()
        {
            var res = new Dictionary<int, PidFlow>();
            long now = Environment.TickCount64;
            lock (_lock)
            {
                var stale = new List<int>();
                foreach (var kv in _accum)
                {
                    var f = kv.Value;
                    if (f.DirectDown > 0 || f.DirectUp > 0 || f.ProxyDown > 0 || f.ProxyUp > 0)
                    {
                        res[kv.Key] = new PidFlow
                        {
                            DirectDown = f.DirectDown,
                            DirectUp = f.DirectUp,
                            ProxyDown = f.ProxyDown,
                            ProxyUp = f.ProxyUp,
                            ProxyPort = f.ProxyPort,
                            LastSeenTick = f.LastSeenTick
                        };
                        f.DirectDown = f.DirectUp = f.ProxyDown = f.ProxyUp = 0;
                    }
                    else if (now - f.LastSeenTick > 30000)
                    {
                        stale.Add(kv.Key);
                    }
                }
                foreach (int pid in stale) _accum.Remove(pid);
            }
            return res;
        }

        private static int Ntohs(ushort v) => ((v & 0xFF) << 8) | ((v >> 8) & 0xFF);

        private static bool IsV6Loopback(IntPtr basePtr, int offset)
        {
            // ::1 or ::ffff:127.x.x.x
            long hi = Marshal.ReadInt64(basePtr, offset);
            long lo = Marshal.ReadInt64(basePtr, offset + 8);
            // In memory (big-endian): ::1 has hi == 0 and lo == 0x0100000000000000 (little-endian)
            if (hi == 0 && lo == 0x0100000000000000L) return true;
            // ::ffff:127.0.0.1 -> bytes 10..11 = FF FF, byte 12 = 127
            if (hi == 0 && (lo & 0xFFFFFFFFL) == 0xFFFF0000L && Marshal.ReadByte(basePtr, offset + 12) == 127)
                return true;
            return false;
        }

        private static void ZeroMem(IntPtr ptr, int len)
        {
            for (int i = 0; i < len; i += 8)
            {
                if (i + 8 <= len) Marshal.WriteInt64(ptr, i, 0);
                else for (int j = i; j < len; j++) Marshal.WriteByte(ptr, j, 0);
            }
        }

        private static void StopExistingSession()
        {
            int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
            int totalSize = propsSize + 512;
            IntPtr pProps = Marshal.AllocHGlobal(totalSize);
            try
            {
                ZeroMem(pProps, totalSize);
                var props = new EVENT_TRACE_PROPERTIES
                {
                    Wnode = new WNODE_HEADER { BufferSize = (uint)totalSize },
                    LoggerNameOffset = (uint)propsSize
                };
                Marshal.StructureToPtr(props, pProps, false);
                ControlTraceW(0, SessionName, pProps, EVENT_TRACE_CONTROL_STOP);
            }
            catch { }
            finally { Marshal.FreeHGlobal(pProps); }
        }

        private void StopSession()
        {
            if (_sessionHandle != 0)
            {
                int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
                int totalSize = propsSize + 512;
                IntPtr pProps = Marshal.AllocHGlobal(totalSize);
                try
                {
                    ZeroMem(pProps, totalSize);
                    var props = new EVENT_TRACE_PROPERTIES
                    {
                        Wnode = new WNODE_HEADER { BufferSize = (uint)totalSize },
                        LoggerNameOffset = (uint)propsSize
                    };
                    Marshal.StructureToPtr(props, pProps, false);
                    ControlTraceW(_sessionHandle, SessionName, pProps, EVENT_TRACE_CONTROL_STOP);
                }
                catch { }
                finally { Marshal.FreeHGlobal(pProps); }
                _sessionHandle = 0;
            }
        }

        public void Dispose()
        {
            _running = false;
            if (_traceHandle != INVALID_TRACE_HANDLE)
            {
                try { CloseTrace(_traceHandle); } catch { }
                _traceHandle = INVALID_TRACE_HANDLE;
            }
            StopSession();
            try { _thread?.Join(500); } catch { }
        }
    }
}
