using System;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Threading;
using System.Windows.Forms;
using BrightnessControl.UI;

namespace BrightnessControl
{
    static class Program
    {
        private static readonly Mutex mutex = new Mutex(false, Assembly.GetExecutingAssembly().GetName().Name);

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            if (!mutex.WaitOne(0, false))
                return;

            enableMulticoreJit();
            Application.Run(new TrayIcon());
        }


        /// <summary>
        /// Lets the runtime remember what it compiled at the startup and compile it in the background next time
        /// </summary>
        private static void enableMulticoreJit()
        {
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrightnessControl");
                Directory.CreateDirectory(folder);

                ProfileOptimization.SetProfileRoot(folder);
                ProfileOptimization.StartProfile("Startup.profile");
            }
            catch { }
        }
    }
}
