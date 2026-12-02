using System;
using System.IO;
using System.Windows;

namespace NetPulse
{
    public sealed class App : Application
    {
        private static System.Drawing.Icon MakeIcon(string hex)
        {
            var c = System.Drawing.ColorTranslator.FromHtml(hex);
            using (var bmp = new System.Drawing.Bitmap(32, 32))
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);
                using (var pen = new System.Drawing.Pen(c, 3f)) g.DrawEllipse(pen, 5, 5, 22, 22);
                using (var brush = new System.Drawing.SolidBrush(c)) g.FillEllipse(brush, 12, 12, 8, 8);
                var h = bmp.GetHicon();
                return System.Drawing.Icon.FromHandle(h);
            }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            var log = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "boot.log");
            void L(string m) { try { File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff} {m}\n"); } catch { } }
            AppDomain.CurrentDomain.UnhandledException += (s, e) => L("UNHANDLED: " + e.ExceptionObject);
            System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (s, e) =>
                { L("DISPATCHER: " + e.Exception); e.Handled = true; };

            try
            {
                L("Main start, args=" + string.Join(" ", args));

                bool noTopMost = Array.Exists(args, a => a.Equals("--no-topmost", StringComparison.OrdinalIgnoreCase));
                bool expanded  = Array.Exists(args, a => a.Equals("--expanded", StringComparison.OrdinalIgnoreCase));

                if (Array.Exists(args, a => a.Equals("--probe", StringComparison.OrdinalIgnoreCase)))
                {
                    L("probe mode");
                    Environment.Exit(ConsoleProbe.Run());
                }

                if (Array.Exists(args, a => a.Equals("--traytest", StringComparison.OrdinalIgnoreCase)))
                {
                    L("traytest start");
                    try
                    {
                        var ni = new System.Windows.Forms.NotifyIcon();
                        L("NotifyIcon ctor ok");
                        var ico = MakeIcon("#6EE7A8");
                        L("MakeIcon ok: " + ico.Width + "x" + ico.Height);
                        ni.Icon = ico;
                        ni.Text = "NetPulse";
                        ni.Visible = true;
                        L("Visible=true ok, 等待 15 秒观察托盘");
                        System.Threading.Thread.Sleep(15000);
                        L("still alive after 15s");
                        ni.Visible = false;
                        ni.Dispose();
                        L("disposed cleanly");
                    }
                    catch (Exception ex) { L("TRAYTEST ERROR: " + ex); }
                    Environment.Exit(0);
                }

                if (Array.Exists(args, a => a.Equals("--wifiparse", StringComparison.OrdinalIgnoreCase)))
                {
                    Environment.Exit(WifiParseTest.Run());
                }

                if (Array.Exists(args, a => a.Equals("--preview", StringComparison.OrdinalIgnoreCase)))
                {
                    L("preview mode");
                    Environment.Exit(Preview.Run());
                }

                if (Array.Exists(args, a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
                {
                    L("selftest mode");
                    int rc = SelfTest.Run();
                    L("selftest done rc=" + rc);
                    Environment.Exit(rc);
                }


                L("normal mode");
                var app = new App();
                L("app created");
                var win = new MainWindow(noTopMost, expanded);
                L("window created");
                app.Run(win);
                L("app exited");
            }
            catch (Exception ex)
            {
                L("FATAL: " + ex);
                throw;
            }
        }
    }
}