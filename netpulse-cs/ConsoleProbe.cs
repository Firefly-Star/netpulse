using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NetPulse
{
    /// <summary>控制台自检：不建窗口，纯采集，验证引擎。结果同时写到 probe-out.txt。</summary>
    internal static class ConsoleProbe
    {
        public static int Run()
        {
            Console.OutputEncoding = Encoding.UTF8;
            var lines = new List<string>();
            void W(string s) { lines.Add(s); Console.WriteLine(s); }

            using (var e = new Engine())
            {
                for (int i = 0; i < 22; i++)
                {
                    var s = e.Capture();
                    string probes = string.Join(" ", s.Probes.Select(p =>
                        p.Pending ? $"{p.Key}=.." : p.Ok ? $"{p.Key}={p.RttMs}ms" : $"{p.Key}=X"));
                    W($"{s.At:HH:mm:ss} dn={s.PhysDown / 1024:N1}KB/s up={s.PhysUp / 1024:N1}KB/s | {probes}");
                    W($"    health={s.Health} rtt={s.Stats.RttNow} base={s.Stats.MinRtt} med={s.Stats.MedRtt} jit={s.Stats.Jitter} loss={s.Stats.LossPct}%");
                    System.Threading.Thread.Sleep(1000);
                }
                var last = e.Capture();
                W("--- 详情 ---");
                W($"接口数={last.Interfaces.Length} 探针数={last.Probes.Count}");
                W($"网关={last.Gateway} 出口={last.ActiveIface?.Name} 代理模式={last.Proxy.Mode} 路由={last.Proxy.RouteMode}");
                W($"提权={last.Elevated} WiFi可用={last.Wifi.Available} SSID={last.Wifi.Ssid}");
                W($"可看到 {last.Connections.Count} 个进程的连接");
                foreach (var r in last.HealthReasons) W("  reason: " + r);
                foreach (var t in last.ThroughputRows.Where(x => x.Status == "Up"))
                    W($"  [{t.Category}] {t.Name} dn={t.DownBps / 1024:N1}KB/s up={t.UpBps / 1024:N1}KB/s x{t.Bindings}");
            }

            try { File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "probe-out.txt"), lines, Encoding.UTF8); } catch { }
            return 0;
        }
    }
}
