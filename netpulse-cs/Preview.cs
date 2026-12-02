using System;
using System.IO;
using System.Windows.Threading;

namespace NetPulse
{
    /// <summary>只给截图用：造一条假的无线信息，渲染成 PNG（本机拿不到真实 WLAN 数据时用）。</summary>
    internal static class Preview
    {
        public static int Run()
        {
            var win = new MainWindow(noTopMost: true, startExpanded: true);
            win.Show();
            Pump();

            for (int i = 0; i < 3; i++)
            {
                win.CaptureForTest();
                Pump();
                System.Threading.Thread.Sleep(400);
            }

            var outPath = Path.Combine(AppContext.BaseDirectory, "preview.png");
            win.PreviewFakeWifi(outPath);
            Pump();
            win.Close();
            return 0;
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
