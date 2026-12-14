using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using File = System.IO.File;
using IoPath = System.IO.Path;
using Directory = System.IO.Directory;

namespace NetPulse
{
    /// <summary>健康度配色：状态点 / 描边 / 折线共用一个色相。</summary>
    internal sealed class Palette
    {
        public string Text, Label;

        public static readonly Dictionary<string, Palette> All = new Dictionary<string, Palette>
        {
            ["healthy"]   = new Palette { Text = "#6EE7A8", Label = "链路正常" },
            ["loaded"]    = new Palette { Text = "#F0B429", Label = "有负载" },
            ["congested"] = new Palette { Text = "#FF9F45", Label = "拥塞" },
            ["unstable"]  = new Palette { Text = "#F0B429", Label = "抖动偏大" },
            ["lossy"]     = new Palette { Text = "#FF6B5E", Label = "丢包" },
            ["down"]      = new Palette { Text = "#FF4B4B", Label = "断线" },
            ["unknown"]   = new Palette { Text = "#94A3B8", Label = "建立基线" }
        };

        public static Palette Get(string health) =>
            All.TryGetValue(health ?? "", out var p) ? p : All["unknown"];
    }

    public sealed class MainWindow : Window
    {
        // ---- 配色（对照 Cellular-Z 那种深色数据面板）----
        private const string C_BG = "#0B0E12";
        private const string C_CARD = "#111620";
        private const string C_BORDER = "#1E2530";
        private const string C_DIV = "#15FFFFFF";
        private const string C_TEXT = "#E6EAF0";
        private const string C_MUTED = "#8A94A3";
        private const string C_DIM = "#5A6472";
        private const string C_GOLD = "#E9C46A";
        private const string C_GOLD_DIM = "#A98C46";
        private const string C_BLUE = "#5AA9FF";

        private static readonly FontFamily MonoFont = new FontFamily("Cascadia Mono, Consolas, Courier New");

        private readonly Engine _engine = new Engine();
        private readonly DispatcherTimer _timer = new DispatcherTimer();
        private readonly DispatcherTimer _animTimer = new DispatcherTimer();

        private readonly List<double> _histDown = new List<double>();
        private readonly List<double> _histRtt = new List<double>();
        private const int HistLen = 120;

        private Sample _last;
        private bool _expanded;
        private bool _paused;
        private bool _flashOn;
        private bool _noTopMost;
        private readonly bool _selfTest;
        private bool _isCapturing;
        private int _lastProbeCount = -1, _lastIfaceCount = -1, _lastConnCount = -1;
        private DispatcherTimer _flashTimer;

        private System.Windows.Forms.NotifyIcon _trayIcon;
        private string _lastTrayHealth;
        private readonly Dictionary<string, (System.Drawing.Icon Icon, IntPtr Handle)> _trayIconCache
            = new Dictionary<string, (System.Drawing.Icon, IntPtr)>();

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        // 分区折叠状态（持久化）
        private bool _cardQuality = true, _cardProbe = true, _cardIfaces = true, _cardMore;

        // ---- 控件 ----
        private Ellipse _stateDot;
        private TextBlock _stateText, _downVal, _downUnit, _upVal, _upUnit;
        private Path _chevron;
        private Canvas _chart;
        private TextBlock _axisTop, _axisMid, _axisZero, _rttAxis;
        private Border _speedCard;
        private StackPanel _qualityRows, _probeRows, _ifaceRows, _moreBody;
        private Path _moreArrow, _probeArrow, _ifaceArrow, _qualityArrow;
        private TextBlock _diagHint, _miniFoot;
        private Grid _pills;
        private readonly Popup _menuPopup = new Popup
        {
            Placement = PlacementMode.Mouse,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade
        };

        public MainWindow(bool noTopMost, bool startExpanded, bool selfTest = false)
        {
            _noTopMost = noTopMost;
            _expanded = startExpanded;
            _selfTest = selfTest;

            Title = "NetPulse";
            Width = 344;
            SizeToContent = SizeToContent.Height;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            // 只在托盘里待着：不进任务栏，也不进 Alt+Tab
            ShowInTaskbar = false;
            MinWidth = 344;
            Topmost = !noTopMost;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei");

            StyleTooltip();
            LoadSettings();
            BuildUi();
            ApplyAppIcon();

            var wa = SystemParameters.WorkArea;
            if (double.IsNaN(Left)) Left = wa.Right - Width - 20;
            if (double.IsNaN(Top)) Top = wa.Bottom - 200;

            Loaded += (_, __) =>
            {
                ClampToWorkArea();
                SetExpanded(_expanded, keepBottom: false);
                if (_selfTest) RunSelfTest();
            };

            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.Tick += OnTick;
            _timer.Start();

            _animTimer.Interval = TimeSpan.FromMilliseconds(600);
            _animTimer.Tick += (_, __) =>
            {
                if (_last?.IsDown == true)
                {
                    _flashOn = !_flashOn;
                    _stateDot.Opacity = _flashOn ? 0.25 : 1.0;
                }
                else if (_flashOn) { _flashOn = false; _stateDot.Opacity = 1.0; }
            };
            _animTimer.Start();

            InitTray();

            Closing += (_, __) =>
            {
                _timer.Stop();
                _animTimer.Stop();
                _engine.Dispose();
                TrayDispose();
                SaveSettings();
            };
        }

        /// <summary>窗口图标用 exe 内嵌的那枚，避免 Alt+Tab / 预览里出现空白图标。</summary>
        private void ApplyAppIcon()
        {
            try
            {
                var ico = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (ico == null) return;
                Icon = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            }
            catch { }
        }

        // ======================= 托盘 =======================

        private void InitTray()
        {
            try
            {
                var init = GetOrCreateTrayIcon("#6EE7A8");
                _trayIcon = new System.Windows.Forms.NotifyIcon
                {
                    Text = "NetPulse",
                    Visible = true,
                    Icon = init
                };

                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("显示 / 隐藏", null, (_, __) => ToggleWindow());
                menu.Items.Add("展开详情", null, (_, __) => { ShowWindow(); SetExpanded(true); });
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("退出", null, (_, __) => { TrayDispose(); Close(); });
                _trayIcon.ContextMenuStrip = menu;

                _trayIcon.MouseClick += (_, e) =>
                {
                    if (e.Button == System.Windows.Forms.MouseButtons.Left) ToggleWindow();
                };
            }
            catch { _trayIcon = null; }
        }

        private void ToggleWindow()
        {
            if (IsVisible) Hide(); else ShowWindow();
        }

        private void ShowWindow()
        {
            Show();
            WindowState = WindowState.Normal;
            ClampToWorkArea();
        }

        private void TrayDispose()
        {
            try
            {
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = false;
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }
                foreach (var kv in _trayIconCache)
                {
                    try { kv.Value.Icon?.Dispose(); } catch { }
                    if (kv.Value.Handle != IntPtr.Zero)
                    {
                        try { DestroyIcon(kv.Value.Handle); } catch { }
                    }
                }
                _trayIconCache.Clear();
            }
            catch { }
        }

        private System.Drawing.Icon GetOrCreateTrayIcon(string colorHex)
        {
            if (_trayIconCache.TryGetValue(colorHex, out var cached))
                return cached.Icon;

            var c = System.Drawing.ColorTranslator.FromHtml(colorHex);
            using (var bmp = new System.Drawing.Bitmap(32, 32))
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                using (var pen = new System.Drawing.Pen(c, 3f)) g.DrawEllipse(pen, 5, 5, 22, 22);
                using (var brush = new System.Drawing.SolidBrush(c)) g.FillEllipse(brush, 12, 12, 8, 8);
                IntPtr hIcon = bmp.GetHicon();
                var ico = System.Drawing.Icon.FromHandle(hIcon);
                _trayIconCache[colorHex] = (ico, hIcon);
                return ico;
            }
        }

        private void UpdateTrayIcon(string health)
        {
            if (_trayIcon == null) return;
            if (health == _lastTrayHealth) return;
            _lastTrayHealth = health;
            try
            {
                var pal = Palette.Get(health);
                _trayIcon.Icon = GetOrCreateTrayIcon(pal.Text);
                _trayIcon.Text = $"NetPulse · {pal.Label}";
            }
            catch { }
        }

        // ======================= 设置持久化 =======================

        private string SettingsPath => AppPaths.Settings;

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                foreach (var line in File.ReadAllLines(SettingsPath))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "left": Left = double.Parse(v, CultureInfo.InvariantCulture); break;
                        case "top": Top = double.Parse(v, CultureInfo.InvariantCulture); break;
                        case "expanded": _expanded = v == "1"; break;
                        case "topmost": Topmost = v == "1"; break;
                        case "cardQuality": _cardQuality = v == "1"; break;
                        case "cardProbe": _cardProbe = v == "1"; break;
                        case "cardIfaces": _cardIfaces = v == "1"; break;
                        case "cardMore": _cardMore = v == "1"; break;
                    }
                }
                if (Topmost) _noTopMost = false;
            }
            catch { }
        }

        private void SaveSettings()
        {
            try
            {

                Directory.CreateDirectory(IoPath.GetDirectoryName(SettingsPath));
                File.WriteAllLines(SettingsPath, new[]
                {
                    "left=" + Left.ToString("0", CultureInfo.InvariantCulture),
                    "top=" + Top.ToString("0", CultureInfo.InvariantCulture),
                    "expanded=" + (_expanded ? "1" : "0"),
                    "topmost=" + (Topmost ? "1" : "0"),
                    "cardQuality=" + (_cardQuality ? "1" : "0"),
                    "cardProbe=" + (_cardProbe ? "1" : "0"),
                    "cardIfaces=" + (_cardIfaces ? "1" : "0"),
                    "cardMore=" + (_cardMore ? "1" : "0"),
                });
            }
            catch { }
        }

        private void ClampToWorkArea()
        {
            var wa = SystemParameters.WorkArea;
            if (ActualWidth <= 0) return;
            if (Left < wa.Left) Left = wa.Left;
            if (Left + ActualWidth > wa.Right) Left = wa.Right - ActualWidth;
            if (Top < wa.Top) Top = wa.Top;
            if (Top + ActualHeight > wa.Bottom) Top = wa.Bottom - ActualHeight;
        }

        // ======================= 小工具 =======================

        private static readonly Dictionary<string, SolidColorBrush> _brushCache
            = new Dictionary<string, SolidColorBrush>(StringComparer.OrdinalIgnoreCase);

        private static SolidColorBrush Brush(string hex)
        {
            if (_brushCache.TryGetValue(hex, out var cached)) return cached;
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var b = new SolidColorBrush(c);
            b.Freeze();
            _brushCache[hex] = b;
            return b;
        }

        private static TextBlock Mono(string text, double size, string color, bool bold = false) => new TextBlock
        {
            Text = text,
            FontFamily = MonoFont,
            FontSize = size,
            Foreground = Brush(color),
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center
        };

        private static TextBlock Label(string text, double size, string color) => new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = Brush(color),
            VerticalAlignment = VerticalAlignment.Center
        };

        private static Grid Row(params double[] cols)
        {
            var g = new Grid();
            foreach (var w in cols)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = w <= 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w, GridUnitType.Pixel)
                });
            }
            return g;
        }

        private static void Put(Grid g, int col, UIElement e)
        {
            Grid.SetColumn(e, col);
            g.Children.Add(e);
        }

        private static Border Divider() => new Border
        {
            Height = 1,
            Background = Brush(C_DIV),
            Margin = new Thickness(0, 0, 0, 0)
        };

        private void StyleTooltip()
        {
            var st = new Style(typeof(ToolTip));
            st.Setters.Add(new Setter(BackgroundProperty, Brush("#1A2029")));
            st.Setters.Add(new Setter(BorderBrushProperty, Brush("#2A3441")));
            st.Setters.Add(new Setter(ForegroundProperty, Brush("#D7DEE8")));
            st.Setters.Add(new Setter(FontSizeProperty, 11.5));
            st.Setters.Add(new Setter(PaddingProperty, new Thickness(8, 6, 8, 6)));

            Resources.Add(typeof(ToolTip), st);
        }

        // ======================= 构建界面 =======================

        private void BuildUi()
        {
            var shell = new Border
            {
                CornerRadius = new CornerRadius(16),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush(C_BORDER),
                Background = Brush(C_BG),
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 22,
                    ShadowDepth = 0,
                    Opacity = 0.55
                }
            };

            var root = new Grid { ClipToBounds = true };
            shell.Child = root;

            // 一点点光晕，只用来分隔层次，不做霓虹
            root.Children.Add(MakeGlow(190, HorizontalAlignment.Right, VerticalAlignment.Top,
                new Thickness(0, -120, -70, 0), "#2C3A55", 0.55));
            root.Children.Add(MakeGlow(200, HorizontalAlignment.Left, VerticalAlignment.Bottom,
                new Thickness(-90, 0, 0, -140), "#1E3B36", 0.5));

            var content = new StackPanel { Margin = new Thickness(12, 10, 12, 10), Background = Brushes.Transparent };
            root.Children.Add(content);

            content.Children.Add(BuildHeader());
            content.Children.Add(BuildSpeedCard());
            content.Children.Add(BuildQualityCard());
            content.Children.Add(BuildProbeCard());
            content.Children.Add(BuildIfaceCard());
            content.Children.Add(BuildMoreCard());
            _pills = BuildPills();
            content.Children.Add(_pills);

            // 顶部浮层提示（复制成功之类）
            _diagHint = new TextBlock
            {
                Text = "",
                FontSize = 10,
                Foreground = Brush("#DFE7F1"),
                Background = Brush("#CC1A212B"),
                Padding = new Thickness(8, 4, 8, 4),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            root.Children.Add(_diagHint);

            Content = shell;

            // 拖动 / 双击展开
            shell.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2) { SetExpanded(!_expanded); return; }
                try { DragMove(); } catch { }
            };
            shell.MouseLeftButtonUp += (_, __) =>
            {
                SnapToEdges();
                SaveSettings();
            };

            shell.MouseRightButtonUp += (_, e) => { ShowMenu(); e.Handled = true; };
        }

        private static Ellipse MakeGlow(double size, HorizontalAlignment ha, VerticalAlignment va, Thickness margin, string color, double opacity)
        {
            var e = new Ellipse
            {
                Width = size,
                Height = size,
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                Margin = margin,
                IsHitTestVisible = false,
                Opacity = opacity
            };
            var rgb = (Color)ColorConverter.ConvertFromString(color);
            var brush = new RadialGradientBrush();
            brush.GradientStops.Add(new GradientStop(rgb, 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, rgb.R, rgb.G, rgb.B), 1));
            e.Fill = brush;
            e.Effect = new BlurEffect { Radius = 70 };
            return e;
        }

        // ---- 顶栏 ----
        private const double HeaderHeight = 26;

        private Grid BuildHeader()
        {
            var g = Row(0, 0);
            g.Height = HeaderHeight;
            g.Margin = new Thickness(0, 0, 0, 9);

            var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            brand.Children.Add(new Border
            {
                Width = 3, Height = 12, CornerRadius = new CornerRadius(2),
                Background = Brush(C_GOLD), Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            brand.Children.Add(new TextBlock
            {
                Text = "NETPULSE",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush(C_TEXT),
                VerticalAlignment = VerticalAlignment.Center
            });
            Put(g, 0, brand);

            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };

            var pill = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = Brush("#14FFFFFF"),
                Padding = new Thickness(7, 3, 8, 3),
                ToolTip = "状态判定依据"
            };
            var pillRow = new StackPanel { Orientation = Orientation.Horizontal };
            _stateDot = new Ellipse { Width = 6, Height = 6, Fill = Brush("#94A3B8"), VerticalAlignment = VerticalAlignment.Center };
            pillRow.Children.Add(_stateDot);
            _stateText = new TextBlock
            {
                Text = "启动中",
                FontSize = 10,
                Foreground = Brush("#94A3B8"),
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            pillRow.Children.Add(_stateText);
            pill.Child = pillRow;
            right.Children.Add(pill);

            // 展开箭头：画成 Path，比文字符号大一圈、也更好点
            _chevron = Chevron(9.5, 6, 1.6, "#93A0B1");
            _chevron.HorizontalAlignment = HorizontalAlignment.Center;
            _chevron.Margin = new Thickness(0);
            var chevBtn = new Border
            {
                Width = 24,
                Height = 20,
                CornerRadius = new CornerRadius(6),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, -4, 0),
                Cursor = Cursors.Hand,
                ToolTip = "展开 / 收起（也可以双击窗口）",
                Child = _chevron
            };
            chevBtn.MouseEnter += (_, __) => chevBtn.Background = Brush("#1AFFFFFF");
            chevBtn.MouseLeave += (_, __) => chevBtn.Background = Brushes.Transparent;
            chevBtn.MouseLeftButtonDown += (_, e) => { SetExpanded(!_expanded); e.Handled = true; };
            right.Children.Add(chevBtn);

            Put(g, 1, right);
            return g;
        }

        // ---- 速率 + 曲线 ----
        private Border BuildSpeedCard()
        {
            var card = MakeCard(null, out var body, null);
            _speedCard = card;
            card.Padding = new Thickness(10, 9, 10, 8);

            var nums = Row(0, 0);
            Put(nums, 0, MakeNum("下行", out _downVal, out _downUnit, C_GOLD, "物理网卡收到的字节 / 秒（含 VPN 封装头）"));
            var up = MakeNum("上行", out _upVal, out _upUnit, "#C7D0DC", "物理网卡发出的字节 / 秒（含 VPN 封装头）");
            up.HorizontalAlignment = HorizontalAlignment.Right;
            Put(nums, 1, up);
            body.Children.Add(nums);

            // 图表：左轴 + 画布，底部时间刻度
            var chartGrid = new Grid { Margin = new Thickness(0, 8, 0, 0), Height = 62 };
            chartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            chartGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            chartGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            chartGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });

            var axis = new Grid { Margin = new Thickness(0, -4, 4, 0) };
            _axisTop = AxisLabel("--");
            _axisMid = AxisLabel("--");
            _axisZero = AxisLabel("0");
            _axisTop.VerticalAlignment = VerticalAlignment.Top;
            _axisMid.VerticalAlignment = VerticalAlignment.Center;
            _axisZero.VerticalAlignment = VerticalAlignment.Bottom;
            axis.Children.Add(_axisTop);
            axis.Children.Add(_axisMid);
            axis.Children.Add(_axisZero);
            Grid.SetColumn(axis, 0);
            chartGrid.Children.Add(axis);

            _chart = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
            Grid.SetColumn(_chart, 1);
            chartGrid.Children.Add(_chart);

            _rttAxis = AxisLabel("--");
            _rttAxis.HorizontalAlignment = HorizontalAlignment.Right;
            _rttAxis.VerticalAlignment = VerticalAlignment.Top;
            _rttAxis.Foreground = Brush(C_BLUE);
            _rttAxis.Opacity = 0.95;
            _rttAxis.Background = Brush("#C00B0E12");
            _rttAxis.Padding = new Thickness(3, 0, 3, 0);
            Grid.SetColumn(_rttAxis, 1);
            chartGrid.Children.Add(_rttAxis);

            var times = new Grid { Margin = new Thickness(38, 0, 0, 0) };
            for (int i = 0; i < 4; i++)
                times.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            string[] labels = { "2分钟前", "80s", "40s", "现在" };
            for (int i = 0; i < 4; i++)
            {
                var t = Label(labels[i], 8.5, C_DIM);
                t.TextAlignment = i == 3 ? TextAlignment.Right : TextAlignment.Left;
                Grid.SetColumn(t, i);
                times.Children.Add(t);
            }
            Grid.SetRow(times, 1);
            Grid.SetColumn(times, 1);
            chartGrid.Children.Add(times);

            body.Children.Add(chartGrid);

            _miniFoot = new TextBlock
            {
                FontSize = 9.5,
                Foreground = Brush(C_MUTED),
                Margin = new Thickness(0, 6, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            body.Children.Add(_miniFoot);
            return card;
        }

        private static TextBlock AxisLabel(string text) => new TextBlock
        {
            Text = text,
            FontSize = 8.5,
            Foreground = Brush(C_DIM),
            FontFamily = MonoFont
        };

        private static StackPanel MakeNum(string caption, out TextBlock val, out TextBlock unit, string color, string tip)
        {
            var sp = new StackPanel { ToolTip = tip };
            sp.Children.Add(Label(caption, 9.5, C_MUTED));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 0) };
            val = new TextBlock
            {
                Text = "0",
                FontFamily = MonoFont,
                FontSize = 21,
                Foreground = Brush(color),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            unit = new TextBlock
            {
                Text = "B/s",
                FontSize = 9.5,
                Foreground = Brush(C_DIM),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(3, 0, 0, 3)
            };
            row.Children.Add(val);
            row.Children.Add(unit);
            sp.Children.Add(row);
            return sp;
        }

        // ---- 卡片骨架 ----

        /// <summary>画一个 chevron（宽 w、高 h），比文字符号好缩放。</summary>
        private static Path Chevron(double w, double h, double stroke, string color) => new Path
        {
            Data = Geometry.Parse($"M 0,0 L {w / 2:0.##},{h:0.##} L {w:0.##},0"),
            Stroke = Brush(color),
            StrokeThickness = stroke,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        private Border MakeCard(string title, out StackPanel body, TextBlock arrow)
        {
            var card = new Border
            {
                Background = Brush(C_CARD),
                BorderBrush = Brush(C_BORDER),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var sp = new StackPanel();
            if (title != null)
            {
                var head = new Grid { Margin = new Thickness(0, 0, 0, 7), Background = Brushes.Transparent, Cursor = Cursors.Hand };
                var left = new StackPanel { Orientation = Orientation.Horizontal };
                left.Children.Add(new Border
                {
                    Width = 3, Height = 10, CornerRadius = new CornerRadius(2),
                    Background = Brush(C_GOLD), Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                var titleTb = Label(title, 10.5, C_TEXT);
                titleTb.FontWeight = FontWeights.SemiBold;
                left.Children.Add(titleTb);
                head.Children.Add(left);
                // 内层折叠箭头：比顶部那个小 20%
                head.Children.Add(Chevron(7.6, 4.8, 1.35, "#7D8A9C"));
                sp.Children.Add(head);
            }

            body = new StackPanel();
            sp.Children.Add(body);
            card.Child = sp;
            return card;
        }

        private void BindCollapse(Border card, StackPanel body, Path arrow, Func<bool> get, Action<bool> set)
        {
            bool open = get();
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (arrow != null) arrow.RenderTransform = new RotateTransform(open ? 0 : -90);

            if (card.Child is StackPanel sp && sp.Children[0] is Grid head)
            {
                head.MouseLeftButtonDown += (s, e) =>
                {
                    bool now = !get();
                    set(now);
                    body.Visibility = now ? Visibility.Visible : Visibility.Collapsed;
                    if (arrow != null) arrow.RenderTransform = new RotateTransform(now ? 0 : -90);
                    if (now && _last != null) Render(_last);
                    ResizeKeepBottom();
                    SaveSettings();
                    e.Handled = true;
                };
            }
        }

        // ---- 链路质量 ----
        private Border BuildQualityCard()
        {
            var card = MakeCard("链路质量", out _qualityRows, null);
            var sp = (StackPanel)card.Child;
            var head = (Grid)sp.Children[0];
            _qualityArrow = (Path)((Grid)head).Children[1];
            BindCollapse(card, _qualityRows, _qualityArrow, () => _cardQuality, v => _cardQuality = v);
            return card;
        }

        // ---- 探针 ----
        private Border BuildProbeCard()
        {
            var card = MakeCard("探针分层", out _probeRows, null);
            var head = (Grid)((StackPanel)card.Child).Children[0];
            _probeArrow = (Path)head.Children[1];
            BindCollapse(card, _probeRows, _probeArrow, () => _cardProbe, v => _cardProbe = v);
            return card;
        }

        // ---- 网卡 ----
        private Border BuildIfaceCard()
        {
            var card = MakeCard("各网卡速率", out _ifaceRows, null);
            var head = (Grid)((StackPanel)card.Child).Children[0];
            _ifaceArrow = (Path)head.Children[1];
            BindCollapse(card, _ifaceRows, _ifaceArrow, () => _cardIfaces, v => _cardIfaces = v);
            return card;
        }

        // ---- 更多：出口 / 无线 / 连接 / 断线 ----
        private Border BuildMoreCard()
        {
            var card = MakeCard("出口与连接", out _moreBody, null);
            var head = (Grid)((StackPanel)card.Child).Children[0];
            _moreArrow = (Path)head.Children[1];
            BindCollapse(card, _moreBody, _moreArrow, () => _cardMore, v => _cardMore = v);
            return card;
        }

        // ---- 底部动作 ----
        private Grid BuildPills()
        {
            var g = Row(0, 6, 0, 6, 0, 6, 0);
            g.Margin = new Thickness(0, 0, 0, 0);
            AddPill(g, 0, "复制诊断", "把当前快照复制到剪贴板（贴给别人看）", CopyDiag);
            AddPill(g, 2, "暂停", "暂停采样，窗口保留", () =>
            {
                _paused = !_paused;
                if (_paused) _stateText.Text = "已暂停";
            });
            AddPill(g, 4, "重置", "清空 RTT 基线 / 丢包 / 断线记录", ResetStats);
            AddPill(g, 6, "隐藏", "隐藏到托盘，点托盘图标恢复", ToggleWindow);
            return g;
        }

        private void AddPill(Grid g, int col, string text, string tip, Action click)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = Brush("#12FFFFFF"),
                BorderBrush = Brush("#1CFFFFFF"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(0, 6, 0, 6),
                Cursor = Cursors.Hand,
                ToolTip = tip
            };
            var t = Label(text, 10, "#B9C3D0");
            t.HorizontalAlignment = HorizontalAlignment.Center;
            b.Child = t;
            b.MouseEnter += (_, __) => b.Background = Brush("#1FFFFFFF");
            b.MouseLeave += (_, __) => b.Background = Brush("#12FFFFFF");
            b.MouseLeftButtonDown += (_, e) => { click(); e.Handled = true; };
            Put(g, col, b);
        }

        private void CopyDiag()
        {
            try
            {
                var s = _last;
                if (s == null) return;
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"NetPulse {DateTime.Now:yyyy-MM-dd HH:mm:ss}  状态={s.Health}");
                sb.AppendLine($"下行 {Engine.FmtRate(s.PhysDown)}  上行 {Engine.FmtRate(s.PhysUp)}");
                sb.AppendLine($"RTT {s.Stats.RttNow:N0}ms  基线 {s.Stats.MinRtt:N0}ms  抖动 {s.Stats.Jitter:N1}ms  丢包 {s.Stats.LossPct:N1}%  重传 {s.Stats.Retrans:N2}%");
                sb.AppendLine($"出口 {s.ActiveIface?.Name}  网关 {s.Gateway}  {s.Proxy.RouteMode}  tun={s.Proxy.TunIfDesc}");
                foreach (var p in s.Probes)
                    sb.AppendLine($"  {p.Name,-8} {p.Type,-4} {(p.Pending ? "…" : p.Ok ? p.RttMs + "ms" : "超时"),-7} loss {p.LossPct:N0}%");
                foreach (var i in s.ThroughputRows.Where(x => x.Status == "Up"))
                    sb.AppendLine($"  [{i.Category}] {i.Name} ↓{Engine.FmtRate(i.DownBps)} ↑{Engine.FmtRate(i.UpBps)} ×{i.Bindings}");
                foreach (var c in s.Connections)
                {
                    string tag = c.IsProxy ? " [代理]" : c.ViaProxy ? $" (经:{c.ProxyPort})" : "";
                    string rate = s.TrafficAvailable ? $" ↓{Engine.FmtRate(c.DownBps)} ↑{Engine.FmtRate(c.UpBps)}" : "";
                    sb.AppendLine($"  [进程] {c.Name}{tag}{rate} ({c.Count}连)");
                }
                foreach (var r in s.HealthReasons) sb.AppendLine("  · " + r);
                Clipboard.SetText(sb.ToString());
                Flash("已复制诊断");
            }
            catch { Flash("复制失败"); }
        }

        private void ResetStats()
        {
            try
            {
                _histDown.Clear(); _histRtt.Clear();
                _engine.ResetStats();
                Flash("统计已重置");
            }
            catch { }
        }

        private void Flash(string msg)
        {
            _diagHint.Text = msg;
            _diagHint.Visibility = Visibility.Visible;
            if (_flashTimer == null)
            {
                _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _flashTimer.Tick += (_, __) => { _diagHint.Visibility = Visibility.Collapsed; _flashTimer.Stop(); };
            }
            _flashTimer.Stop();
            _flashTimer.Start();
        }

        // ======================= 自绘右键菜单 =======================

        private void ShowMenu()
        {
            _menuPopup.Child = BuildMenuBorder();
            _menuPopup.IsOpen = true;
        }

        /// <summary>把菜单视觉单独造出来（右键菜单用它，自检截图也用它）。</summary>
        private Border BuildMenuBorder()
        {
            var panel = new StackPanel { Margin = new Thickness(0, 3, 0, 3), MinWidth = 188 };

            AddMenuRow(panel, "展开 / 收起详情", () => SetExpanded(!_expanded), right: _expanded ? "⌃" : "⌄");
            AddMenuRow(panel, _paused ? "继续采样" : "暂停采样", TogglePause, check: _paused);
            AddMenuRow(panel, "窗口置顶", () => { Topmost = !Topmost; SaveSettings(); }, check: Topmost);
            AddMenuSeparator(panel);
            AddMenuRow(panel, "编辑探针目标…", OpenProbeEditor, accent: true);
            AddMenuRow(panel, "打开位置设置", OpenLocationSettings);
            AddMenuRow(panel, "复制诊断", CopyDiag);
            AddMenuRow(panel, "重置统计", ResetStats);
            AddMenuRow(panel, "显示判定理由", ShowReasons);
            AddMenuSeparator(panel);
            AddMenuRow(panel, "隐藏到托盘", Hide);
            AddMenuRow(panel, "退出", () => { TrayDispose(); Close(); }, danger: true);

            var border = new Border
            {
                Background = Brush("#141A23"),
                BorderBrush = Brush("#2C3746"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(0, 2, 0, 2),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 2, Opacity = 0.55 },
                Child = panel
            };

            return border;
        }

        private void AddMenuRow(StackPanel host, string text, Action click, bool check = false, bool danger = false,
                                  bool accent = false, string right = null)
        {
            var g = Row(0, 10, 14);
            g.Height = 29;

            var t = Label(text, 11.5, danger ? "#FF8A80" : accent ? C_GOLD : "#D7DEE8");
            Put(g, 0, t);

            var mark = Label(check ? "✓" : (right ?? ""), check ? 10.5 : 9, check ? C_GOLD : C_DIM);
            mark.HorizontalAlignment = HorizontalAlignment.Right;
            Put(g, 2, mark);

            var row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(4, 0, 4, 0),
                Padding = new Thickness(10, 0, 9, 0),
                Cursor = Cursors.Hand,
                Child = g
            };
            row.MouseEnter += (_, __) => row.Background = Brush(danger ? "#2AFFFFFF" : "#1BFFFFFF");
            row.MouseLeave += (_, __) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonDown += (_, e) =>
            {
                _menuPopup.IsOpen = false;
                click();
                e.Handled = true;
            };
            host.Children.Add(row);
        }

        private void AddMenuSeparator(StackPanel host) => host.Children.Add(new Border
        {
            Height = 1,
            Background = Brush("#1CFFFFFF"),
            Margin = new Thickness(10, 4, 10, 4)
        });

        private void TogglePause()
        {
            _paused = !_paused;
            if (!_paused && _last == null) return;
            if (_paused) { _stateText.Text = "已暂停"; }
            else if (_last != null) { _stateText.Text = Palette.Get(_last.Health).Label; }
        }

        private void ShowReasons()
        {
            var s = _last;
            string txt = s == null ? "还没采到样本" : string.Join("\n", s.HealthReasons.Select(r => "· " + r));
            MessageBox.Show(txt, "NetPulse 判定理由", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void OpenLocationSettings()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-location") { UseShellExecute = true }); }
            catch { }
        }

        private void OpenProbeEditor()
        {
            var w = new ProbeEditorWindow(() =>
            {
                _engine.ReloadProbes();
                if (_last != null) Render(_last);
                Flash("探针已重载");
            })
            {
                Owner = this,
                ShowInTaskbar = false
            };
            // 跟随主窗口位置，别跑到屏幕另一头
            w.Left = Left + (ActualWidth - w.Width) / 2;
            w.Top = Math.Max(SystemParameters.WorkArea.Top + 8, Top - 40);
            w.ShowDialog();
        }

        // ======================= 渲染 =======================

        private async void OnTick(object sender, EventArgs e)
        {
            if (_paused || _isCapturing) return;
            _isCapturing = true;
            try
            {
                var sample = await Task.Run(() => _engine.Capture());
                if (_paused) return;
                _last = sample;
                Render(sample);
                DrawChart(sample);
                if (_expanded)
                {
                    int pCount = sample.Probes.Count;
                    int iCount = sample.ThroughputRows.Count(x => x.Status == "Up" && (x.Category == "wifi" || x.Category == "ethernet" || x.Category == "tunnel"));
                    int cCount = Math.Min(5, sample.Connections?.Count ?? 0);
                    if (pCount != _lastProbeCount || iCount != _lastIfaceCount || cCount != _lastConnCount)
                    {
                        _lastProbeCount = pCount;
                        _lastIfaceCount = iCount;
                        _lastConnCount = cCount;
                        ResizeKeepBottom();
                    }
                }
            }
            catch
            {
                _stateText.Text = "采集异常";
                _stateText.Foreground = Brush("#FF6B5E");
            }
            finally
            {
                _isCapturing = false;
            }
        }

        private void Render(Sample s)
        {
            var pal = Palette.Get(s.Health);
            _stateText.Text = pal.Label;
            _stateText.Foreground = Brush(pal.Text);
            _stateDot.Fill = Brush(pal.Text);
            UpdateTrayIcon(s.Health);
            _stateText.ToolTip = s.HealthReasons.Count > 0
                ? string.Join("\n", s.HealthReasons.Select(r => "· " + r))
                : "各项指标正常";

            var d = RatePair(s.PhysDown);
            _downVal.Text = d.Item1;
            _downUnit.Text = d.Item2;
            var u = RatePair(s.PhysUp);
            _upVal.Text = u.Item1;
            _upUnit.Text = u.Item2;

            if (_miniFoot != null && !_expanded)
            {
                string rtt = s.Stats.RttNow > 0 ? $"{s.Stats.RttNow:N0} ms" : "--";
                _miniFoot.Text = $"RTT {rtt}   抖动 {s.Stats.Jitter:N1}   丢包 {s.Stats.LossPct:N0}%   {s.ActiveIface?.Name ?? "--"}";
                _miniFoot.Foreground = Brush(s.Stats.LossPct >= 10 ? "#FF9D97" : C_MUTED);
            }

            if (_expanded && _cardQuality) RenderQuality(s);
            if (_expanded && _cardProbe) RenderProbes(s);
            if (_expanded && _cardIfaces) RenderIfaces(s);
            if (_expanded && _cardMore) RenderMore(s);
        }

        private void RenderQuality(Sample s)
        {
            _qualityRows.Children.Clear();
            var rows = new (string Label, string Value, string Color, string Tip, bool Warn)[]
            {
                ("RTT", $"{s.Stats.RttNow,4:N0} ms", "#DBE4EE", "所有公网探针的平均往返时延", s.Stats.RttNow >= 150),
                ("RTT 基线", $"{s.Stats.MinRtt,4:N0} ms", C_GOLD_DIM, "近 5 分钟同一目标的 P10，作为对比基准", false),
                ("抖动", $"{s.Stats.Jitter,4:N1} ms", s.Stats.Jitter > 50 ? "#F0B429" : "#DBE4EE",
                    "相邻采样 RTT 差值的平均（跳过断档）", s.Stats.Jitter > 50),
                ("探针丢包", $"{s.Stats.LossPct,4:N1} %", s.Stats.LossPct >= 10 ? "#FF6B5E" : "#DBE4EE",
                    "最近 30 轮 × 全部探针里失败的比例（不是“整秒全灭”）", s.Stats.LossPct >= 10),
                ("TCP 重传", $"{s.Stats.Retrans,4:N2} %", s.Stats.Retrans >= 8 ? "#FF6B5E" : "#DBE4EE",
                    "系统全局 TCP 重传段 / 发送段（不含 QUIC）", s.Stats.Retrans >= 8),
            };

            int i = 0;
            foreach (var r in rows)
            {
                if (i > 0) _qualityRows.Children.Add(Divider());
                var g = Row(0, 0);
                g.Margin = new Thickness(0, 4, 0, 4);
                g.ToolTip = r.Tip;
                Put(g, 0, Label(r.Label, 10.5, C_MUTED));
                var v = Mono(r.Value, 11, r.Color);
                v.HorizontalAlignment = HorizontalAlignment.Right;
                Put(g, 1, v);
                _qualityRows.Children.Add(g);
                i++;
            }
        }

        private void RenderProbes(Sample s)
        {
            _probeRows.Children.Clear();

            // 表头
            var hdr = Row(0, 44, 58, 52);
            Put(hdr, 0, Label("目标", 9, C_DIM));
            Put(hdr, 1, RightLabel("方式", 9, C_DIM));
            Put(hdr, 2, RightLabel("RTT", 9, C_DIM));
            Put(hdr, 3, RightLabel("丢包", 9, C_DIM));
            _probeRows.Children.Add(hdr);
            _probeRows.Children.Add(new Border { Height = 1, Background = Brush("#12FFFFFF"), Margin = new Thickness(0, 4, 0, 3) });

            foreach (var p in s.Probes)
            {
                string rtt = p.Pending ? "…" : p.Ok ? $"{p.RttMs} ms" : (p.Dead ? "不可达" : "超时");
                string color = p.Pending ? C_DIM : p.Ok ? (p.RttMs >= 150 ? "#F0B429" : "#DBE4EE")
                              : (p.Dead ? "#8A5A5A" : "#FF6B5E");
                if (p.Type == "ARP") rtt = p.Ok ? "可达" : "无响应";

                var g = Row(0, 44, 58, 52);
                g.Margin = new Thickness(0, 3, 0, 3);
                g.ToolTip = $"{p.Name} · {p.Type} · {p.Ip}\n最近 30 次丢包 {p.LossPct:N0}%";
                Put(g, 0, Label(p.Name, 10.5, "#C7D0DC"));
                Put(g, 1, RightLabel(p.Type, 9, C_DIM));
                var v = Mono(rtt, 10.5, color);
                v.HorizontalAlignment = HorizontalAlignment.Right;
                Put(g, 2, v);
                var l = Mono(p.Dead ? "—" : $"{p.LossPct:N0}%", 10, p.Dead ? "#6A4A4A" : p.LossPct > 0 ? "#F0B429" : C_DIM);
                l.HorizontalAlignment = HorizontalAlignment.Right;
                Put(g, 3, l);
                _probeRows.Children.Add(g);
            }
        }

        private void RenderIfaces(Sample s)
        {
            _ifaceRows.Children.Clear();

            var hdr = Row(0, 40, 72, 72);
            Put(hdr, 0, Label("网卡", 9, C_DIM));
            Put(hdr, 1, RightLabel("下行", 9, C_DIM));
            Put(hdr, 2, RightLabel("上行", 9, C_DIM));
            _ifaceRows.Children.Add(hdr);
            _ifaceRows.Children.Add(new Border { Height = 1, Background = Brush("#12FFFFFF"), Margin = new Thickness(0, 4, 0, 3) });

            var list = s.ThroughputRows
                .Where(x => x.Status == "Up" && (x.Category == "wifi" || x.Category == "ethernet" || x.Category == "tunnel"))
                .OrderBy(x => x.Category == "wifi" ? 0 : x.Category == "ethernet" ? 1 : 2)
                .ThenByDescending(x => x.DownBps)
                .Take(5).ToList();

            var cmap = new Dictionary<string, string>
            {
                ["wifi"] = "无线", ["ethernet"] = "有线", ["tunnel"] = "隧道", ["virtual"] = "虚拟", ["other"] = "其他"
            };

            foreach (var i in list)
            {
                bool tun = i.Category == "tunnel";
                var g = Row(0, 40, 72, 72);
                g.Margin = new Thickness(0, 3, 0, 3);
                g.ToolTip = $"{i.Desc}\n合并了 {i.Bindings} 个绑定层（只取一个代表值，不是相加）";
                string name = i.Bindings > 1 ? $"{i.Name} ×{i.Bindings}" : i.Name;
                Put(g, 0, Label(name, 10.5, tun ? "#9FB0C6" : "#C7D0DC"));
                Put(g, 1, RightMono(Engine.FmtRate(i.DownBps), 10, tun ? C_MUTED : C_GOLD));
                Put(g, 2, RightMono(Engine.FmtRate(i.UpBps), 10, "#B7C1CE"));
                _ifaceRows.Children.Add(g);
            }

            if (list.Count == 0)
            {
                var e = Label("没有活动网卡", 10, C_DIM);
                e.Margin = new Thickness(0, 4, 0, 2);
                _ifaceRows.Children.Add(e);
            }
        }

        private void RenderMore(Sample s)
        {
            _moreBody.Children.Clear();

            // 出口链
            var chain = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var nodes = new[] { "本机", string.IsNullOrEmpty(s.Gateway) ? "--" : s.Gateway, s.ActiveIface?.Name ?? "--", "公网" };
            for (int i = 0; i < nodes.Length; i++)
            {
                if (i > 0) chain.Children.Add(Label("→", 9, "#3F4854"));
                var b = new Border
                {
                    Background = Brush("#12FFFFFF"),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(0, 1, 0, 1)
                };
                b.Child = Label(nodes[i], 9.5, "#9FB0C6");
                chain.Children.Add(b);
            }
            _moreBody.Children.Add(chain);

            string mode = s.Proxy.RouteMode switch
            {
                "global" => "全局 · 全部走 TUN",
                "rule" => "规则 · 部分走 TUN",
                "tun-only" => "仅 TUN",
                "direct-out" => "代理在跑 · 目标直连",
                _ => "无代理 · 直连"
            };
            var route = Label($"出口：{mode}" + (string.IsNullOrEmpty(s.Proxy.TunIfDesc) ? "" : $"  ({s.Proxy.TunIfDesc})"), 9.5, C_MUTED);
            route.Margin = new Thickness(0, 0, 0, 8);
            _moreBody.Children.Add(route);

            var w = s.Wifi;
            if (w != null && !w.Connected && !string.IsNullOrEmpty(w.Reason))
            {
                string tip = w.Reason.Contains("位置") ? "（右键 → 打开位置设置）" : "";
                var hint = Label("无线：" + w.Reason + tip, 9.5, C_DIM);
                hint.Margin = new Thickness(0, 0, 0, 7);
                _moreBody.Children.Add(hint);
            }
            if (w != null && w.Connected && !string.IsNullOrEmpty(w.Ssid))
            {
                var g = Row(0, 0, 0);
                g.Margin = new Thickness(0, 0, 0, 7);
                Put(g, 0, Label(w.Ssid, 10, "#C7D0DC"));
                Put(g, 1, RightMono($"{w.SignalPct}% {w.Rssi}dBm", 9.5, w.SignalPct >= 70 ? C_GOLD : "#F0B429"));
                Put(g, 2, RightMono($"{w.Band} {(int)w.RxMbps}M", 9.5, C_DIM));
                _moreBody.Children.Add(g);
            }

            if (s.Connections != null && s.Connections.Count > 0)
            {
                _moreBody.Children.Add(new Border { Height = 1, Background = Brush(C_DIV), Margin = new Thickness(0, 1, 0, 5) });
                _moreBody.Children.Add(Label(s.TrafficAvailable ? "软件流量与连接" : "连接数最多", 9, C_DIM));
                foreach (var p in s.Connections.Take(5))
                {
                    string tag = p.IsProxy ? " [代理]" : p.ViaProxy ? $" (经:{p.ProxyPort})" : "";
                    string nameText = p.Name + tag;
                    string peers = p.Peers.Length > 0 ? string.Join(", ", p.Peers) : "-";
                    if (s.TrafficAvailable)
                    {
                        var g = Row(0, 62, 62);
                        g.Margin = new Thickness(0, 2, 0, 0);
                        g.ToolTip = $"{nameText} · PID {p.Pid} · {p.Count} 个连接\n对端: {peers}";
                        var nameLbl = Label(nameText, 9.5, p.IsProxy ? C_MUTED : "#C7D0DC");
                        nameLbl.TextTrimming = TextTrimming.CharacterEllipsis;
                        Put(g, 0, nameLbl);
                        Put(g, 1, RightMono("↓" + Engine.FmtRate(p.DownBps), 9, p.IsProxy ? C_DIM : C_GOLD));
                        Put(g, 2, RightMono("↑" + Engine.FmtRate(p.UpBps), 9, p.IsProxy ? C_DIM : "#B7C1CE"));
                        _moreBody.Children.Add(g);
                    }
                    else
                    {
                        var g = Row(0, 40, 0);
                        g.Margin = new Thickness(0, 2, 0, 0);
                        g.ToolTip = $"{nameText} · PID {p.Pid}\n对端: {peers}";
                        var nameLbl = Label(nameText, 10, p.IsProxy ? C_MUTED : "#C7D0DC");
                        nameLbl.TextTrimming = TextTrimming.CharacterEllipsis;
                        Put(g, 0, nameLbl);
                        Put(g, 1, RightMono(p.Count.ToString(), 10, C_MUTED));
                        Put(g, 2, RightMono(p.Peers.Length > 0 ? p.Peers[0] : "-", 9, C_DIM));
                        _moreBody.Children.Add(g);
                    }
                }
            }

            _moreBody.Children.Add(new Border { Height = 1, Background = Brush(C_DIV), Margin = new Thickness(0, 6, 0, 5) });
            var outage = Label(s.OutageCount == 0 ? "本次运行无断线" : s.LastOutageText,
                9.5, s.OutageCount == 0 ? "#6EE7A8" : (s.IsDown ? "#FF9D97" : "#F0B429"));
            _moreBody.Children.Add(outage);
        }

        private static TextBlock RightLabel(string text, double size, string color)
        {
            var t = Label(text, size, color);
            t.HorizontalAlignment = HorizontalAlignment.Right;
            return t;
        }

        private static TextBlock RightMono(string text, double size, string color)
        {
            var t = Mono(text, size, color);
            t.HorizontalAlignment = HorizontalAlignment.Right;
            return t;
        }

        private static (string, string) RatePair(double bps)
        {
            if (bps >= 1073741824) return ($"{bps / 1073741824:N2}", "GB/s");
            if (bps >= 1048576) return ($"{bps / 1048576:N2}", "MB/s");
            if (bps >= 1024) return ($"{bps / 1024:N0}", "KB/s");
            return ($"{bps:N0}", "B/s");
        }

        // ======================= 图表 =======================

        private void DrawChart(Sample s)
        {
            _histDown.Add(s.PhysDown);
            _histRtt.Add(s.Stats.RttNow);
            while (_histDown.Count > HistLen) _histDown.RemoveAt(0);
            while (_histRtt.Count > HistLen) _histRtt.RemoveAt(0);

            _chart.Children.Clear();
            int n = _histDown.Count;
            double w = _chart.ActualWidth > 10 ? _chart.ActualWidth : 280;
            double h = _chart.ActualHeight > 10 ? _chart.ActualHeight : 62;
            if (n < 2) return;

            // 上限取 P90 * 1.15：给突发留一点头，又不会被一次尖峰压平
            var sorted = _histDown.OrderBy(x => x).ToArray();
            double p90 = sorted[Math.Min(sorted.Length - 1, (int)Math.Floor(sorted.Length * 0.9))];
            double maxBytes = Math.Max(1024, p90 * 1.15);
            _axisTop.Text = FmtAxis(maxBytes);
            _axisMid.Text = FmtAxis(maxBytes / 2);

            double rttMax = 50;
            foreach (var v in _histRtt) if (v > rttMax) rttMax = v;
            rttMax *= 1.1;
            _rttAxis.Text = $"{rttMax:N0}ms";

            double step = w / (n - 1);

            // 网格线
            for (int i = 0; i <= 2; i++)
            {
                double y = i * (h - 4) / 2 + 2;
                _chart.Children.Add(new Line
                {
                    X1 = 0, X2 = w, Y1 = y, Y2 = y,
                    Stroke = Brush(i == 2 ? "#1BFFFFFF" : "#0DFFFFFF"),
                    StrokeThickness = 1
                });
            }

            // 吞吐面积 + 折线
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(0, h), true, true);
                for (int i = 0; i < n; i++)
                    ctx.LineTo(new Point(i * step, Y(_histDown[i], maxBytes, h)), true, false);
                ctx.LineTo(new Point((n - 1) * step, h), true, false);
                ctx.Close();
            }
            area.Freeze();
            var gold = (Color)ColorConverter.ConvertFromString(C_GOLD);
            var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(90, gold.R, gold.G, gold.B), 0));
            fill.GradientStops.Add(new GradientStop(Color.FromArgb(0, gold.R, gold.G, gold.B), 1));
            _chart.Children.Add(new Path { Data = area, Fill = fill });

            var line = new StreamGeometry();
            using (var ctx = line.Open())
            {
                for (int i = 0; i < n; i++)
                {
                    var pt = new Point(i * step, Y(_histDown[i], maxBytes, h));
                    if (i == 0) ctx.BeginFigure(pt, false, false);
                    else ctx.LineTo(pt, true, false);
                }
            }
            line.Freeze();
            _chart.Children.Add(new Path
            {
                Data = line,
                Stroke = Brush(C_GOLD),
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round
            });

            // RTT 虚线
            var rtt = new StreamGeometry();
            bool any = false;
            using (var ctx = rtt.Open())
            {
                for (int i = 0; i < n && i < _histRtt.Count; i++)
                {
                    double r = _histRtt[i];
                    if (r <= 0) { any = false; continue; }
                    var pt = new Point(i * step, Y(r, rttMax, h));
                    if (!any) { ctx.BeginFigure(pt, false, false); any = true; }
                    else ctx.LineTo(pt, true, false);
                }
            }
            rtt.Freeze();
            _chart.Children.Add(new Path
            {
                Data = rtt,
                Stroke = Brush(C_BLUE),
                StrokeThickness = 1.2,
                StrokeDashArray = new DoubleCollection { 2, 1.8 },
                Opacity = 0.85
            });
        }

        private static double Y(double v, double max, double h)
        {
            double y = h - (v / max) * (h - 6) - 2;
            return Math.Max(1, Math.Min(h - 1, y));   // 超出量程的尖峰贴顶，不画到画布外
        }

        private static string FmtAxis(double bps)
        {
            if (bps >= 1048576) return $"{bps / 1048576:0.#}M";
            if (bps >= 1024) return $"{bps / 1024:0}K";
            return $"{bps:0}";
        }

        // ======================= 展开 / 收起 =======================

        private void SetExpanded(bool on, bool keepBottom = true)
        {
            _expanded = on;
            var visible = on ? Visibility.Visible : Visibility.Collapsed;
            SetCardVisibility(_qualityRows, visible);
            SetCardVisibility(_probeRows, visible);
            SetCardVisibility(_ifaceRows, visible);
            SetCardVisibility(_moreBody, visible);
            _moreBody.Visibility = _cardMore ? Visibility.Visible : Visibility.Collapsed;

            _chevron.RenderTransform = new RotateTransform(on ? 180 : 0);
            if (_pills != null) _pills.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (_miniFoot != null) _miniFoot.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            if (on && _last != null) Render(_last);
            ResizeKeepBottom(keepBottom);
            SaveSettings();
        }

        private static void SetCardVisibility(StackPanel body, Visibility v)
        {
            if (body?.Parent is StackPanel sp && sp.Parent is Border card)
                card.Visibility = v;
        }

        private void ResizeKeepBottom(bool keep = true)
        {
            double bottom = Top + ActualHeight;
            SizeToContent = SizeToContent.Height;
            UpdateLayout();
            if (keep && !double.IsNaN(bottom))
            {
                var wa = SystemParameters.WorkArea;
                Top = Math.Min(bottom - ActualHeight, wa.Bottom);
                if (Top < wa.Top) Top = wa.Top;
            }
        }

        private void SnapToEdges()
        {
            var wa = SystemParameters.WorkArea;
            double snap = 18;
            if (Math.Abs(Left - wa.Left) < snap) Left = wa.Left;
            if (Math.Abs(wa.Right - (Left + ActualWidth)) < snap) Left = wa.Right - ActualWidth;
            if (Math.Abs(Top - wa.Top) < snap) Top = wa.Top;
            if (Math.Abs(wa.Bottom - (Top + ActualHeight)) < snap) Top = wa.Bottom - ActualHeight;
        }

        // ======================= 自检 =======================

        private void RunSelfTest()
        {
            _timer.Stop();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    for (int i = 0; i < 8; i++)
                    {
                        _last = _engine.Capture();
                        Render(_last);
                        DrawChart(_last);
                        DoEvents();
                        System.Threading.Thread.Sleep(700);
                    }
                    SetExpanded(false, keepBottom: false);
                    DoEvents();
                    var outDir = IoPath.Combine(AppContext.BaseDirectory, "selftest");
                    Directory.CreateDirectory(outDir);
                    SavePng(IoPath.Combine(outDir, "wpf-collapsed.png"));
                    SetExpanded(true, keepBottom: false);
                    DoEvents();
                    SavePng(IoPath.Combine(outDir, "wpf-expanded.png"));
                    File.WriteAllText(IoPath.Combine(outDir, "size.txt"), $"{ActualWidth}x{ActualHeight}");
                    Environment.Exit(0);
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(IoPath.Combine(AppContext.BaseDirectory, "selftest-error.log"), ex.ToString()); } catch { }
                    Environment.Exit(1);
                }
            }), DispatcherPriority.ApplicationIdle);
        }

        private static void DoEvents()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        /// <summary>自检用：用窗口自己的引擎采一次，保证截图里的历史和界面是同一份。</summary>
        public void CaptureForTest()
        {
            _last = _engine.Capture();
            Render(_last);
            DrawChart(_last);
        }

        public void ApplySample(Sample s)
        {
            _last = s;
            Render(s);
            DrawChart(s);
        }

        public void RenderToPng(string path) => SavePng(path);

        /// <summary>自检：把右键菜单渲染成 PNG（弹层不在窗口视觉树里，得单独排版渲染）。</summary>
        /// <summary>只给截图用：塞一条假的无线信息，展开"出口与连接"后出一张图。</summary>
        public void PreviewFakeWifi(string path)
        {
            _last = _engine.Capture();
            _last.Wifi = new WifiInfo
            {
                Available = true,
                Connected = true,
                Ssid = "Campus-WLAN",
                SignalPct = 78,
                Rssi = -58,
                Band = "5G",
                RxMbps = 866,
                TxMbps = 866
            };
            _cardMore = true;
            SetExpanded(true, keepBottom: false);
            Render(_last);
            DrawChart(_last);
            UpdateLayout();
            SavePng(path);
        }

        public void RenderMenuPng(string path)
        {
            var b = BuildMenuBorder();
            b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            b.Arrange(new Rect(new Point(0, 0), b.DesiredSize));
            b.UpdateLayout();
            var w = (int)Math.Ceiling(b.DesiredSize.Width);
            var h = (int)Math.Ceiling(b.DesiredSize.Height);
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(b);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
        }

        public void ExpandForTest()
        {
            SetExpanded(true, keepBottom: false);
        }

        public void CollapseForTest()
        {
            SetExpanded(false, keepBottom: false);
        }

        public void SavePng(string path)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new RenderTargetBitmap(
                (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX),
                (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(this);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
        }
    }
}
