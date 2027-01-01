using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace BrightnessControl
{
    /// <summary>
    /// Self-update from GitHub Releases (the portable build only, the Store package is updated by the Store).
    /// The latest release is never a draft nor a pre-release, so a version reaches the users once it is promoted on GitHub.
    /// The files of the running app can't be overwritten but they can be renamed: they become .old, the new ones take
    /// their place and the app restarts with --after-update [pid]. The .old files are deleted by the new instance.
    /// </summary>
    class Updater : IDisposable
    {
        public const string AFTER_UPDATE_ARG = "--after-update";

        private const string REPOSITORY = "poulicek/BrightnessControl";
        private const string API_URL = "https://api.github.com/repos/" + REPOSITORY + "/releases/latest";
        private const string DOWNLOAD_URL = "https://github.com/" + REPOSITORY + "/releases/download/";
        private const string ASSET_NAME = "BrightnessControl.zip";
        private const string EXE_NAME = "BrightnessControl.exe";
        private const string LIBRARY_NAME = "TrayToolkit.dll";

        private const int FIRST_CHECK = 60 * 1000;
        private const int CHECK_INTERVAL = 12 * 60 * 60 * 1000;
        private const int POSTPONED_CHECK = 5 * 60 * 1000;

        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly Func<bool> canRestart;
        private int isChecking;

        /// <summary>
        /// Enables the automatic checks
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// The new version is in place and the app should restart (raised on a background thread)
        /// </summary>
        public event Action RestartRequested;

        /// <summary>
        /// Result of the check the user asked for (raised on a background thread)
        /// </summary>
        public event Action<string> Notified;

        public static Version CurrentVersion { get; } = normalize(typeof(Updater).Assembly.GetName().Version);

        /// <summary>
        /// Returns false for the Store package
        /// </summary>
        public static bool IsSupported { get { return !Application.ExecutablePath.Contains("WindowsApps"); } }


        public Updater(bool enabled, Func<bool> canRestart)
        {
            this.Enabled = enabled;
            this.canRestart = canRestart;
            this.timer.Interval = FIRST_CHECK;
            this.timer.Tick += this.onTimerTick;
            this.timer.Start();
        }


        public void Dispose()
        {
            this.timer.Dispose();
        }


        private void onTimerTick(object sender, EventArgs e)
        {
            if (this.Enabled && !this.canRestart())
            {
                this.timer.Interval = POSTPONED_CHECK;
                return;
            }

            this.timer.Interval = CHECK_INTERVAL;
            if (this.Enabled)
                this.Check(false);
        }


        /// <summary>
        /// Looks for a newer version on the background and installs it
        /// </summary>
        public void Check(bool isManual)
        {
            if (Interlocked.CompareExchange(ref this.isChecking, 1, 0) != 0)
                return;

            Task.Run(async () =>
            {
                try
                {
                    var message = await this.update();
                    if (message == null)
                        this.RestartRequested?.Invoke();
                    else if (isManual)
                        this.Notified?.Invoke(message);
                }
                catch (Exception ex)
                {
                    if (isManual)
                        this.Notified?.Invoke("Update failed: " + ex.GetBaseException().Message);
                }
                finally { Interlocked.Exchange(ref this.isChecking, 0); }
            });
        }


        /// <summary>
        /// Installs the latest release. Returns null if it was installed, otherwise the reason why there was nothing to install.
        /// </summary>
        private async Task<string> update()
        {
            using (var http = new HttpClient() { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = 100L << 20 })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"BrightnessControl-Updater/{CurrentVersion}");
                http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

                Release release;
                using (var response = await http.GetAsync(API_URL))
                {
                    if (response.StatusCode == HttpStatusCode.NotFound)
                        return "No release has been published yet.";

                    response.EnsureSuccessStatusCode();
                    release = new JavaScriptSerializer().Deserialize<Release>(await response.Content.ReadAsStringAsync());
                }

                if (!Version.TryParse(release.tag_name?.TrimStart('v', 'V'), out var latest))
                    throw new InvalidDataException($"unexpected version '{release.tag_name}'");

                if (normalize(latest) <= CurrentVersion)
                    return $"You have the latest version ({CurrentVersion}).";

                var asset = release.assets?.FirstOrDefault(a => a.name == ASSET_NAME)
                    ?? throw new InvalidDataException($"release {release.tag_name} has no {ASSET_NAME}");

                var checksum = await getChecksum(http, release, asset);
                var zip = await http.GetByteArrayAsync(verifyUrl(asset.browser_download_url));

                using (var sha = SHA256.Create())
                    if (!BitConverter.ToString(sha.ComputeHash(zip)).Replace("-", null).Equals(checksum, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("the checksum doesn't match, the update was discarded");

                install(zip);
                return null;
            }
        }


        /// <summary>
        /// Returns the SHA-256 provided by GitHub, or the one from the file published next to the asset
        /// </summary>
        private static async Task<string> getChecksum(HttpClient http, Release release, Asset asset)
        {
            const string prefix = "sha256:";
            if (asset.digest?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                return asset.digest.Substring(prefix.Length);

            var file = release.assets.FirstOrDefault(a => a.name == ASSET_NAME + ".sha256")
                ?? throw new InvalidDataException($"release {release.tag_name} has no checksum");

            return (await http.GetStringAsync(verifyUrl(file.browser_download_url))).Trim().Split(' ', '\t')[0];
        }


        /// <summary>
        /// Only the files released in the repository are accepted
        /// </summary>
        private static string verifyUrl(string url)
        {
            return url?.StartsWith(DOWNLOAD_URL, StringComparison.OrdinalIgnoreCase) == true
                ? url
                : throw new InvalidDataException("unexpected download address");
        }


        /// <summary>
        /// Replaces the files of the app. They belong together, so either all of them are replaced or none.
        /// </summary>
        private static void install(byte[] zip)
        {
            var files = getFiles();
            using (var archive = new ZipArchive(new MemoryStream(zip)))
                foreach (var file in files)
                {
                    var entry = archive.GetEntry(file.Key) ?? throw new InvalidDataException($"the update has no {file.Key}");
                    entry.ExtractToFile(file.Value + ".new", true);
                }

            var renamed = new Stack<string>();
            try
            {
                foreach (var path in files.Values)
                {
                    File.Delete(path + ".old");
                    File.Move(path, path + ".old");
                    renamed.Push(path);
                    File.Move(path + ".new", path);
                }
            }
            catch
            {
                // putting the running version back
                foreach (var path in renamed)
                {
                    File.Delete(path);
                    File.Move(path + ".old", path);
                }

                throw;
            }
        }


        /// <summary>
        /// Returns the paths of the app files by their names in the release (the user may have renamed the exe)
        /// </summary>
        private static Dictionary<string, string> getFiles()
        {
            return new Dictionary<string, string>()
            {
                { EXE_NAME, Application.ExecutablePath },
                { LIBRARY_NAME, Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), LIBRARY_NAME) },
            };
        }


        /// <summary>
        /// Starts the new version, which waits until this process ends
        /// </summary>
        public static void StartNewVersion()
        {
            using (var current = Process.GetCurrentProcess())
            using (Process.Start(new ProcessStartInfo(Application.ExecutablePath, $"{AFTER_UPDATE_ARG} {current.Id}") { UseShellExecute = false })) { }
        }


        /// <summary>
        /// Waits until the replaced version ends, so this one can become the single instance
        /// </summary>
        public static void WaitForPreviousVersion(string[] args)
        {
            if (args.Length < 2 || !int.TryParse(args[1], out var pid))
                return;

            try
            {
                using (var previous = Process.GetProcessById(pid))
                    previous.WaitForExit(15000);
            }
            catch { } // it has already ended
        }


        /// <summary>
        /// Deletes the files left behind by an update
        /// </summary>
        public static void CleanUp()
        {
            foreach (var path in getFiles().Values)
                foreach (var suffix in new[] { ".old", ".new" })
                    try { File.Delete(path + suffix); }
                    catch { } // still locked, the next start deletes it
        }


        /// <summary>
        /// Makes the versions comparable (the missing parts are -1 otherwise)
        /// </summary>
        private static Version normalize(Version version)
        {
            return new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
        }


        #region GitHub API

        private class Release
        {
            public string tag_name { get; set; }
            public List<Asset> assets { get; set; }
        }

        private class Asset
        {
            public string name { get; set; }
            public string digest { get; set; }
            public string browser_download_url { get; set; }
        }

        #endregion
    }
}
