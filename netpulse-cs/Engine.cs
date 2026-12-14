using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NetPulse
{
    public sealed class InterfaceInfo
    {
        public string Name, Desc, Category, Status;
        public int IfIndex;
        public int SpeedMbps;
        public double BytesIn, BytesOut;
        public string[] IPv4 = Array.Empty<string>();
        /// <summary>归一化后的物理网卡标识，用于把 WFP/虚拟绑定层合并回同一块物理网卡。</summary>
        public string PhysicalKey = "";
        /// <summary>被合并进来的绑定层数量（>1 表示这是聚合行）。</summary>
        public int Bindings = 1;
    }

    public sealed class ThroughputRow
    {
        public string Name, Desc, Category, Status;
        public int IfIndex, SpeedMbps;
        public double DownBps, UpBps;
        /// <summary>合并了多少个绑定层（>1 表示这块网卡在系统里有多个过滤驱动绑定）。</summary>
        public int Bindings = 1;
    }

    public sealed class ProbeResult
    {
        public string Key, Name, Kind, Type, Ip;
        public int RttMs = -2;      // -2 = 待测，-1 = 失败，>0 = 成功
        public bool Pending => RttMs == -2;
        public bool Ok => RttMs >= 0;
        /// <summary>该目标最近 30 次的丢包率（%）。</summary>
        public double LossPct;
        /// <summary>整段历史一次都没通（大概率被墙/下线），不计入丢包统计。</summary>
        public bool Dead;
    }

    public sealed class RouteDetail
    {
        public string Key, Ip, IfName, Category;
        public int IfIndex;
        public bool ViaTunnel;
    }

    public sealed class WifiInfo
    {
        public bool Available, Connected;
        public string Ssid = "", Bssid = "", Band = "", Radio = "", Reason = "";
        public int SignalPct, Rssi, Channel;
        public double RxMbps, TxMbps;
    }

    public sealed class ProcConn
    {
        public int Pid, Count, ProxyPort;
        public string Name = "";
        public string[] Peers = Array.Empty<string>();
        public double DownBps, UpBps;
        public bool IsProxy, ViaProxy;
    }

    public sealed class ProxyInfo
    {
        public string Mode = "direct", IeServer = "", PacUrl = "", Effective = "";
        public bool IeEnabled, HasTunnel, ProxyActive;
        public string[] Listening = Array.Empty<string>();
        public string TunIfDesc = "";
        public double TunRatio;
        public string RouteMode = "direct";
    }

    public sealed class Stats
    {
        public double RttNow, MinRtt, MedRtt, Jitter, LossPct, Retrans;
        public int WanOk, LanOk;
    }

    public sealed class Sample
    {
        public DateTime At;
        public long UptimeSec;
        public InterfaceInfo[] Interfaces = Array.Empty<InterfaceInfo>();
        public InterfaceInfo ActiveIface;
        public ThroughputRow[] ThroughputRows = Array.Empty<ThroughputRow>();
        public double PhysDown, PhysUp, AllDown, AllUp;
        public List<ProbeResult> Probes = new List<ProbeResult>();
        public List<RouteDetail> RouteDetail = new List<RouteDetail>();
        public string Gateway = "";
        public int DefaultIfIndex;
        public ProxyInfo Proxy = new ProxyInfo();
        public bool IsDown;
        public int OutageCount;
        public string LastOutageText = "";
        public string Health = "unknown";
        public List<string> HealthReasons = new List<string>();
        public Stats Stats = new Stats();
        public int ProbeAgeMs;
        public bool Elevated;
        public WifiInfo Wifi = new WifiInfo();
        public List<ProcConn> Connections = new List<ProcConn>();
        public bool TrafficAvailable;
        public Dictionary<int, Native.IfErrorInfo> IfErrors = new Dictionary<int, Native.IfErrorInfo>();
    }

    /// <summary>后台探针线程：界面只读快照，永远不会被网络卡住。</summary>
    public sealed class Prober : IDisposable
    {
        private readonly object _lock = new object();
        private string[] _specs = Array.Empty<string>();
        private int[] _latest = Array.Empty<int>();
        private long _latestTicks;
        private readonly int _timeoutMs, _intervalMs;
        private Thread _thread;
        private volatile bool _running;

        public Prober(int timeoutMs, int intervalMs)
        {
            _timeoutMs = timeoutMs;
            _intervalMs = intervalMs;
        }

        public void SetTargets(string[] specs)
        {
            lock (_lock)
            {
                _specs = specs ?? Array.Empty<string>();
                var arr = new int[_specs.Length];
                for (int i = 0; i < arr.Length; i++) arr[i] = -2;   // 待测
                _latest = arr;
                _latestTicks = 0;
            }
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "NetPulse-Prober", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        public void Dispose()
        {
            _running = false;
            try { _thread?.Join(500); } catch { }
        }

        private void Loop()
        {
            while (_running)
            {
                string[] specs;
                lock (_lock) specs = _specs;

                var res = new int[specs.Length];
                if (specs.Length > 0)
                {
                    Parallel.For(0, specs.Length, i =>
                    {
                        try
                        {
                            string[] p = specs[i].Split('|');
                            if (p[0] == "T") res[i] = Native.TcpProbe(p[1], int.Parse(p[2]), int.Parse(p[3]), _timeoutMs);
                            else if (p[0] == "D") res[i] = Native.DnsProbe(p[1], p[2], _timeoutMs);
                            else res[i] = -1;
                        }
                        catch { res[i] = -1; }
                    });
                }

                lock (_lock)
                {
                    if (_latest.Length != res.Length) _latest = new int[res.Length];
                    Array.Copy(res, _latest, res.Length);
                    _latestTicks = DateTime.UtcNow.Ticks;
                }

                int slept = 0;
                while (_running && slept < _intervalMs)
                {
                    Thread.Sleep(50);
                    slept += 50;
                }
            }
        }

        public int[] Snapshot(out int ageMs)
        {
            lock (_lock)
            {
                var copy = new int[_latest.Length];
                Array.Copy(_latest, copy, _latest.Length);
                ageMs = _latestTicks == 0
                    ? int.MaxValue
                    : (int)((DateTime.UtcNow.Ticks - _latestTicks) / TimeSpan.TicksPerMillisecond);
                return copy;
            }
        }
    }

    public sealed class Engine : IDisposable
    {
        /// <summary>探针目标：来自 %LOCALAPPDATA%\NetPulse\probes.ini，用户可编辑。</summary>
        private List<ProbeSpec> _specs = new List<ProbeSpec>();



        /// <summary>解析域名到 IPv4，失败返回 null。结果缓存 10 分钟，避免每次采样都查 DNS。</summary>
        private readonly Dictionary<string, (string Ip, DateTime At)> _dnsCache
            = new Dictionary<string, (string, DateTime)>(StringComparer.OrdinalIgnoreCase);

        private string ResolveHost(string host)
        {
            if (_dnsCache.TryGetValue(host, out var c) && (DateTime.Now - c.At).TotalMinutes < 10)
                return c.Ip;
            try
            {
                var ip = Dns.GetHostAddresses(host)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ip != null)
                {
                    var s = ip.ToString();
                    _dnsCache[host] = (s, DateTime.Now);
                    return s;
                }
            }
            catch { }
            return null;
        }

        private static readonly int[] ProxyPorts = { 7890, 7891, 7897, 1080, 10808, 10809, 2080, 2081, 8889, 20171, 6152 };

        private readonly Prober _prober = new Prober(900, 1000);
        private readonly TrafficTracker _traffic = new TrafficTracker();
        private readonly DateTime _startedAt = DateTime.Now;

        private readonly List<(string Key, string Name, string Kind, string Type, string Ip, int Port, string Spec)> _targets
            = new List<(string, string, string, string, string, int, string)>();

        private DateTime _targetAge = DateTime.MinValue;
        private readonly Dictionary<string, (double In, double Out)> _prevBytes = new Dictionary<string, (double, double)>();
        // 用 Stopwatch 而不是 DateTime：系统对时/时区调整会让 DateTime 跳变，
        // 一次跳 1 秒就能把速率算成两倍或零。
        private long _prevTs;

        // 基线窗口：5 分钟（1 Hz）+ 时间戳，用来跳过断档后再算抖动
        private readonly Queue<(double Rtt, DateTime At)> _rttHist = new Queue<(double, DateTime)>();

        // 每个探针最近 30 次的成败与 RTT —— 丢包要按"探针次"统计，
        // 而不是"这一秒所有探针是否全灭"（旧口径会把 10% 丢包显示成 0%）。
        private readonly Dictionary<string, Queue<(bool Ok, double Rtt)>> _probeHist
            = new Dictionary<string, Queue<(bool, double)>>();

        // 健康度迟滞：原始判定要连续 N 次一致才切换颜色，避免一秒一变闪眼
        private string _displayHealth = "unknown", _rawHealth = "unknown";
        private int _rawStreak;

        private long[] _lastTcp;
        private DateTime _lastTcpAt = DateTime.MinValue;
        private double _retransPct;

        private bool _isDown;
        private int _dropStreak;
        private readonly List<(DateTime Start, DateTime? End, double Seconds)> _outages = new List<(DateTime, DateTime?, double)>();
        private string _lastHealth = "unknown";
        private readonly Dictionary<string, string> _linkState = new Dictionary<string, string>();



        private DateTime _elevAge = DateTime.MinValue;
        private DateTime _connAge = DateTime.MinValue;
        private WifiInfo _wifi = new WifiInfo();
        private List<ProcConn> _conns = new List<ProcConn>();
        private List<Native.TcpConn> _rawConns = new List<Native.TcpConn>();
        private HashSet<int> _proxyPids = new HashSet<int>();
        private HashSet<int> _activeProxyPorts = new HashSet<int>(ProxyPorts);
        private readonly Dictionary<int, (string Name, DateTime At)> _procNameCache = new Dictionary<int, (string, DateTime)>();
        private readonly Dictionary<int, (double Down, double Up, bool ViaProxy, int ProxyPort, DateTime At)> _recentRates
            = new Dictionary<int, (double, double, bool, int, DateTime)>();
        private Dictionary<int, Native.IfErrorInfo> _ifErrors = new Dictionary<int, Native.IfErrorInfo>();

        private static readonly Regex ProxyProcRx = new Regex(
            @"FlClash|clash|mihomo|sing-box|v2ray|xray|nekoray|nekobox|hysteria|ss-local|shadowsocks|naive|tuic",
            RegexOptions.IgnoreCase);

        public Engine()
        {
            _specs = ProbeConfig.Load();
            _prober.Start();
            _traffic.SetProxyPorts(_activeProxyPorts);
            _traffic.Start();
        }

        /// <summary>用户改完 probes.ini 后调用：立刻按新列表重建探针。</summary>
        public void ReloadProbes()
        {
            _specs = ProbeConfig.Load();
            _probeHist.Clear();
            _targets.Clear();
            _targetAge = DateTime.MinValue;
            UpdateTargets(force: true);
        }

        public void Dispose()
        {
            _prober.Dispose();
            _traffic.Dispose();
        }

        /// <summary>
        /// 归一化物理网卡标识。
        /// Windows 上同一块网卡会以多个绑定层出现：
        ///   "WLAN" / "WLAN-WFP Native MAC Layer LightWeight Filter-0000"
        ///   / "WLAN-Virtual WiFi Filter Driver-0000" / "WLAN-Native WiFi Filter Driver-0000"
        /// 它们的字节计数完全相同，逐行显示会导致同一份流量被重复计数。
        ///
        /// 旧实现是"砍掉第一个 '-' 之后的所有内容"，遇到名字自带连字符的网卡就出事：
        /// "Wi-Fi" 会被砍成 "wi"，"Wi-Fi" 和 "Wi-Fi 2" 会并成一块、只算一块的流量。
        /// 现在只剥掉已知的过滤器后缀，名字本身的连字符保留。
        /// </summary>
        private static readonly string[] FilterTokens =
        {
            "-WFP Native MAC Layer", "-WFP 802.3 MAC Layer", "-Virtual WiFi Filter Driver",
            "-Native WiFi Filter Driver", "-Npcap Packet Driver", "-VirtualBox NDIS Light-Weight Filter",
            "-QoS Packet Scheduler", "-Hyper-V Virtual Switch Extension Filter",
            "-Virtual Filtering Platform"
        };

        private static string StripFilterLayer(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            int cut = -1;
            foreach (var t in FilterTokens)
            {
                int i = s.IndexOf(t, StringComparison.OrdinalIgnoreCase);
                if (i >= 0 && (cut < 0 || i < cut)) cut = i;
            }
            return cut > 0 ? s.Substring(0, cut).Trim() : s.Trim();
        }

        private static string PhysicalKeyOf(string name, string desc)
        {
            string s = StripFilterLayer(name);
            if (string.IsNullOrWhiteSpace(s)) s = StripFilterLayer(desc);
            return s.ToLowerInvariant();
        }
        // ================= 发现 =================

        // 隧道类：aTrust / 深信服 / EasyConnect 是国内校园网 VPN 的常见实现，
        // 之前漏了它们 → 被归到 "other"，界面上完全看不见（实测本机 aTrust Tunnel）。
        private static readonly Regex TunnelRx = new Regex(
            @"Wintun|WireGuard|Tailscale|TAP-Windows|OpenVPN|sing-box|mihomo|Clash|Netch|" +
            @"aTrust|Sangfor|EasyConnect|SSL VPN|深信服|IPsec|SoftEther|AnyConnect",
            RegexOptions.IgnoreCase);

        // 虚拟类：WAN Miniport 是系统内置的拨号端口，它们不是物理网卡，
        // 一旦被当成 ethernet 混进"物理吞吐"，数字会凭空多一份。
        private static readonly Regex VirtualRx = new Regex(
            @"VMware|Hyper-V|VirtualBox|vEthernet|Npcap|Wi-Fi Direct|WAN Miniport|Virtual Adapter|Loopback",
            RegexOptions.IgnoreCase);

        private static readonly Regex WirelessRx = new Regex(@"Wi-Fi|Wireless|802\.11", RegexOptions.IgnoreCase);

        private static List<InterfaceInfo> GetInterfaces()
        {
            var list = new List<InterfaceInfo>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                string d = n.Description ?? "";
                string cat = "other";
                if (TunnelRx.IsMatch(d)) cat = "tunnel";
                else if (VirtualRx.IsMatch(d)) cat = "virtual";
                else if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) cat = "wifi";
                else if (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet) cat = "ethernet";
                else if (WirelessRx.IsMatch(d)) cat = "wifi";

                int speed = 0;
                try
                {
                    long sp = n.Speed;
                    if (sp > 0 && sp < 1000000000000000000L) speed = (int)(sp / 1000000);
                }
                catch { }

                // .NET 没有 GetIPv6Statistics；GetIPStatistics 已含 IPv4（且 IPv6 流量也会计入网卡计数）
                // 注意：GetIPv4Statistics() 每次都会新建实例并打一次 GetIfEntry2，
                // 所以只取一次对象、读两个属性，别写成两次调用（每秒 60+ 网卡就是 120 次 P/Invoke）。
                double bin = 0, bout = 0;
                try { var s4 = n.GetIPv4Statistics(); bin = s4.BytesReceived; bout = s4.BytesSent; } catch { }

                int idx = -1;
                string[] ips = Array.Empty<string>();
                try
                {
                    var props = n.GetIPProperties();
                    idx = props.GetIPv4Properties()?.Index ?? -1;
                    ips = props.UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.Address.ToString()).ToArray();
                }
                catch { }

                list.Add(new InterfaceInfo
                {
                    Name = n.Name, Desc = d, Category = cat, Status = n.OperationalStatus.ToString(),
                    IfIndex = idx, SpeedMbps = speed, BytesIn = bin, BytesOut = bout, IPv4 = ips,
                    PhysicalKey = PhysicalKeyOf(n.Name, d)
                });
            }
            return list;
        }

        private static ProxyInfo GetProxy()
        {
            var p = new ProxyInfo();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (k != null)
                    {
                        p.IeEnabled = Convert.ToInt32(k.GetValue("ProxyEnable") ?? 0) == 1;
                        p.IeServer = k.GetValue("ProxyServer") as string ?? "";
                        p.PacUrl = k.GetValue("AutoConfigURL") as string ?? "";
                    }
                }
            }
            catch { }

            try
            {
                var wp = WebRequest.GetSystemWebProxy();
                var u = wp.GetProxy(new Uri("http://netpulse-probe.example"));
                if (u != null && !u.AbsoluteUri.Contains("netpulse-probe.example"))
                    p.Effective = u.AbsoluteUri;
            }
            catch { }

            var open = new List<string>();
            try
            {
                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                open = listeners
                    .Where(l => l.Address.Equals(IPAddress.Loopback) || l.Address.Equals(IPAddress.Any))
                    .Select(l => l.Port)
                    .Where(port => ProxyPorts.Contains(port))
                    .Distinct().OrderBy(x => x)
                    .Select(x => x.ToString()).ToList();
            }
            catch { }

            p.Listening = open.ToArray();
            if (!string.IsNullOrEmpty(p.Effective)) p.Mode = "system-proxy";
            else if (!string.IsNullOrEmpty(p.PacUrl)) p.Mode = "pac";
            else if (open.Count > 0) p.Mode = "local-port";
            else p.Mode = "direct";

            return p;
        }

        // ================= 目标选择 =================

        private void UpdateTargets(bool force = false)
        {
            if (!force && _targets.Count > 0 && (DateTime.Now - _targetAge).TotalSeconds < 300) return;

            var list = new List<(string, string, string, string, string, int, string)>();

            // 自动值：网关 / 系统 DNS，只有配置里写了 gateway / auto 才会用到
            var best = Native.DefaultRoutes().OrderBy(r => r.Metric).FirstOrDefault();
            string gateway = best.Gateway;

            string localDns = null;
            try
            {
                var dns4 = new List<string>();
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up) continue;
                    try
                    {
                        dns4.AddRange(n.GetIPProperties().DnsAddresses
                            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("127."))
                            .Select(a => a.ToString()));
                    }
                    catch { }
                }
                localDns = dns4.Distinct().FirstOrDefault();
            }
            catch { }

            // 按用户配置建目标；域名在这里解析一次，之后 5 分钟内复用（缓存 10 分钟）
            int idx = 0;
            foreach (var s in _specs)
            {
                string host = s.Host ?? "";
                if (s.Type == "ARP" && (host.Length == 0 || host.Equals("gateway", StringComparison.OrdinalIgnoreCase)
                                                       || host.Equals("auto", StringComparison.OrdinalIgnoreCase)))
                    host = gateway;
                else if (s.Type == "DNS" && (host.Length == 0 || host.Equals("auto", StringComparison.OrdinalIgnoreCase)))
                    host = localDns;

                if (string.IsNullOrWhiteSpace(host)) continue;

                string ip = host;
                if (!IPAddress.TryParse(host, out _))
                {
                    ip = ResolveHost(host);
                    if (ip == null) continue;   // 解析不出来就跳过这一条，不占用探针预算
                }

                string spec = s.Type == "ARP" ? null
                    : s.Type == "DNS" ? $"D|{ip}|{(string.IsNullOrWhiteSpace(s.Query) ? "www.baidu.com" : s.Query)}"
                    : $"T|{ip}|{s.Port}|0";

                string key = "u" + idx++;
                list.Add((key, s.Name, s.Kind, s.Type, ip, s.Port, spec));
            }

            _targets.Clear();
            _targets.AddRange(list);
            _targetAge = DateTime.Now;
            _prober.SetTargets(_targets.Where(t => t.Spec != null).Select(t => t.Spec).ToArray());
        }
        // ================= 提权数据（5 秒一次）=================

        private void RefreshElevated()
        {
            if ((DateTime.Now - _elevAge).TotalSeconds < 5) return;
            _elevAge = DateTime.Now;

            try { _wifi = WifiProbe.Read(); } catch { }
            try { _ifErrors = Native.InterfaceErrors(); } catch { }
        }

        private void RefreshConnections(ProxyInfo proxy, double dt)
        {
            var now = DateTime.Now;

            // 动态收集代理端口（默认列表 + IE 系统代理端口 + 正在监听的代理端口）
            var ports = new HashSet<int>(ProxyPorts);
            ParseProxyPorts(proxy.IeServer, ports);
            ParseProxyPorts(proxy.Effective, ports);
            if (proxy.Listening != null)
            {
                foreach (var s in proxy.Listening)
                    if (int.TryParse(s, out int lp) && lp > 0) ports.Add(lp);
            }
            _activeProxyPorts = ports;
            _traffic.SetProxyPorts(ports);

            // 每 2 秒刷新一次 TCP 连接表与监听 PID
            if ((now - _connAge).TotalSeconds >= 2)
            {
                _connAge = now;
                try
                {
                    _rawConns = Native.EstablishedConnections();
                    var listeners = Native.ListeningTcpPorts();
                    var pPids = new HashSet<int>();
                    foreach (var l in listeners)
                    {
                        if (ports.Contains(l.Port)) pPids.Add(l.Pid);
                    }
                    foreach (var c in _rawConns)
                    {
                        if (pPids.Contains(c.Pid)) continue;
                        string name = SafeProcName(c.Pid);
                        if (ProxyProcRx.IsMatch(name)) pPids.Add(c.Pid);
                    }
                    _proxyPids = pPids;
                }
                catch { _rawConns = new List<Native.TcpConn>(); }
            }

            // 合并 ETW 实时字节速率（每秒）
            if (_traffic.Available && dt > 0.15)
            {
                var deltas = _traffic.DrainDeltas();
                foreach (var kv in deltas)
                {
                    int pid = kv.Key;
                    var f = kv.Value;
                    bool isProxy = _proxyPids.Contains(pid) || ProxyProcRx.IsMatch(SafeProcName(pid));
                    if (isProxy) _proxyPids.Add(pid);

                    double dn = isProxy ? f.DirectDown / dt : (f.DirectDown + f.ProxyDown) / dt;
                    double up = isProxy ? f.DirectUp / dt : (f.DirectUp + f.ProxyUp) / dt;
                    bool viaProxy = !isProxy && (f.ProxyDown > 0 || f.ProxyUp > 0);
                    _recentRates[pid] = (dn, up, viaProxy, f.ProxyPort, now);
                }

                // 清理超过 3 秒无流量的进程速率，避免字典无限增长
                var expired = new List<int>();
                foreach (var kv in _recentRates)
                    if ((now - kv.Value.At).TotalSeconds > 3) expired.Add(kv.Key);
                foreach (int pid in expired) _recentRates.Remove(pid);
            }

            // 按 PID 聚合连接数与流量
            var byPid = new Dictionary<int, ProcConn>();
            foreach (var c in _rawConns)
            {
                bool isProxy = _proxyPids.Contains(c.Pid);
                if (isProxy)
                {
                    // 代理内核：忽略本机软件连进来的回环 accept 连接，只看它真正往外的连接
                    if (c.IsLoopback && ports.Contains(c.LocalPort)) continue;
                }
                else
                {
                    // 普通软件：保留外网连接 + 连向本机代理端口（如 127.0.0.1:7890）的连接；忽略无关本地 IPC
                    bool toProxy = c.IsLoopback && ports.Contains(c.RemotePort);
                    if (c.IsLoopback && !toProxy) continue;
                }

                if (!byPid.TryGetValue(c.Pid, out var pc))
                {
                    pc = new ProcConn
                    {
                        Pid = c.Pid,
                        Name = SafeProcName(c.Pid),
                        IsProxy = isProxy
                    };
                    byPid[c.Pid] = pc;
                }
                pc.Count++;
                if (!isProxy && c.IsLoopback && ports.Contains(c.RemotePort))
                {
                    pc.ViaProxy = true;
                    if (pc.ProxyPort == 0) pc.ProxyPort = c.RemotePort;
                }
            }

            // 填充 Peers（只取代表性远端 IP）
            foreach (var g in _rawConns.GroupBy(x => x.Pid))
            {
                if (!byPid.TryGetValue(g.Key, out var pc)) continue;
                pc.Peers = g
                    .Where(x => !(pc.IsProxy && x.IsLoopback && ports.Contains(x.LocalPort)))
                    .Where(x => !(!pc.IsProxy && x.IsLoopback && !ports.Contains(x.RemotePort)))
                    .Select(x => (!pc.IsProxy && x.IsLoopback && ports.Contains(x.RemotePort)) ? $"proxy:{x.RemotePort}" : x.RemoteIp)
                    .Distinct()
                    .Take(3)
                    .ToArray();
            }

            // 把有实时 ETW 流量但连接刚好关闭的短连接进程也并进来
            foreach (var kv in _recentRates)
            {
                int pid = kv.Key;
                var r = kv.Value;
                if (r.Down + r.Up < 1) continue;
                if (!byPid.TryGetValue(pid, out var pc))
                {
                    bool isProxy = _proxyPids.Contains(pid) || ProxyProcRx.IsMatch(SafeProcName(pid));
                    pc = new ProcConn
                    {
                        Pid = pid,
                        Name = SafeProcName(pid),
                        IsProxy = isProxy,
                        Peers = r.ViaProxy && r.ProxyPort > 0 ? new[] { $"proxy:{r.ProxyPort}" } : Array.Empty<string>()
                    };
                    byPid[pid] = pc;
                }
                pc.DownBps = r.Down;
                pc.UpBps = r.Up;
                if (r.ViaProxy)
                {
                    pc.ViaProxy = true;
                    if (pc.ProxyPort == 0) pc.ProxyPort = r.ProxyPort;
                }
            }

            // 排序策略：优先展示真正发出流量的普通软件，代理内核排在后面，避免把真实软件挤出榜单
            var apps = byPid.Values
                .Where(x => !x.IsProxy)
                .OrderByDescending(x => x.DownBps + x.UpBps)
                .ThenByDescending(x => x.Count)
                .Take(6)
                .ToList();

            var proxies = byPid.Values
                .Where(x => x.IsProxy)
                .OrderByDescending(x => x.DownBps + x.UpBps)
                .ThenByDescending(x => x.Count)
                .Take(2)
                .ToList();

            apps.AddRange(proxies);
            _conns = apps;
        }

        private static void ParseProxyPorts(string text, HashSet<int> ports)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            foreach (Match m in Regex.Matches(text, @":(\d{2,5})\b"))
            {
                if (int.TryParse(m.Groups[1].Value, out int p) && p > 0 && p <= 65535)
                    ports.Add(p);
            }
        }

        private string SafeProcName(int pid)
        {
            var now = DateTime.Now;
            if (_procNameCache.TryGetValue(pid, out var cached) && (now - cached.At).TotalSeconds < 30)
                return cached.Name;

            string name = $"pid {pid}";
            try
            {
                using (var p = Process.GetProcessById(pid))
                    name = p.ProcessName;
            }
            catch { }

            if (_procNameCache.Count > 512)
            {
                var stale = _procNameCache.Where(kv => (now - kv.Value.At).TotalSeconds >= 30).Select(kv => kv.Key).ToList();
                foreach (int k in stale) _procNameCache.Remove(k);
                if (_procNameCache.Count > 512) _procNameCache.Clear();
            }
            _procNameCache[pid] = (name, now);
            return name;
        }

        // ================= 采样 =================

        public Sample Capture()
        {
            var now = DateTime.Now;
            UpdateTargets();
            RefreshElevated();

            var ifs = GetInterfaces();
            var proxy = GetProxy();

            // 吞吐：用单调时钟算采样间隔
            long tsNow = Stopwatch.GetTimestamp();
            double dt = _prevTs == 0 ? 0 : (double)(tsNow - _prevTs) / Stopwatch.Frequency;
            _prevTs = tsNow;

            RefreshConnections(proxy, dt);

            // 先算出每个绑定层的速率
            var perBinding = new List<(InterfaceInfo Ifc, double Down, double Up)>();
            foreach (var i in ifs)
            {
                double dn = 0, up = 0;
                if (dt > 0.15 && _prevBytes.TryGetValue(i.Name, out var prev))
                {
                    dn = Math.Max(0, (i.BytesIn - prev.In) / dt);
                    up = Math.Max(0, (i.BytesOut - prev.Out) / dt);
                }
                _prevBytes[i.Name] = (i.BytesIn, i.BytesOut);
                perBinding.Add((i, dn, up));
            }
            if (_prevBytes.Count > ifs.Count + 16)
            {
                var alive = new HashSet<string>(ifs.Select(x => x.Name));
                foreach (var k in _prevBytes.Keys.Where(k => !alive.Contains(k)).ToList())
                    _prevBytes.Remove(k);
            }

            // 再按物理网卡合并。
            // 同一块网卡的 WFP / Virtual WiFi / Native WiFi 等绑定层字节计数完全一致，
            // 逐层累加会让总速率翻好几倍 —— 这里只取每块物理网卡的一个代表值。
            var rows = new List<ThroughputRow>();
            double pDown = 0, pUp = 0, aDown = 0, aUp = 0;
            foreach (var grp in perBinding.GroupBy(x => x.Ifc.PhysicalKey, StringComparer.OrdinalIgnoreCase))
            {
                // 代表层：优先选名字最短的（通常就是 "WLAN" 本身，而不是 "-WFP Native..."）
                var rep = grp.OrderBy(x => x.Ifc.Name.Length).First();
                double dn = rep.Down, up = rep.Up;
                int bindings = grp.Count();

                if (rep.Ifc.Status == "Up")
                {
                    aDown += dn; aUp += up;
                    if (rep.Ifc.Category == "wifi" || rep.Ifc.Category == "ethernet") { pDown += dn; pUp += up; }
                }
                rows.Add(new ThroughputRow
                {
                    Name = rep.Ifc.Name, Desc = rep.Ifc.Desc, Category = rep.Ifc.Category, Status = rep.Ifc.Status,
                    IfIndex = rep.Ifc.IfIndex, SpeedMbps = rep.Ifc.SpeedMbps, DownBps = dn, UpBps = up,
                    Bindings = bindings
                });
                // 让所有绑定层共用代表层的物理键，便于上层判断
                foreach (var b in grp) b.Ifc.Bindings = bindings;
            }

            // TCP 重传
            var cur = Native.TcpStats();
            if (_lastTcp != null && (now - _lastTcpAt).TotalSeconds > 0.2)
            {
                long dOut = cur[1] - _lastTcp[1];
                long dRe = cur[2] - _lastTcp[2];
                // GetTcpStatistics 是 32 位计数，长时间跑会回绕；负差值直接丢掉这一轮
                if (dOut > 0 && dRe >= 0) _retransPct = Math.Round((double)dRe / dOut * 100, 2);
            }
            _lastTcp = cur;
            _lastTcpAt = now;

            // 探针
            var probeRaw = _prober.Snapshot(out int age);
            var specKeys = _targets.Where(t => t.Spec != null).Select(t => t.Key).ToArray();
            var map = new Dictionary<string, int>();
            for (int i = 0; i < specKeys.Length && i < probeRaw.Length; i++) map[specKeys[i]] = probeRaw[i];

            var probes = new List<ProbeResult>();
            foreach (var t in _targets)
            {
                var pr = new ProbeResult { Key = t.Key, Name = t.Name, Kind = t.Kind, Type = t.Type, Ip = t.Ip };
                if (t.Type == "ARP")
                {
                    bool ok = Native.ArpReachable(t.Ip);
                    pr.RttMs = ok ? 1 : -1;
                }
                else pr.RttMs = map.TryGetValue(t.Key, out int v) ? v : -2;
                probes.Add(pr);
            }

            var known = probes.Where(p => !p.Pending).ToList();

            // 断线判定
            bool arpOk = known.Any(p => p.Type == "ARP" && p.Ok);
            var wan = known.Where(p => p.Kind is "cn" or "intl").ToList();
            int wanOk = wan.Count(p => p.Ok);
            var lan = known.Where(p => p.Kind == "lan").ToList();
            int lanOk = lan.Count(p => p.Ok);

            bool isDown = false;
            if (known.Count > 0)
            {
                if (lan.Count > 0 && lanOk == 0 && wanOk == 0) isDown = true;
                else if (wan.Count > 0 && wanOk == 0 && !arpOk) isDown = true;
            }

            if (isDown)
            {
                _dropStreak++;
                if (_dropStreak == 2)
                {
                    _isDown = true;
                    _outages.Add((now.AddSeconds(-1), null, 0));
                    if (_outages.Count > 1000) _outages.RemoveAt(0);
                }
                else if (_dropStreak > 2 && _outages.Count > 0)
                {
                    var o = _outages[_outages.Count - 1];
                    _outages[_outages.Count - 1] = (o.Start, o.End, Math.Round((DateTime.Now - o.Start).TotalSeconds, 1));
                }
            }
            else
            {
                if (_isDown && _outages.Count > 0)
                {
                    var o = _outages[_outages.Count - 1];
                    _outages[_outages.Count - 1] = (o.Start, now, Math.Round((now - o.Start).TotalSeconds, 1));
                }
                _dropStreak = 0;
                _isDown = false;
            }

            // ---- 每个探针最近 30 次成败：丢包按"探针次"统计 ----
            // 旧口径是"这一秒所有探针是否全灭"，6 个目标里丢 1 个根本看不出来，
            // 实际 10% 丢包会显示 0%。
            foreach (var p in probes)
            {
                if (p.Pending) continue;
                if (!_probeHist.TryGetValue(p.Key, out var q))
                    _probeHist[p.Key] = q = new Queue<(bool, double)>();
                q.Enqueue((p.Ok, p.Ok ? p.RttMs : 0));
                while (q.Count > 30) q.Dequeue();
                p.LossPct = q.Count > 0 ? Math.Round(q.Count(x => !x.Ok) * 100.0 / q.Count, 0) : 0;
                // 连续 8 次一次没通：判定为"这个目标本身不可达"，而不是"链路在丢包"。
                // 否则一个被墙的 IP 就能把整条链路标成红的，纯属误报。
                p.Dead = q.Count >= 8 && q.All(x => !x.Ok);
            }

            int histN = 0, histFail = 0, deadCount = 0;
            foreach (var q in _probeHist.Values)
            {
                if (q.Count >= 8 && q.All(x => !x.Ok)) { deadCount++; continue; }
                histN += q.Count;
                histFail += q.Count(x => !x.Ok);
            }
            double lossPct = histN > 0 ? Math.Round(histFail * 100.0 / histN, 1) : 0;

            // ---- RTT 基线 ----
            // 固定追踪一个稳定目标（公网 DNS 223.5.5.5）以保证历史可比。
            // 基线取 P10 而不是最小值：最小值会被"一次好运"永久钉死，
            // 之后常态就被算成"抬高 150%"，颜色永远停在拥塞。
            var baselineProbe = known.FirstOrDefault(p => p.Type == "DNS" && p.Kind == "cn" && p.Ok)
                             ?? known.FirstOrDefault(p => p.Kind == "cn" && p.Type == "TCP" && p.Ok)
                             ?? known.FirstOrDefault(p => p.Ok && p.Type != "ARP");

            // 展示用的当前 RTT 是所有公网目标的平均（更能反映整体体验）
            var primary = known.Where(p => p.Kind is "cn" or "intl" && p.Type != "ARP" && p.Ok).ToList();
            if (primary.Count == 0) primary = known.Where(p => p.Key == "dns" && p.Ok).ToList();
            double rttNow = primary.Count > 0 ? primary.Average(p => p.RttMs) : 0;

            if (baselineProbe != null && baselineProbe.RttMs > 0)
            {
                _rttHist.Enqueue((baselineProbe.RttMs, now));
                while (_rttHist.Count > 300) _rttHist.Dequeue();   // 5 分钟窗口
            }

            var arr = _rttHist.ToArray();
            double baseRtt = 0, medRtt = 0, jitter = 0;
            if (arr.Length >= 10)
            {
                var vals = arr.Select(x => x.Rtt).OrderBy(x => x).ToArray();
                baseRtt = vals[Math.Min(vals.Length - 1, (int)Math.Floor(vals.Length * 0.10))];
                medRtt = vals[vals.Length / 2];

                // 抖动只算相邻样本，并跳过断档：间隔 > 2.5s 的两点中间没采样，
                // 差值里混着"网络变了"而不是"抖动"。
                double sum = 0; int pairs = 0;
                for (int i = 1; i < arr.Length; i++)
                {
                    if ((arr[i].At - arr[i - 1].At).TotalSeconds > 2.5) continue;
                    sum += Math.Abs(arr[i].Rtt - arr[i - 1].Rtt);
                    pairs++;
                }
                if (pairs > 0) jitter = sum / pairs;
            }

            // ---- 健康度 ----
            string raw = "healthy";
            var reasons = new List<string>();
            if (_isDown) { raw = "down"; reasons.Add("已经断线"); }
            else if (arr.Length < 15) { raw = "unknown"; reasons.Add("正在建立基线"); }
            else
            {
                if (medRtt > 0 && baseRtt > 0)
                {
                    double inflate = (medRtt - baseRtt) / Math.Max(1, baseRtt);
                    if (inflate >= 1.0) { raw = "congested"; reasons.Add($"RTT 中位数 {medRtt:N0}ms，基线 {baseRtt:N0}ms（高 {inflate:P0}）"); }
                    else if (inflate >= 0.5) { raw = "loaded"; reasons.Add($"RTT 比基线高 {inflate:P0}"); }
                }
                if (jitter > 50)
                {
                    if (raw == "healthy") raw = "unstable";
                    reasons.Add($"抖动 {jitter:N0} ms");
                }
                if (lossPct >= 10)
                {
                    if (raw is "healthy" or "loaded" or "unstable") raw = "lossy";
                    reasons.Add($"探针丢包 {lossPct:N1}%");
                }
                if (_retransPct >= 8)
                {
                    if (raw is "healthy" or "loaded") raw = "lossy";
                    reasons.Add($"TCP 重传 {_retransPct:N1}%");
                }
                if (deadCount > 0)
                    reasons.Add($"{deadCount} 个目标一直不通（不计入丢包，见探针列表）");
                if (raw == "healthy" && pDown + pUp > 200 * 1024)
                    reasons.Add($"正在传输 {FmtRate(pDown)}↓ / {FmtRate(pUp)}↑");
            }

            // 迟滞：同向结果连续 3 次才换色，避免状态灯一秒一变；断线立即生效
            if (raw == _rawHealth) _rawStreak++;
            else { _rawHealth = raw; _rawStreak = 1; }
            string health = (_rawStreak >= 3 || raw == "down" || _displayHealth == "unknown") ? raw : _displayHealth;
            _displayHealth = health;
            _lastHealth = health;

            // 出口网卡
            var bestRoute = Native.DefaultRoutes().OrderBy(r => r.Metric).FirstOrDefault();
            InterfaceInfo gwIface = null;
            if (bestRoute.Gateway != null)
                gwIface = ifs.FirstOrDefault(i => i.IfIndex == bestRoute.IfIndex);
            if (gwIface == null)
                gwIface = ifs.FirstOrDefault(i => i.Status == "Up" && (i.Category == "wifi" || i.Category == "ethernet"));

            // 隧道分流
            var tunnelIdx = ifs.Where(i => i.Category == "tunnel" && i.Status == "Up")
                               .ToDictionary(i => i.IfIndex, i => i.Name);
            var routeDetail = new List<RouteDetail>();
            int tunCount = 0, wanCount = 0;
            foreach (var p in wan)
            {
                int idx2 = Native.BestRouteIfIndex(p.Ip);
                bool viaTun = tunnelIdx.ContainsKey(idx2);
                wanCount++;
                if (viaTun) tunCount++;
                var iface = ifs.FirstOrDefault(i => i.IfIndex == idx2);
                routeDetail.Add(new RouteDetail
                {
                    Key = p.Key, Ip = p.Ip, IfIndex = idx2,
                    IfName = iface?.Name ?? "", Category = iface?.Category ?? "", ViaTunnel = viaTun
                });
            }

            proxy.HasTunnel = tunCount > 0;
            proxy.TunRatio = wanCount > 0 ? Math.Round((double)tunCount / wanCount, 2) : 0;
            proxy.TunIfDesc = string.Join(",", routeDetail.Where(r => r.ViaTunnel).Select(r => r.IfName).Distinct());
            proxy.ProxyActive = proxy.Mode != "direct";

            if (proxy.ProxyActive && wanCount > 0)
                proxy.RouteMode = tunCount == wanCount ? "global" : tunCount > 0 ? "rule" : "direct-out";
            else if (tunCount > 0) proxy.RouteMode = "tun-only";
            else proxy.RouteMode = "direct";

            string lastOutage = "";
            if (_outages.Count > 0)
            {
                var o = _outages[_outages.Count - 1];
                string dur = o.End.HasValue ? $"{o.Seconds:N1}s" : "进行中";
                lastOutage = $"累计 {_outages.Count} 次 · 最近 {o.Start:HH:mm:ss} 断 {dur}";
            }

            return new Sample
            {
                At = now,
                UptimeSec = (long)(now - _startedAt).TotalSeconds,
                Interfaces = ifs.ToArray(),
                ActiveIface = gwIface,
                ThroughputRows = rows.ToArray(),
                PhysDown = pDown, PhysUp = pUp, AllDown = aDown, AllUp = aUp,
                Probes = probes,
                RouteDetail = routeDetail,
                Gateway = bestRoute.Gateway ?? "",
                DefaultIfIndex = bestRoute.IfIndex,
                Proxy = proxy,
                IsDown = _isDown,
                OutageCount = _outages.Count,
                LastOutageText = lastOutage,
                Health = health,
                HealthReasons = reasons,
                ProbeAgeMs = age,
                Elevated = WifiProbe.IsElevated,
                Wifi = _wifi,
                Connections = _conns,
                TrafficAvailable = _traffic.Available,
                IfErrors = _ifErrors,
                Stats = new Stats
                {
                    RttNow = Math.Round(rttNow, 1),
                    MinRtt = Math.Round(baseRtt, 1),   // 现在这个字段装的是 P10 基线
                    MedRtt = Math.Round(medRtt, 1),
                    Jitter = Math.Round(jitter, 1),
                    LossPct = lossPct,
                    Retrans = _retransPct,
                    WanOk = wanOk,
                    LanOk = lanOk
                }
            };
        }

        internal static string FmtRate(double bps)
        {
            if (bps >= 1048576) return $"{bps / 1048576:N1} MB/s";
            if (bps >= 1024) return $"{bps / 1024:N0} KB/s";
            return $"{bps:N0} B/s";
        }

        /// <summary>清空基线 / 丢包 / 断线历史（界面上那个"重置"）。</summary>
        public void ResetStats()
        {
            _rttHist.Clear();
            _probeHist.Clear();
            _outages.Clear();
            _retransPct = 0;
            _displayHealth = "unknown";
            _rawHealth = "unknown";
            _rawStreak = 0;
            _dropStreak = 0;
            _isDown = false;
            _lastTcp = null;
        }
    }
}
