using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace NetPulse
{
    /// <summary>编辑探针列表：一个深色小窗，带可增删的预设。</summary>
    internal sealed class ProbeEditorWindow : Window
    {
        private const string C_BG = "#0D1117";
        private const string C_CARD = "#121821";
        private const string C_BORDER = "#242D3A";
        private const string C_TEXT = "#E6EAF0";
        private const string C_MUTED = "#8A94A3";
        private const string C_DIM = "#5A6472";
        private const string C_GOLD = "#E9C46A";

        private static readonly FontFamily MonoFont = new FontFamily("Cascadia Mono, Consolas, Courier New");

        private readonly TextBox _box;
        private readonly TextBlock _err;
        private readonly Action _onSaved;
        private WrapPanel _presetRow;

        public ProbeEditorWindow(Action onSaved)
        {
            _onSaved = onSaved;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Width = 470;
            SizeToContent = SizeToContent.Height;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei");
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

            var shell = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush(C_BORDER),
                Background = Brush(C_BG),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 26, ShadowDepth = 0, Opacity = 0.6 }
            };
            Content = shell;

            Resources.Add(typeof(ScrollBar), DarkScrollBarStyle());

            var root = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
            shell.Child = root;

            // ---- 标题栏 ----
            var head = new Grid { Margin = new Thickness(0, 0, 0, 8), Background = Brushes.Transparent };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            titleRow.Children.Add(new Border
            {
                Width = 3, Height = 12, CornerRadius = new CornerRadius(2),
                Background = Brush(C_GOLD), Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            var t = Label("探针目标", 12.5, C_TEXT);
            t.FontWeight = FontWeights.SemiBold;
            titleRow.Children.Add(t);
            head.Children.Add(titleRow);

            var close = Label("✕", 12, C_DIM);
            close.Cursor = Cursors.Hand;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(8, 0, 2, 0);
            close.MouseLeftButtonDown += (_, e) => { Close(); e.Handled = true; };
            Grid.SetColumn(close, 1);
            head.Children.Add(close);

            head.MouseLeftButtonDown += (_, e) => { try { DragMove(); } catch { } };
            root.Children.Add(head);

            var path = Label("保存位置：" + AppPaths.Probes, 9, C_DIM);
            path.TextTrimming = TextTrimming.CharacterEllipsis;
            path.Margin = new Thickness(0, 0, 0, 8);
            root.Children.Add(path);

            // ---- 预设（内置 2 个 + 用户自建，可增删）----
            _presetRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            root.Children.Add(_presetRow);
            // ---- 编辑区 ----
            _box = new TextBox
            {
                Text = ProbeConfig.Text(),
                AcceptsReturn = true,
                AcceptsTab = false,
                FontFamily = MonoFont,
                FontSize = 11.5,
                Height = 250,
                Background = Brush(C_CARD),
                Foreground = Brush("#D7DEE8"),
                CaretBrush = Brush(C_GOLD),
                SelectionBrush = Brush("#33E9C46A"),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush(C_BORDER),
                Padding = new Thickness(8, 6, 8, 6),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                TextWrapping = TextWrapping.NoWrap,

            };
            root.Children.Add(_box);

            // ---- 提示 / 错误 ----
            var hint = Label("地址可写 IP、域名，或 auto（自动取系统 DNS）/ gateway（自动取默认网关）；类型 ARP / DNS / TCP。", 9, C_DIM);
            hint.Margin = new Thickness(0, 6, 0, 0);
            hint.TextWrapping = TextWrapping.Wrap;
            root.Children.Add(hint);

            _err = Label("", 9.5, "#FF7B72");
            _err.Margin = new Thickness(0, 4, 0, 0);
            _err.TextWrapping = TextWrapping.Wrap;
            _err.Visibility = Visibility.Collapsed;
            root.Children.Add(_err);

            // ---- 底部按钮 ----
            var foot = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cancel = Pill("取消", "#C7D0DC", "#14FFFFFF");
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.MouseLeftButtonDown += (_, e) => { Close(); e.Handled = true; };
            Grid.SetColumn(cancel, 1);
            foot.Children.Add(cancel);

            var save = Pill("保存并重载", "#16200F", "#6EE7A8");
            save.MouseLeftButtonDown += (_, e) => { Save(); e.Handled = true; };
            Grid.SetColumn(save, 2);
            foot.Children.Add(save);

            root.Children.Add(foot);

            BuildPresetChips();

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Close(); e.Handled = true; }
                else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { Save(); e.Handled = true; }
            };
        }

        // ---------------- 预设 ----------------

        private void BuildPresetChips()
        {
            _presetRow.Children.Clear();
            foreach (var p in ProbeConfig.AllPresets())
            {
                var chip = new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Background = Brush("#14FFFFFF"),
                    BorderBrush = Brush("#1FFFFFFF"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 0, 6, 4),
                    Cursor = Cursors.Hand,
                    ToolTip = p.Builtin ? "内置预设" : "自定义预设"
                };

                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Label(p.Name, 10, "#C7D0DC"));

                if (!p.Builtin)
                {
                    var x = Label("✕", 8, "#7A8492");
                    x.Margin = new Thickness(6, 0, 0, 0);
                    x.Cursor = Cursors.Hand;
                    x.ToolTip = "删除这个预设";
                    string name = p.Name;
                    x.MouseLeftButtonDown += (_, e) =>
                    {
                        ProbeConfig.DeleteUserPreset(name);
                        BuildPresetChips();
                        e.Handled = true;
                    };
                    row.Children.Add(x);
                }

                chip.Child = row;
                chip.MouseEnter += (_, __) => chip.Background = Brush("#22FFFFFF");
                chip.MouseLeave += (_, __) => chip.Background = Brush("#14FFFFFF");
                string text = p.Text;
                chip.MouseLeftButtonDown += (_, e) =>
                {
                    _box.Text = text;
                    _err.Visibility = Visibility.Collapsed;
                    e.Handled = true;
                };
                _presetRow.Children.Add(chip);
            }

            var add = new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = Brush("#0FFFFFFF"),
                BorderBrush = Brush("#33E9C46A"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 4),
                Cursor = Cursors.Hand,
                ToolTip = "把当前编辑框里的内容存成一个新预设"
            };
            add.Child = Label("+  存为预设", 10, C_GOLD);
            add.MouseEnter += (_, __) => add.Background = Brush("#1AE9C46A");
            add.MouseLeave += (_, __) => add.Background = Brush("#0FFFFFFF");
            add.MouseLeftButtonDown += (_, e) => { e.Handled = true; AddPresetFlow(); };
            _presetRow.Children.Add(add);
        }

        private void AddPresetFlow()
        {
            var w = new TextPromptWindow("预设名称", "") { Owner = this };
            if (w.ShowDialog() != true) return;
            string name = (w.Value ?? "").Trim();
            if (name.Length == 0) return;

            // 名字撞内置的就不让存，免得以后分不清
            if (name == "默认" || name == "国际")
            {
                MessageBox.Show("「默认」和「国际」是内置预设，换个名字。", "NetPulse");
                return;
            }

            ProbeConfig.SaveUserPreset(name, _box.Text);
            BuildPresetChips();
        }

        private void Save()
        {
            var list = ProbeConfig.Parse(_box.Text, out int ok, out var errors);
            if (errors.Count > 0)
            {
                _err.Text = $"有 {errors.Count} 处问题：" + string.Join("；", errors.Take(2));
                _err.Visibility = Visibility.Visible;
                return;
            }
            if (ok == 0)
            {
                _err.Text = "一条有效目标都没有，至少留一条。";
                _err.Visibility = Visibility.Visible;
                return;
            }

            try
            {
                ProbeConfig.Save(_box.Text);
                _onSaved?.Invoke();
                Close();
            }
            catch (Exception ex)
            {
                _err.Text = "保存失败：" + ex.Message;
                _err.Visibility = Visibility.Visible;
            }
        }

        /// <summary>默认滚动条是浅色系统主题，放在深色框里很突兀，这里换成细的深色轨道。</summary>
        private static Style DarkScrollBarStyle()
        {
            var st = new Style(typeof(ScrollBar));
            st.Setters.Add(new Setter(BackgroundProperty, Brushes.Transparent));

            var v = new Trigger { Property = ScrollBar.OrientationProperty, Value = Orientation.Vertical };
            v.Setters.Add(new Setter(WidthProperty, 8.0));
            var h = new Trigger { Property = ScrollBar.OrientationProperty, Value = Orientation.Horizontal };
            h.Setters.Add(new Setter(HeightProperty, 8.0));
            st.Triggers.Add(v);
            st.Triggers.Add(h);

            st.Setters.Add(new Setter(TemplateProperty, TrackTemplate(true)));
            return st;
        }

        private static ControlTemplate TrackTemplate(bool vertical)
        {
            string xaml = $@"
<ControlTemplate TargetType='{{x:Type ScrollBar}}'
    xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Track x:Name='PART_Track' IsDirectionReversed='{(vertical ? "True" : "False")}'>
    <Track.Thumb>
      <Thumb>
        <Thumb.Template>
          <ControlTemplate TargetType='Thumb'>
            <Border Background='#33404F' CornerRadius='4' Margin='1'/>
          </ControlTemplate>
        </Thumb.Template>
      </Thumb>
    </Track.Thumb>
  </Track>
</ControlTemplate>";
            return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
        }

        private static Border Pill(string text, string fg, string bg)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = Brush(bg),
                Padding = new Thickness(14, 6, 14, 6),
                Cursor = Cursors.Hand
            };
            b.Child = Label(text, 10.5, fg);
            b.MouseEnter += (_, __) => b.Opacity = 0.85;
            b.MouseLeave += (_, __) => b.Opacity = 1;
            return b;
        }

        private static SolidColorBrush Brush(string hex)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static TextBlock Label(string text, double size, string color) => new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = Brush(color),
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    /// <summary>一个极简的输入框（给"存为预设"起名用）。</summary>
    internal sealed class TextPromptWindow : Window
    {
        private readonly TextBox _tb;
        public string Value { get; private set; } = "";

        public TextPromptWindow(string title, string initial)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.Height;
            Width = 300;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei");

            var shell = new Border
            {
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush("#2C3746"),
                Background = Brush("#0D1117"),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 22, ShadowDepth = 0, Opacity = 0.6 }
            };
            Content = shell;

            var root = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };
            shell.Child = root;

            var t = Label(title, 11.5, "#E6EAF0");
            t.FontWeight = FontWeights.SemiBold;
            t.Margin = new Thickness(0, 0, 0, 8);
            root.Children.Add(t);

            _tb = new TextBox
            {
                Text = initial,
                FontSize = 12,
                Background = Brush("#121821"),
                Foreground = Brush("#E6EAF0"),
                CaretBrush = Brush("#E9C46A"),
                BorderThickness = new Thickness(1),
                BorderBrush = Brush("#2C3746"),
                Padding = new Thickness(7, 5, 7, 5)
            };
            _tb.SelectAll();
            root.Children.Add(_tb);

            var foot = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cancel = Pill("取消", "#C7D0DC", "#14FFFFFF");
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.MouseLeftButtonDown += (_, e) => { Close(); e.Handled = true; };
            Grid.SetColumn(cancel, 1);
            foot.Children.Add(cancel);

            var ok = Pill("确定", "#16200F", "#6EE7A8");
            ok.MouseLeftButtonDown += (_, e) => { Accept(); e.Handled = true; };
            Grid.SetColumn(ok, 2);
            foot.Children.Add(ok);

            root.Children.Add(foot);

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Accept(); e.Handled = true; }
                else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            };

            Loaded += (_, __) => { _tb.Focus(); _tb.SelectAll(); };
        }

        private void Accept()
        {
            Value = _tb.Text ?? "";
            DialogResult = true;
            Close();
        }

        private static Border Pill(string text, string fg, string bg)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = Brush(bg),
                Padding = new Thickness(13, 5, 13, 5),
                Cursor = Cursors.Hand
            };
            b.Child = Label(text, 10.5, fg);
            b.MouseEnter += (_, __) => b.Opacity = 0.85;
            b.MouseLeave += (_, __) => b.Opacity = 1;
            return b;
        }

        private static SolidColorBrush Brush(string hex)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static TextBlock Label(string text, double size, string color) => new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = Brush(color),
            VerticalAlignment = VerticalAlignment.Center
        };
    }}
