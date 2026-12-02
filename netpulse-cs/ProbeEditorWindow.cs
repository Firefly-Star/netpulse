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
    /// <summary>编辑探针列表：一个深色小窗，带四个预设。</summary>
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

            var path = Label(ProbeConfig.PresetText(0).Length > 0 ? AppPaths.Probes : "", 9, C_DIM);
            path.Text = "保存位置：" + AppPaths.Probes;
            path.TextTrimming = TextTrimming.CharacterEllipsis;
            path.Margin = new Thickness(0, 0, 0, 8);
            root.Children.Add(path);

            // ---- 预设 ----
            var presetRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            for (int i = 0; i < ProbeConfig.Presets.Length; i++)
            {
                int idx = i;
                var preset = ProbeConfig.Presets[i];
                var b = new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Background = Brush("#14FFFFFF"),
                    BorderBrush = Brush("#1FFFFFFF"),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(9, 4, 9, 4),
                    Margin = new Thickness(0, 0, 6, 4),
                    Cursor = Cursors.Hand,
                    ToolTip = preset.Hint
                };
                b.Child = Label(preset.Name, 10, "#C7D0DC");
                b.MouseEnter += (_, __) => b.Background = Brush("#22FFFFFF");
                b.MouseLeave += (_, __) => b.Background = Brush("#14FFFFFF");
                b.MouseLeftButtonDown += (_, e) =>
                {
                    _box.Text = ProbeConfig.PresetText(idx);
                    _err.Visibility = Visibility.Collapsed;
                    e.Handled = true;
                };
                presetRow.Children.Add(b);
            }
            root.Children.Add(presetRow);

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

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Close(); e.Handled = true; }
                else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { Save(); e.Handled = true; }
            };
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
}
