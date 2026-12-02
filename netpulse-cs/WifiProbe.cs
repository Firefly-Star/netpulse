using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace NetPulse
{
    /// <summary>
    /// netsh wlan show interfaces 的解析。
    ///
    /// 编码坑（实测）：
    ///   管道捕获      → GBK 字节
    ///   重定向到文件  → UTF-8 字节
    ///   英文系统      → 英文输出，中文字段消失
    ///
    /// 注意：.NET (Core) 默认不带 GBK，`Encoding.GetEncoding(936)` 会抛
    /// NotSupportedException —— 之前这一行直接把整个 Read() 炸掉，异常又被
    /// 上层 catch 吞了，结果就是"无线那一行凭空消失"，连原因都不显示。
    /// 现在改成 P/Invoke MultiByteToWideChar 解码，不依赖任何代码页包。
    /// </summary>
    internal static class WifiProbe
    {
        private static bool? _elevated;

        public static bool IsElevated
        {
            get
            {
                if (_elevated.HasValue) return _elevated.Value;
                try
                {
                    using (var id = WindowsIdentity.GetCurrent())
                    {
                        var p = new WindowsPrincipal(id);
                        _elevated = p.IsInRole(WindowsBuiltInRole.Administrator);
                    }
                }
                catch { _elevated = false; }
                return _elevated.Value;
            }
        }

        public static WifiInfo Read()
        {
            try
            {
                return ReadCore();
            }
            catch (Exception ex)
            {
                return new WifiInfo
                {
                    Available = false,
                    Connected = false,
                    Reason = "读取失败：" + ex.GetType().Name + " " + ex.Message
                };
            }
        }

        private static WifiInfo ReadCore()
        {
            var info = new WifiInfo();
            if (!IsElevated)
            {
                info.Available = false;
                info.Reason = "需要管理员权限";
                return info;
            }

            byte[] bytes = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                    Arguments = "wlan show interfaces",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    var ms = new MemoryStream();
                    p.StandardOutput.BaseStream.CopyTo(ms);
                    p.WaitForExit(5000);
                    bytes = ms.ToArray();
                }
            }
            catch
            {
                bytes = null;
            }

            if (bytes == null || bytes.Length == 0)
            {
                info.Available = false;
                info.Reason = "netsh 无输出";
                return info;
            }

            return ParseBytes(bytes);
        }

        /// <summary>解码 + 解析（拆出来是为了能用固定样本测试）。</summary>
        internal static WifiInfo ParseBytes(byte[] bytes)
        {
            var info = new WifiInfo();
            string text = DecodeText(bytes);

            if (string.IsNullOrWhiteSpace(text))
            {
                info.Available = false;
                info.Reason = "netsh 无输出";
                return info;
            }

            // Win11 把 WLAN 信息锁在位置权限后面；这时 netsh 只会吐一段说明文字
            if (Regex.IsMatch(text, "location permission|位置权限|位置服务", RegexOptions.IgnoreCase))
            {
                info.Available = false;
                info.Reason = "需要开启位置服务";
                return info;
            }
            if (Regex.IsMatch(text, @"requires elevation|error 5", RegexOptions.IgnoreCase))
            {
                info.Available = false;
                info.Reason = "需要管理员权限";
                return info;
            }

            if (!Regex.IsMatch(text, "SSID"))
            {
                info.Available = true;
                info.Connected = false;
                info.Reason = "未连接 WiFi";
                return info;
            }

            info.Available = true;
            info.Connected = true;

            info.Ssid = Grab(text, @"(?m)^\s*SSID\s*[:：]\s*(.+)$");
            info.Bssid = Grab(text, @"(?m)^\s*(?:AP BSSID|BSSID)\s*[:：]\s*([0-9a-fA-F:-]{17})");
            info.Band = Grab(text, @"(?m)^\s*(?:广播|Band|频段)\s*[:：]\s*(.+)$");
            info.Radio = Grab(text, @"(?m)^\s*(?:无线电类型|Radio type)\s*[:：]\s*(.+)$");

            var ms2 = Regex.Match(text, @"(?m)^\s*(?:信号|Signal)\s*[:：]\s*(\d+)\s*%");
            if (ms2.Success) info.SignalPct = int.Parse(ms2.Groups[1].Value);

            var mr = Regex.Match(text, @"(?m)^\s*Rssi\s*[:：]\s*(-?\d+)", RegexOptions.IgnoreCase);
            if (mr.Success) info.Rssi = int.Parse(mr.Groups[1].Value);
            else if (info.SignalPct > 0) info.Rssi = (int)(-90 + info.SignalPct * 0.6);

            var mc = Regex.Match(text, @"(?m)^\s*(?:通道|信道|Channel)\s*[:：]\s*(\d+)", RegexOptions.IgnoreCase);
            if (mc.Success) info.Channel = int.Parse(mc.Groups[1].Value);

            var mrx = Regex.Match(text, @"(?m)^\s*(?:接收速率|Receive rate)[^\r\n:]*[:：]\s*([\d.]+)", RegexOptions.IgnoreCase);
            if (mrx.Success) info.RxMbps = double.Parse(mrx.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

            var mtx = Regex.Match(text, @"(?m)^\s*(?:传输速率|Transmit rate)[^\r\n:]*[:：]\s*([\d.]+)", RegexOptions.IgnoreCase);
            if (mtx.Success) info.TxMbps = double.Parse(mtx.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);

            string bandName = "";
            if (info.Band.Contains("2.4")) bandName = "2.4G";
            else if (info.Band.Contains("5")) bandName = "5G";
            else if (info.Band.Contains("6")) bandName = "6G";
            else if (info.Channel >= 1 && info.Channel <= 14) bandName = "2.4G";
            else if (info.Channel >= 32 && info.Channel < 200) bandName = "5G";
            else if (info.Channel >= 200) bandName = "6G";
            info.Band = bandName;

            return info;
        }

        // ---------------- 解码 ----------------

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] bytes, int cbMultiByte, StringBuilder wide, int cchWide);

        private static string DecodeWith(uint cp, byte[] bytes)
        {
            try
            {
                int n = MultiByteToWideChar(cp, 0, bytes, bytes.Length, null, 0);
                if (n <= 0) return null;
                var sb = new StringBuilder(n);
                MultiByteToWideChar(cp, 0, bytes, bytes.Length, sb, n);
                return sb.ToString();
            }
            catch { return null; }
        }

        /// <summary>先按严格 UTF-8 解；看不出关键字段就按 GBK 再解一次。</summary>
        private static string DecodeText(byte[] bytes)
        {
            bool LooksRight(string s) => s != null &&
                Regex.IsMatch(s, "SSID|Signal|信号|Rssi|WLAN|wlan", RegexOptions.IgnoreCase);

            string utf8 = null;
            try { utf8 = new UTF8Encoding(false, true).GetString(bytes); }
            catch { }

            if (LooksRight(utf8)) return utf8;

            string gbk = DecodeWith(936, bytes);
            if (LooksRight(gbk)) return gbk;

            return utf8 ?? gbk ?? DecodeWith(0, bytes) ?? "";
        }

        private static string Grab(string text, string pattern)
        {
            var m = Regex.Match(text, pattern);
            return m.Success ? m.Groups[1].Value.Trim() : "";
        }
    }
}
