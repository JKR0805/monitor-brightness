using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace MonitorBrightness
{
    internal static class Program
    {
        private const string MutexName = @"Local\MonitorBrightnessSingleInstance_v1";
        private static readonly IntPtr HwndBroadcast = new IntPtr(0xFFFF);

        public static readonly int ShowWindowMessage = RegisterWindowMessage("MonitorBrightness_ShowWindow_v1");

        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    PostMessage(HwndBroadcast, ShowWindowMessage, IntPtr.Zero, IntPtr.Zero);
                    return;
                }

                bool startMinimized = false;
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--tray", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                        break;
                    }
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(startMinimized));
            }
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern int RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
    }
}
