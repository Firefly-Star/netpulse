using System;
using System.IO;
using System.Text;

namespace NetPulse
{
    /// <summary>离线验证无线解析：拿三段固定样本走一遍解码 + 解析，不需要网卡也不需要提权。</summary>
    internal static class WifiParseTest
    {
        private const string EnglishSample =
@"There is 1 interface on the system:

    Name                   : WLAN
    Description            : Intel(R) Wi-Fi 6 AX200 160MHz
    GUID                   : 3f2a1b4c-1111-2222-3333-444455556666
    Physical address       : 3c:58:c2:00:11:22
    State                  : connected
    SSID                   : Campus-WLAN
    BSSID                  : 00:11:22:33:44:55
    Network type           : Infrastructure
    Radio type             : 802.11ax
    Authentication         : WPA2-Personal
    Cipher                 : CCMP
    Connection mode        : Profile
    Band                   : 5 GHz
    Channel                : 44
    Receive rate (Mbps)    : 866
    Transmit rate (Mbps)   : 866
    Signal                 : 78%
    Rssi                   : -58
    Profile                : Campus-WLAN
";

        private const string ChineseSample =
@"系统上有 1 个接口:

    名称                   : WLAN
    描述                   : Intel(R) Wi-Fi 6 AX200 160MHz
    GUID                   : 3f2a1b4c-1111-2222-3333-444455556666
    物理地址               : 3c:58:c2:00:11:22
    状态                   : 已连接
    SSID                   : 校园网-5G
    BSSID                  : 00:11:22:33:44:55
    网络类型               : 结构
    无线电类型             : 802.11ax
    身份验证               : WPA2 - 个人
    密码                   : CCMP
    连接模式               : 配置文件
    广播                   : 5 GHz
    信道                   : 44
    接收速率(Mbps)         : 866
    传输速率(Mbps)         : 866
    信号                   : 78%
    Rssi                   : -58
    配置文件               : 校园网-5G
";

        private const string NoLocationSample =
@"There is 1 interface on the system:
Network shell commands need location permission to access WLAN information. Turn on Location services...
Function WlanQueryInterface returns error 5:
The requested operation requires elevation (Run as administrator).
";

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int WideCharToMultiByte(uint cp, uint flags, string s, int cch, byte[] bytes, int cb, IntPtr def, IntPtr used);

        private static byte[] ToBytes(string s, uint cp) =>
            cp == 65001 ? Encoding.UTF8.GetBytes(s) : Encode(s, cp);

        private static byte[] Encode(string s, uint cp)
        {
            int n = WideCharToMultiByte(cp, 0, s, s.Length, null, 0, IntPtr.Zero, IntPtr.Zero);
            var b = new byte[n];
            WideCharToMultiByte(cp, 0, s, s.Length, b, n, IntPtr.Zero, IntPtr.Zero);
            return b;
        }

        public static int Run()
        {
            var sb = new StringBuilder();
            void Case(string name, byte[] bytes)
            {
                var w = WifiProbe.ParseBytes(bytes);
                sb.AppendLine($"[{name}] bytes={bytes.Length} avail={w.Available} conn={w.Connected} " +
                              $"ssid='{w.Ssid}' sig={w.SignalPct}% rssi={w.Rssi} band='{w.Band}' " +
                              $"rx={w.RxMbps:0.#} tx={w.TxMbps:0.#} ch={w.Channel} reason='{w.Reason}'");
            }

            Case("英文 UTF-8", ToBytes(EnglishSample, 65001));
            Case("中文 GBK", ToBytes(ChineseSample, 936));
            Case("中文 UTF-8", ToBytes(ChineseSample, 65001));
            Case("无位置权限", ToBytes(NoLocationSample, 65001));

            var path = Path.Combine(AppContext.BaseDirectory, "wifiparse.txt");
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            return 0;
        }
    }
}
