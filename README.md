# NetPulse — 不占带宽的网络状态实时监控

> **v1.2.0**：界面重做（深色数据面板风格）+ 测量口径修正。旧版判定逻辑的问题见文末「v1.2 改了什么」。

针对**国内校园网 / 手机热点 + VPN（TUN 虚拟网卡）/ 系统代理** 这类环境做的实时网络体检工具。
Windows 10/11 x64，**单个 exe，双击即用，不依赖 .NET 运行时或 PowerShell**。

---

## 怎么启动

**双击 `NetPulse.exe`。**

会弹一次 UAC 授权框 → 点「是」→ 右下角出现悬浮窗。
（exe 内嵌了 `requireAdministrator` 清单，所以必定会弹一次。）

如果不想每次提权，用源码跑非提权版：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\NetPulse.UI.ps1
```

### 命令行参数

```powershell
NetPulse.exe                  # 正常启动
NetPulse.exe --expanded       # 直接展开
NetPulse.exe --no-topmost     # 不置顶
```

---

## 窗口怎么用

| 操作 | 效果 |
|---|---|
| **拖动** | 按住任意空白处拖动窗口；松手靠近屏幕边缘会自动吸附 |
| **双击** | 展开 / 收起详细面板 |
| **点右上角 ⌄ / ⌃** | 同上（怕你双击时不小心拖动） |
| **点卡片标题** | 单独折叠 / 展开这一块（链路质量、探针、网卡、出口） |
| **底部胶囊** | 复制诊断 / 暂停 / 重置统计 / 隐藏到托盘 |
| **右键** | 深色菜单：展开、暂停、置顶、**编辑探针目标**、复制诊断、重置、显示判定理由、隐藏、退出 |

收起态约 344×213（数字 + 曲线 + 一行摘要），展开约 344×750，**每块都能单独折起来**。
窗口位置、展开状态、各卡片折叠状态、是否置顶都会记到
`%LOCALAPPDATA%\NetPulse\ui.ini`；若那个目录不可写（受管环境），会自动退到 exe 同目录的 `netpulse-ui.ini`。

---

## 界面

![收起态](selftest/wpf-collapsed.png)

![展开态](selftest/wpf-expanded.png)

**顶部**：状态点 + 一句话结论（链路正常 / 有负载 / 拥塞 / 抖动偏大 / 丢包 / 断线），鼠标停上去会显示具体理由。

**速率卡**：下行 / 上行（物理网卡字节速率），曲线是最近 2 分钟。金色实线是吞吐，
蓝色虚线是 RTT，左轴是吞吐量程、右上角蓝色小标签是 RTT 量程（超出量程的尖峰贴顶显示，不会画丢）。

**展开后四块**

| 卡片 | 内容 |
|---|---|
| 链路质量 | RTT / RTT 基线 / 抖动 / 探针丢包 / TCP 重传（每行悬停有口径说明） |
| 探针分层 | 网关(ARP) → 本地DNS(UDP) → 公网DNS(UDP) → 各服务(TCP)，逐行给 RTT 和该目标自己的丢包率 |
| 各网卡速率 | 物理网卡 / 隧道（Wintun、aTrust、Tailscale…）分开列，`×N` 表示这块网卡在系统里有 N 个绑定层 |
| 出口与连接 | 出口链路、代理模式、无线信号、连接数最多的进程、断线记录 |

---

## 为什么它几乎不占带宽

| 探针 | 单次开销 | 用途 |
|---|---|---|
| **ARP**（网关） | ≈ 0 字节，二层帧，不出本链路 | 最快的"局域网还在不在"信号 |
| **UDP DNS**（本地 + 公网各一） | 约 100 字节 | 自封包，绕过系统解析缓存 |
| **TCP SYN**（2 个国内目标） | 约 3 个包，不握手完、不发载荷 | 真实公网往返 |

1 Hz 全量监测合计约 **0.5~1 KB/s**。ARP 探针完全不产生网络流量。

---

## 探针目标（可编辑）

右键 → **编辑探针目标…**，或直接改 `%LOCALAPPDATA%\NetPulse\probes.ini`（不可写时在 exe 同目录）。

![探针编辑](selftest/editor.png)

```
名称|类型|地址|端口|查询域名|归属
网关|ARP|gateway
本地DNS|DNS|auto|53|www.baidu.com|lan
公网DNS|DNS|223.5.5.5|53|www.taobao.com|cn
GitHub|TCP|github.com|443||intl
```

- **类型**：`ARP`（二层探测，几乎零流量，只填地址）、`DNS`（自封包 UDP 查询）、`TCP`（SYN 不握手，测真实公网往返）
- **地址**：IP 或域名；也可以写 `auto`（自动取系统 DNS）或 `gateway`（自动取默认网关）
- **端口**：TCP 必填；DNS 固定 53 可省略
- **归属**：`lan` / `cn` / `intl`，决定断线判定与基线选择
- 编辑器里自带四个预设：默认 / 精简 / 校园网 / 国际；`Ctrl+S` 保存

**长期不通的目标不算丢包。** 连续 8 次一次没通的条目会被标成灰色的「不可达」，
不参与丢包率统计 —— 否则一个被墙的 IP 就能把整条链路标红，纯属误报。

---

## 指标口径（v1.2 起）

**速度** = 每块网卡 64 位累计字节计数器的增量 ÷ 真实采样间隔（单调时钟，不受系统对时影响）。
同一个物理网卡在 Windows 上会以 8 个绑定层出现（WFP / Npcap / QoS / VirtualBox…），
它们计数完全相同，所以**每块网卡只取一个代表值，不做累加**；顶部数字只汇总物理网卡（无线 / 有线），
隧道网卡单独列出、不参与汇总 —— 所以挂着 VPN 也不会凭空翻倍。

**RTT 基线** = 固定目标（公网 DNS 223.5.5.5）最近 5 分钟窗口的 **P10**。
用 P10 而不是最小值：最小值会被"某一次好运"永久钉死，之后常态就被判成"抬高 150%"。

**拥塞判定**（只看延迟，不看吞吐）：
`(窗口 RTT 中位数 − P10) / P10` ≥ 50% → 有负载，≥ 100% → 拥塞；抖动 > 50 ms → 抖动偏大。
状态切换有迟滞（连续 3 次一致才换色），不会一秒一变。

**探针丢包** = 最近 30 轮 × 全部探针里失败的**次数**占比（不是"整秒全灭"），
且**排除从未通过的目标**（那些算"不可达"）。旧口径下 6 个目标丢 1 个看不出来，10% 丢包会显示 0%。

**TCP 重传** = 系统全局重传段 / 发送段，只覆盖 TCP，不含 QUIC。

---

## 为什么不用 ping

在你的机器上实测：

```
ICMP (System.Net.NetworkInformation.Ping) → 所有目标全部异常，包括网关
TCP 223.5.5.5:443     → 50 ms   ✓
TCP 119.29.29.29:443  → 超时
TCP 1.1.1.1 / 8.8.8.8 → 一直挂在 SYN_SENT
```

所以**不用 ICMP**；公网目标池启动时并行竞速，只保留当前真正连得上的（每 5 分钟复检），
通了国际就多测一条国际线，不通就不占预算。

---

## 两种实现

仓库里同时保留了 C# 版和 PowerShell 版：

| 版本 | 入口 | 说明 |
|---|---|---|
| **C#（推荐）** | `netpulse-cs/` → 编译成 `NetPulse.exe` | 单文件自包含，启动快，无脚本执行策略问题 |
| PowerShell | `netpulse/NetPulse.cmd` | 免编译，改起来方便，但依赖 PowerShell 且受执行策略影响 |

C# 版是 PowerShell 版的功能对等重写，两者界面和指标一致。

---

## 自己编译

需要 .NET 9 SDK。

```powershell
cd netpulse-cs
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none
```

产物在 `bin/Release/net9.0-windows/win-x64/publish/NetPulse.exe`。

---

## 踩过的坑（给后来改代码的人）

1. **`MIB_IF_ROW2` 结构体在托管侧算错大小**
   257 字符的 inline 字符串字段，`Marshal.SizeOf` 返回 1296，真实是 1352。
   结果行偏移全错，读出 1.7e18 量级垃圾值。
   → 改用老的 `GetIfEntry(MIB_IFROW, 856B)`。

2. **netsh 输出编码前后不一致**
   管道捕获是 GBK，`-RedirectStandardOutput` 重定向到文件是 UTF-8，
   切 `chcp 65001` 又会变成英文输出导致中文字段直接消失。
   → 读原始字节后自动探测哪套编码能解出「信号」。

3. **WPF 自动生成的 App 入口会覆盖你的 `Main`**
   设了 `UseWPF=true` 后 SDK 会生成 `App.g.cs`，自己的 `[STAThread] Main` 被静默忽略。
   → `<EnableDefaultApplicationDefinition>false</EnableDefaultApplicationDefinition>` + `<StartupObject>`。

4. **`GridLength` 别用绝对值**
   `GridLength(1)` 是 1 像素，不是 1 份。要 `GridLength(1, GridUnitType.Star)`。

5. **每个数据行必须自带列定义**
   把 ColumnDefinitions 加在容器 Grid 上、数据行再塞进容器，
   会导致每行的子 Grid 没有列定义，所有文字堆在第 0 列、完全重叠。

6. **PowerShell 脚本必须存成带 BOM 的 UTF-8**
   否则 Windows PowerShell 5.1 按 ANSI 解析，中文全变乱码、直接语法错误。

7. **VBS 文件保持纯 ASCII**
   VBScript 按系统 ANSI 代码页读文件，UTF-8 中文注释会变乱码并破坏语法。

---

## v1.2 改了什么

**测量 / 判定**

1. `aTrust` / `Sangfor` / `EasyConnect` / 深信服 等校园网 VPN 网卡现在归类为「隧道」，会出现在网卡表里；
   之前它们在界面上完全隐形（实测本机 `aTrust Tunnel` 被归到 other）。
2. 物理网卡归一化改成「只剥掉已知过滤器后缀」。旧实现砍第一个 `-` 之后的内容，
   名字自带连字符的网卡（`Wi-Fi` → `wi`、`Wi-Fi 2` 也并成同一块）会被误合并、少算流量。
3. `WAN Miniport` 从「有线」改判为「虚拟」，不再混进物理吞吐。
4. 采样间隔改用 `Stopwatch`，系统对时导致的时间跳变不会再把速率算成两倍或零。
5. 每块网卡只调一次 `GetIPv4Statistics()`（之前收发各调一次，60+ 网卡就是 120 次 P/Invoke/秒）。
6. 丢包改为按探针逐次统计；基线改 P10 + 5 分钟窗；抖动跳过断档；健康度加迟滞。
7. 每条探针单独记录最近 30 次的丢包率，表里直接看哪个目标在掉。

**界面 / 交互**

8. 重做成分块数据面板：金色数值 + 表格行 + 带坐标轴的曲线，四个分区可单独折叠。
8b. 右键菜单改成自绘深色弹层（原来是系统浅色模板）；新增「编辑探针目标」。
8c. 探针目标可从 `probes.ini` 自定义，带 4 个预设；改完立刻重载，不用重启。
8d. 长期不通的目标标成「不可达」，不再污染全局丢包率。
9. 收起态从 316×233 压到 344×213，但多了「RTT / 抖动 / 丢包 / 出口」一行摘要。
10. 底部胶囊：复制诊断、暂停、重置、隐藏；右键菜单补齐「显示判定理由」。
11. 窗口位置、展开状态、卡片折叠状态、置顶状态持久化到 `%LOCALAPPDATA%\NetPulse\ui.ini`。
12. 拖动松手自动吸附屏幕边缘；展开 / 折叠时窗口底边保持不动。
