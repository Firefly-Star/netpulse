using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace NetPulse
{
    /// <summary>数据目录：优先 %LOCALAPPDATA%\NetPulse，不可写就退到 exe 同目录（便携模式）。</summary>
    internal static class AppPaths
    {
        public static string DataDir { get; } = Resolve();

        private static string Resolve()
        {
            try
            {
                var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetPulse");
                Directory.CreateDirectory(d);
                var probe = Path.Combine(d, ".writetest");
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return d;
            }
            catch
            {
                return AppContext.BaseDirectory;
            }
        }

        public static string Settings => Path.Combine(DataDir, "ui.ini");
        public static string Probes => Path.Combine(DataDir, "probes.ini");
    }

    /// <summary>一条探针配置。Host 可以是 IP、域名、"auto"（自动取系统 DNS）、"gateway"（自动取默认网关）。</summary>
    internal sealed class ProbeSpec
    {
        public string Name = "";
        public string Type = "TCP";     // ARP / DNS / TCP
        public string Host = "";
        public int Port = 443;
        public string Query = "www.baidu.com";   // 仅 DNS 用
        public string Kind = "cn";      // lan / cn / intl —— 影响断线判定与基线选择
    }

    /// <summary>
    /// 探针配置的读写。
    /// 文件是纯文本，一行一条：名称|类型|地址|端口|查询域名|归属
    /// 后面两段可以省略；# 开头是注释。
    /// </summary>
    internal static class ProbeConfig
    {
        public const string FileFormatHelp =
            "每行一条：# 开头为注释，字段用 | 分隔，后两段可省略\n" +
            "名称 | 类型(ARP/DNS/TCP) | 地址 | 端口 | 查询域名 | 归属(lan/cn/intl)\n" +
            "地址可写 IP、域名，或 auto（自动取系统 DNS）/ gateway（自动取默认网关）";

        public static List<ProbeSpec> Load()
        {
            try
            {
                if (File.Exists(AppPaths.Probes))
                {
                    var list = Parse(File.ReadAllText(AppPaths.Probes), out _, out var errs);
                    if (list.Count > 0) return list;
                    if (errs.Count > 0) return Parse(DefaultText, out _, out _);
                }
            }
            catch { }
            return Parse(DefaultText, out _, out _);
        }

        public static void Save(string text) => File.WriteAllText(AppPaths.Probes, text, new UTF8Encoding(false));

        public static List<ProbeSpec> Parse(string text, out int okCount, out List<string> errors)
        {
            var list = new List<ProbeSpec>();
            errors = new List<string>();
            var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                var f = line.Split('|').Select(x => x.Trim()).ToArray();
                if (f.Length < 3) { errors.Add($"第 {i + 1} 行：至少要 名称|类型|地址"); continue; }

                string type = f[1].ToUpperInvariant();
                if (type != "ARP" && type != "DNS" && type != "TCP")
                {
                    errors.Add($"第 {i + 1} 行：类型只能是 ARP / DNS / TCP，现在是「{f[1]}」");
                    continue;
                }

                var s = new ProbeSpec
                {
                    Name = f[0],
                    Type = type,
                    Host = f[2]
                };

                bool hostIsAuto = s.Host.Equals("auto", StringComparison.OrdinalIgnoreCase)
                                  || s.Host.Equals("gateway", StringComparison.OrdinalIgnoreCase);

                if (type == "TCP")
                {
                    s.Port = 443;
                    if (f.Length > 3 && f[3].Length > 0 &&
                        (!int.TryParse(f[3], out s.Port) || s.Port <= 0 || s.Port > 65535))
                    {
                        errors.Add($"第 {i + 1} 行：端口不对");
                        continue;
                    }
                }
                else if (type == "DNS")
                {
                    s.Port = 53;
                    if (f.Length > 4 && f[4].Length > 0) s.Query = f[4];
                }

                if (f.Length > 5 && f[5].Length > 0) s.Kind = f[5].ToLowerInvariant();
                else s.Kind = GuessKind(s, hostIsAuto);

                if (s.Name.Length == 0) s.Name = s.Host;
                list.Add(s);
            }
            okCount = list.Count;
            return list;
        }

        private static string GuessKind(ProbeSpec s, bool hostIsAuto)
        {
            if (s.Type == "ARP") return "lan";
            if (hostIsAuto) return "lan";
            if (IPAddress.TryParse(s.Host, out var ip) && IsPrivate(ip)) return "lan";
            if (s.Host.EndsWith(".cn", StringComparison.OrdinalIgnoreCase)) return "cn";
            return s.Type == "DNS" ? "cn" : "cn";
        }

        private static bool IsPrivate(IPAddress ip)
        {
            var b = ip.GetAddressBytes();
            if (b.Length != 4) return false;
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 127)
                || (b[0] == 169 && b[1] == 254);
        }

        public static string ToText(List<ProbeSpec> list)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# NetPulse 探针列表");
            sb.AppendLine("# " + FileFormatHelp.Replace("\n", "\n# "));
            sb.AppendLine();
            foreach (var s in list)
            {
                sb.Append(s.Name).Append('|').Append(s.Type).Append('|').Append(s.Host);
                if (s.Type == "TCP") sb.Append('|').Append(s.Port);
                else if (s.Type == "DNS") sb.Append('|').Append(53).Append('|').Append(s.Query);
                sb.Append('|').Append(s.Kind);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        /// <summary>编辑器里显示的内容：有文件就读原文（保留用户注释），没有就给默认模板。</summary>
        public static string Text()
        {
            try
            {
                if (File.Exists(AppPaths.Probes))
                {
                    var raw = File.ReadAllText(AppPaths.Probes);
                    if (raw.Trim().Length > 0) return raw;
                }
            }
            catch { }
            return DefaultText;
        }

        // ---------------- 预设 ----------------

        public sealed class ProbePreset
        {
            public string Name = "";
            public bool Builtin;
            public string Text = "";
        }

        private static string PresetsPath => Path.Combine(AppPaths.DataDir, "presets.ini");

        /// <summary>内置两个 + 用户自建（存在 presets.ini）。</summary>
        public static List<ProbePreset> AllPresets()
        {
            var list = new List<ProbePreset>
            {
                new ProbePreset { Name = "默认", Builtin = true, Text = DefaultText },
                new ProbePreset { Name = "国际", Builtin = true, Text = IntlText },
            };
            list.AddRange(LoadUserPresets());
            return list;
        }

        public static List<ProbePreset> LoadUserPresets()
        {
            var list = new List<ProbePreset>();
            try
            {
                if (!File.Exists(PresetsPath)) return list;
                ProbePreset cur = null;
                foreach (var raw in File.ReadAllLines(PresetsPath))
                {
                    string line = raw.TrimEnd();
                    if (line.StartsWith("@"))
                    {
                        cur = new ProbePreset { Name = line.Substring(1).Trim(), Builtin = false, Text = "" };
                        list.Add(cur);
                    }
                    else if (cur != null)
                    {
                        cur.Text += line + "\n";
                    }
                }
                list.RemoveAll(p => p.Name.Length == 0 || p.Text.Trim().Length == 0);
            }
            catch { }
            return list;
        }

        public static void SaveUserPreset(string name, string text)
        {
            var list = LoadUserPresets();
            var exist = list.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exist != null) exist.Text = text;
            else list.Add(new ProbePreset { Name = name, Builtin = false, Text = text });
            WriteUser(list);
        }

        public static void DeleteUserPreset(string name)
        {
            var list = LoadUserPresets();
            list.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            WriteUser(list);
        }

        private static void WriteUser(List<ProbePreset> list)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# NetPulse 自定义预设：每段以 @名称 开头，下面是探针行");
            foreach (var p in list)
            {
                sb.Append('@').AppendLine(p.Name);
                sb.AppendLine(p.Text.TrimEnd());
                sb.AppendLine();
            }
            File.WriteAllText(PresetsPath, sb.ToString(), new UTF8Encoding(false));
        }
        public const string DefaultText =
@"# NetPulse 探针列表（改完点“保存并重载”）
# 格式：名称|类型|地址|端口|查询域名|归属
# 类型 ARP / DNS / TCP；地址可写 IP、域名、auto、gateway
网关|ARP|gateway
本地DNS|DNS|auto|53|www.baidu.com|lan
公网DNS|DNS|223.5.5.5|53|www.taobao.com|cn
GitHub|TCP|github.com|443||intl
Bilibili|TCP|www.bilibili.com|443||cn
阿里云|TCP|223.5.5.5|443||cn
腾讯云|TCP|119.29.29.29|443||cn
";

        public const string SimpleText =
@"# 精简：只留最关键几条
# 格式：名称|类型|地址|端口|查询域名|归属
网关|ARP|gateway
本地DNS|DNS|auto|53|www.baidu.com|lan
公网DNS|DNS|223.5.5.5|53|www.taobao.com|cn
阿里云|TCP|223.5.5.5|443||cn
腾讯云|TCP|119.29.29.29|443||cn
GitHub|TCP|github.com|443||intl
";

        public const string CampusText =
@"# 校园网：把学校站点和校内 DNS 加进来
# 学校 DNS 地址按你那边改（这里只是示例）
网关|ARP|gateway
本地DNS|DNS|auto|53|www.baidu.com|lan
公网DNS|DNS|223.5.5.5|53|www.taobao.com|cn
学校主页|TCP|www.hrbust.edu.cn|443||cn
学校DNS|DNS|211.83.1.1|53|www.hrbust.edu.cn|cn
GitHub|TCP|github.com|443||intl
清华镜像|TCP|mirrors.tuna.tsinghua.edu.cn|443||cn
";

        public const string IntlText =
@"# 国际线路
# 格式：名称|类型|地址|端口|查询域名|归属
网关|ARP|gateway
本地DNS|DNS|auto|53|www.baidu.com|lan
Cloudflare|TCP|1.1.1.1|443||intl
Google|TCP|8.8.8.8|443||intl
GoogleDNS|DNS|8.8.8.8|53|www.google.com|intl
GitHub|TCP|github.com|443||intl
";
    }
}
