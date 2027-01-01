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
        static void Main(string[] args)
        {
            var isAfterUpdate = args.Length > 0 && args[0] == Updater.AFTER_UPDATE_ARG;
            if (isAfterUpdate)
                Updater.WaitForPreviousVersion(args);

            if (!acquireMutex())
                return;

            enableMulticoreJit();
            if (Updater.IsSupported)
                Updater.CleanUp();

            Application.Run(new TrayIcon(isAfterUpdate));
        }


        /// <summary>
        /// Returns false if the app is already running
        /// </summary>
        private static bool acquireMutex()
        {
            try { return mutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { return true; } // the replaced version ended while this one was waiting for it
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
