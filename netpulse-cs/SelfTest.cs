using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NetPulse
{
    internal static class SelfTest
    {
        public static int Run()
        {
            var log = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "selftest-log.txt");
            void L(string m) { try { File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {m}\n"); } catch { } }
            try
            {
                L("SelfTest start");
                var win = new MainWindow(noTopMost: true, startExpanded: false);
                L("window ctor done");
                win.Show();
                Pump();
                L("window shown");

                for (int i = 0; i < 18; i++)
                {
                    win.CaptureForTest();
                    Pump();
                    System.Threading.Thread.Sleep(800);
                }
                L("samples done");

                win.ExpandForTest();
                Pump();

                var outDir = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "selftest");
                Directory.CreateDirectory(outDir);
                win.RenderToPng(Path.Combine(outDir, "wpf-expanded.png"));
                L($"saved expanded {win.ActualWidth}x{win.ActualHeight}");

                win.CollapseForTest();
                Pump();
                win.RenderToPng(Path.Combine(outDir, "wpf-collapsed.png"));
                L($"saved collapsed {win.ActualWidth}x{win.ActualHeight}");

                win.RenderMenuPng(Path.Combine(outDir, "menu.png"));
                L("saved menu");

                var ed = new ProbeEditorWindow(null);
                ed.Show();
                Pump();
                var dpi = VisualTreeHelper.GetDpi(ed);
                var rtb2 = new RenderTargetBitmap(
                    (int)Math.Ceiling(ed.ActualWidth * dpi.DpiScaleX),
                    (int)Math.Ceiling(ed.ActualHeight * dpi.DpiScaleY),
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb2.Render(ed);
                var enc2 = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc2.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb2));
                using (var fs = File.Create(Path.Combine(outDir, "editor.png"))) enc2.Save(fs);
                ed.Close();
                L($"saved editor {ed.ActualWidth}x{ed.ActualHeight}");

                win.Close();
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "selftest-error.log"), ex.ToString()); } catch { }
                return 1;
            }
        }

        private static void Pump()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
    }
}
