using System;
using System.Collections.Generic;
using System.Deployment.Application;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using BrightnessControl.Display;
using BrightnessControl.Themes;
using TrayToolkit.Helpers;
using TrayToolkit.OS.Display;
using TrayToolkit.OS.Input;
using TrayToolkit.UI;

namespace BrightnessControl.UI
{
    class TrayIcon : TrayIconBase
    {
        private const int ICON_BOUNDS_TTL = 1000;
        private const int HOVER_REFRESH_INTERVAL = 3000;
        private const string PREVIOUS_THEME_KEY = "PreviousTheme";
        private const string LAST_THEME_KEY = "LastTheme";
        private const string LID_OPEN_KEY = "PcScreenOnlyOnLidOpen";
        private const string AUTO_UPDATE_KEY = "AutoUpdate";

        private int brightnessValue;
        private InputListener input = new InputListener();
        private DisplayController brightness;
        private readonly Dictionary<int, MenuItem> levelButtons = new Dictionary<int, MenuItem>();

        // the brightness is written by a single worker which always takes the latest requested level
        private readonly object applySync = new object();
        private int? pendingLevel;
        private int? writingLevel;
        private bool isApplying;

        // restoring the brightness the monitor forgets when it wakes up
        private const int RESTORE_ATTEMPTS = 10;
        private const int RESTORE_DELAY = 1000;
        private const int FAST_RESTORE_DELAY = 100;
        private const int FAST_RESTORE_PERIOD = 5000;
        private int levelBeforeSleep = -1;
        private int wakeCounter;
        private int userChanges;
        private int isSleeping;
        private int restoresRunning;
        private IntPtr powerNotification;

        // switching to "PC screen only" when the lid opens
        private const int PROJECTION_ATTEMPTS = 6;
        private const int PROJECTION_DELAY = 1000;
        private volatile bool isLidClosed;
        private int lidCounter;
        private IntPtr lidNotification;

        private int lastRefreshTick;
        private int iconBoundsTick;
        private bool iconBoundsKnown;
        private Rectangle iconBoundsCache;

        private MenuItem themesButton;
        private MenuItem hdrButton;
        private int isSwitchingHdr;
        private int isApplyingTheme;

        // the portable build only
        private Updater updater;
        private readonly bool isAfterUpdate;


        public TrayIcon(bool isAfterUpdate = false) : base("Brightness Control", "https://github.com/poulicek/BrightnessControl")
        {
            this.isAfterUpdate = isAfterUpdate;
        }

        #region UI

        protected override void OnLoad(EventArgs e)
        {
            this.brightness = new DisplayController();
            this.brightness.BrightnessChanged += this.onBrightnessChanged;

            // reading the display takes ~100 ms, so the icon appears first and gets its level when it is known
            ThreadingHelper.DoAsync(() =>
            {
                this.brightness.Initialize();
                this.updateLook();
            });

            this.input.MouseWheel += this.onMouseWheel;

            this.bindKeyboardShortcuts();

            base.OnLoad(e);

            // the value is cached, so it gets refreshed when the user shows interest in it
            this.trayIcon.MouseMove += this.onTrayIconHover;
            this.trayIcon.ContextMenu.Popup += this.onContextMenuPopup;

            this.listenToPowerChanges();
            this.startUpdater();

            // The following code doesn't work realiably. After publishing to store, the app shows the tooltip with every launch.
            //
            //            var displayToolTip = ApplicationDeployment.IsNetworkDeployed && ApplicationDeployment.CurrentDeployment.IsFirstRun;
            //#if DEBUG
            //            displayToolTip = true;
            //#endif
            //
            //            if (displayToolTip)
            //            {
            //                BalloonTooltip.Show("Brightness Control",
            //                    ResourceHelper.GetResourceImage("Resources.Icon.png"),
            //                    $"Use mouse wheel over the app icon to adjust screen brightness.{Environment.NewLine}" +
            //                    $"(Make sure your monitor has DDC/CI enabled.)");
            //            }
        }

        protected override void Dispose(bool isDisposing)
        {
            if (isDisposing)
            {
                SystemEvents.PowerModeChanged -= this.onPowerModeChanged;
                if (this.powerNotification != IntPtr.Zero)
                    UnregisterPowerSettingNotification(this.powerNotification);
                if (this.lidNotification != IntPtr.Zero)
                    UnregisterPowerSettingNotification(this.lidNotification);

                this.updater?.Dispose();
                this.brightness?.Dispose();
                this.input.Dispose();
            }

            base.Dispose(isDisposing);
        }


        /// <summary>
        /// Binds the keyboard keys contorlling the brightness
        /// </summary>
        private void bindKeyboardShortcuts()
        {
            if (!AppConfigHelper.Exists())
            {
                AppConfigHelper.Set("BrightnessUpKey", Keys.Control | Keys.Add);
                AppConfigHelper.Set("BrightnessDownKey", Keys.Control | Keys.Subtract);
            }

            var keyBrightnessUp = new ActionKey(AppConfigHelper.Get<Keys>("BrightnessUpKey"));
            var keyBrightnessDown = new ActionKey(AppConfigHelper.Get<Keys>("BrightnessDownKey"));

            keyBrightnessUp.Pressed += this.onKeyBrightnessUpPressed;
            keyBrightnessDown.Pressed += this.onKeyBrightnessDownPressed;

            this.input.Listen(true, true, keyBrightnessUp, keyBrightnessDown);
        }

        protected override string getIconName(bool lightMode)
        {
            return lightMode
                ? "Resources.IconLight.png"
                : "Resources.IconDark.png";
        }


        protected override Icon getIconFromBitmap(Bitmap bmp)
        {
            return base.getIconFromBitmap(this.adjustIconLook(bmp, this.brightnessValue / 100f));
        }


        /// <summary>
        /// Makes the bitmap partly transparent by given percantage
        /// </summary>
        private Bitmap adjustIconLook(Bitmap src, float percentage = 1)
        {
            if (percentage > 1)
                percentage = 1;

            var shapeSize = 57;
            var shapeRect = new Rectangle((src.Width - shapeSize) / 2, (src.Height - shapeSize) / 2, shapeSize, shapeSize);

            using (var g = Graphics.FromImage(src))
            using (var b = new SolidBrush(src.GetPixel(src.Width / 2, 2)))
            using (var p = new Pen(b.Color, 5))
            {
                g.SetHighQuality();
                g.DrawEllipse(p, shapeRect);
                shapeRect.Inflate(-10, -10);
                g.SetClip(new Rectangle(shapeRect.Left, 0, (int)(percentage * shapeRect.Width), src.Height));
                g.FillEllipse(b, shapeRect);
            }

            return src;
        }


        /// <summary>
        /// Sets the tooltip
        /// </summary>
        protected override void updateLook()
        {
            // the brightness gets applied (and changed from the outside) on other threads
            if (this.InvokeRequired)
            {
                try { this.BeginInvoke((Action)this.updateLook); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                return;
            }

            this.brightnessValue = this.brightness?.CurrentValue ?? 0;

            foreach (var btn in this.levelButtons)
                btn.Value.Checked = btn.Key == this.brightnessValue;

            if (this.brightness?.IsValueKnown == true)
                this.setTitle($"Brightness Control - {brightnessValue}%");

            base.updateLook();
        }


        /// <summary>
        /// Creates the context menu
        /// </summary>
        protected override List<MenuItem> getContextMenuItems()
        {
            this.loadBrightnessLevels();

            var items = new List<MenuItem>(this.levelButtons.Values);

            // the themes are filled in when the menu opens
            this.themesButton = new MenuItem("Themes");
            items.Add(new MenuItem("-"));

            // the Store package starts with Windows by its manifest, so the option is offered only to the portable build
            items.AddRange(base.getContextMenuItems());

            // only laptops have a lid to open
            if (ProjectionController.HasLid())
            {
                var lidButton = new MenuItem("Switch to laptop screen when lid opens", this.onLidOptionClick) { Checked = AppConfigHelper.Get(LID_OPEN_KEY, false) };
                items.Insert(Math.Max(0, items.FindIndex(i => i.Text.StartsWith("About"))), lidButton);
            }

            // the themes share the section with About
            var about = items.FindIndex(i => i.Text.StartsWith("About"));
            var index = about < 0 ? items.Count : about;
            this.hdrButton = new MenuItem("HDR", this.onHdrClick) { Visible = false };
            items.Insert(index, this.hdrButton);
            items.Insert(index + 1, this.themesButton);

            if (Updater.IsSupported)
            {
                items.Insert(index + 2, new MenuItem("Install updates automatically", this.onAutoUpdateClick) { Checked = AppConfigHelper.Get(AUTO_UPDATE_KEY, true) });
                items.Insert(index + 3, new MenuItem($"Check for updates (version {Updater.CurrentVersion})", this.onCheckUpdatesClick));
            }

            return items;
        }


        /// <summary>
        /// Loads the brightness levels according to the capabilities
        /// </summary>
        private void loadBrightnessLevels()
        {
            this.levelButtons.Clear();

            var value = this.brightness.CurrentValue;
            var levels = this.brightness.GetBrightnessLevels();
            for (int i = levels.Length - 1; i >= 0; i--)
            {
                var level = levels[i];
                var btn = new MenuItem(levels[i] + "%", onBrightnessLevel);
                btn.Checked = level == value;

                this.levelButtons[level] = btn;
            }
        }

        #endregion

        #region Power

        private const int WM_POWERBROADCAST = 0x218;
        private const int PBT_POWERSETTINGCHANGE = 0x8013;
        private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
        private static readonly Guid GUID_LIDSWITCH_STATE_CHANGE = new Guid("ba3e0f4d-b817-4094-a2d1-d56379e6a0f3");

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PowerBroadcastSetting
        {
            public Guid PowerSetting;
            public uint DataLength;
            public int Data;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

        [DllImport("user32.dll")]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);


        /// <summary>
        /// Starts listening to the display being switched off/on, to the lid and to the system sleeping/resuming
        /// </summary>
        private void listenToPowerChanges()
        {
            SystemEvents.PowerModeChanged += this.onPowerModeChanged;

            var guid = GUID_CONSOLE_DISPLAY_STATE;
            this.powerNotification = RegisterPowerSettingNotification(this.Handle, ref guid, 0);

            guid = GUID_LIDSWITCH_STATE_CHANGE;
            this.lidNotification = RegisterPowerSettingNotification(this.Handle, ref guid, 0);
        }


        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_POWERBROADCAST && m.WParam.ToInt32() == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero)
            {
                var setting = (PowerBroadcastSetting)Marshal.PtrToStructure(m.LParam, typeof(PowerBroadcastSetting));
                if (setting.PowerSetting == GUID_CONSOLE_DISPLAY_STATE)
                {
                    // 0 = off, 1 = on, 2 = dimmed
                    if (setting.Data == 0)
                        this.rememberBrightness();
                    else if (setting.Data == 1)
                        this.restoreBrightnessAfterWake();
                }
                else if (setting.PowerSetting == GUID_LIDSWITCH_STATE_CHANGE)
                    this.onLidChanged(setting.Data == 0);
            }

            base.WndProc(ref m);
        }


        private void onPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
                this.rememberBrightness();
            else if (e.Mode == PowerModes.Resume)
                this.restoreBrightnessAfterWake();
        }


        /// <summary>
        /// Remembers the brightness the user had before the display went off
        /// </summary>
        private void rememberBrightness()
        {
            // the display and the system go to sleep one after another, and the first one counts
            if (Interlocked.CompareExchange(ref this.isSleeping, 1, 0) != 0)
                return;

            this.levelBeforeSleep = this.brightness != null && this.brightness.IsValueKnown ? this.getTargetBrightness() : -1;
        }


        /// <summary>
        /// Monitors tend to reset their brightness when they wake up (not even telling anybody),
        /// so the level the user had is set again once they respond
        /// </summary>
        private void restoreBrightnessAfterWake()
        {
            if (Interlocked.CompareExchange(ref this.isSleeping, 0, 1) != 1)
                return;

            var level = this.levelBeforeSleep;
            var wake = Interlocked.Increment(ref this.wakeCounter);
            this.startRestoring(wake, level);
        }


        private void startRestoring(int wake, int level)
        {
            Interlocked.Increment(ref this.restoresRunning);
            ThreadingHelper.DoAsync(() =>
            {
                try { this.restoreBrightness(wake, level); }
                finally { Interlocked.Decrement(ref this.restoresRunning); }
            });
        }


        private void restoreBrightness(int wake, int level)
        {
            int userChangesAtStart;
            lock (this.applySync)
                userChangesAtStart = this.userChanges;

            // The monitor may need a few seconds to answer, and it may reset the level again after it did.
            // With the lid closed all the attempts are used: until the monitor takes over, the level still comes from the laptop screen.
            var matches = 0;
            var attempt = 0;
            var startTick = Environment.TickCount;
            while (attempt < RESTORE_ATTEMPTS && level >= 0)
            {
                // the monitor is watched closely at first, so its own brightness is seen as briefly as possible
                if (Environment.TickCount - startTick < FAST_RESTORE_PERIOD)
                    Thread.Sleep(FAST_RESTORE_DELAY);
                else if (matches < 2 || this.isLidClosed)
                {
                    Thread.Sleep(RESTORE_DELAY);
                    attempt++;
                }
                else
                    break;

                lock (this.applySync)
                {
                    if (wake != this.wakeCounter || this.userChanges != userChangesAtStart)
                        return;

                    // reading would collide with the level being written
                    if (this.isApplying)
                        continue;
                }

                if (!this.brightness.Refresh())
                    continue;

                if (this.brightness.CurrentValue == level)
                {
                    matches++;
                    continue;
                }

                matches = 0;
                this.setBrightness(level, false);
            }

            Thread.Sleep(RESTORE_DELAY);
            if (wake == this.wakeCounter)
                this.refreshFromDisplay();
            this.updateLook();
        }


        /// <summary>
        /// Called when the lid closes or opens, and once with the current state when the listening starts
        /// </summary>
        private void onLidChanged(bool isClosed)
        {
            var hasOpened = this.isLidClosed && !isClosed;
            var hasClosed = !this.isLidClosed && isClosed;
            this.isLidClosed = isClosed;

            // stops the switching which may still be running
            var change = Interlocked.Increment(ref this.lidCounter);

            // the first call only reports the state the app started in
            if (hasClosed && change > 1)
                this.keepBrightnessAfterLidClose();

            if (hasOpened && AppConfigHelper.Get(LID_OPEN_KEY, false))
                ThreadingHelper.DoAsync(() => this.switchToPcScreen(change));
        }


        /// <summary>
        /// The monitor taking over from the laptop screen wakes up with its own brightness, so the level the user had is set again
        /// </summary>
        private void keepBrightnessAfterLidClose()
        {
            // the level is restored when the display wakes up
            if (this.isSleeping != 0 || this.brightness == null || !this.brightness.IsValueKnown)
                return;

            var level = this.getTargetBrightness();
            var wake = Interlocked.Increment(ref this.wakeCounter);
            this.startRestoring(wake, level);
        }


        /// <summary>
        /// Windows brings back its own projection mode after the lid opens and the laptop screen may not be ready yet,
        /// so the mode is checked until it stays
        /// </summary>
        private void switchToPcScreen(int change)
        {
            var matches = 0;
            for (int attempt = 0; attempt < PROJECTION_ATTEMPTS && matches < 2; attempt++)
            {
                Thread.Sleep(PROJECTION_DELAY);

                if (change != this.lidCounter)
                    return;

                if (ProjectionController.IsPcScreenOnly())
                {
                    matches++;
                    continue;
                }

                matches = 0;
                ProjectionController.SetPcScreenOnly();
            }
        }

        #endregion

        #region Updates

        /// <summary>
        /// Starts looking for new versions
        /// </summary>
        private void startUpdater()
        {
            if (!Updater.IsSupported)
                return;

            // a restart would forget the brightness which is to be restored when the display wakes up
            this.updater = new Updater(AppConfigHelper.Get(AUTO_UPDATE_KEY, true), () => this.isSleeping == 0 && this.restoresRunning == 0);
            this.updater.Notified += message => BalloonTooltip.Show("Brightness Control", null, message, 5000);
            this.updater.RestartRequested += () => this.BeginInvoke((Action)this.restartAfterUpdate);

            if (this.isAfterUpdate)
                this.BeginInvoke((Action)(() => BalloonTooltip.Show("Brightness Control", null, $"Updated to version {Updater.CurrentVersion}.", 5000)));
        }


        /// <summary>
        /// Lets the new version take over
        /// </summary>
        private void restartAfterUpdate()
        {
            try { Updater.StartNewVersion(); }
            catch { return; } // the new version starts next time

            Application.Exit();
        }

        #endregion

        #region Actions

        /// <summary>
        /// Returns the level the brightness is heading to (including the changes not yet written to the display)
        /// </summary>
        private int getTargetBrightness()
        {
            lock (this.applySync)
                return this.pendingLevel ?? this.writingLevel ?? this.brightness.CurrentValue;
        }


        /// <summary>
        /// Requests the brightness level. The display is updated asynchronously.
        /// </summary>
        private void setBrightness(int level, bool isUserChange = true)
        {
            this.requestBrightness(basis => level, isUserChange);
        }


        /// <summary>
        /// Requests the brightness change relative to the level it is heading to
        /// </summary>
        private void changeBrightness(int delta)
        {
            // stepping from an unknown value would mean stepping from a made-up 0
            if (!this.brightness.IsValueKnown && !this.brightness.Refresh())
                return;

            this.requestBrightness(basis => basis + delta);
        }


        /// <summary>
        /// Stores the requested level and makes sure a worker is applying it
        /// </summary>
        private void requestBrightness(Func<int, int> calculateLevel, bool isUserChange = true)
        {
            lock (this.applySync)
            {
                if (isUserChange)
                    this.userChanges++;

                var basis = this.pendingLevel ?? this.writingLevel ?? this.brightness.CurrentValue;
                this.pendingLevel = Math.Max(0, Math.Min(100, calculateLevel(basis)));

                if (this.isApplying)
                    return;

                this.isApplying = true;
            }

            ThreadingHelper.DoAsync(this.applyBrightness);
        }


        /// <summary>
        /// Writes the requested levels to the display until there is nothing left to write
        /// </summary>
        private void applyBrightness()
        {
            try
            {
                while (true)
                {
                    int level;
                    lock (this.applySync)
                    {
                        // leaving under the same lock that requests use to decide whether a worker is needed
                        if (this.pendingLevel == null)
                        {
                            this.writingLevel = null;
                            this.isApplying = false;
                            return;
                        }

                        level = this.pendingLevel.Value;
                        this.writingLevel = level;
                        this.pendingLevel = null;
                    }

                    this.brightness.SetBrightness(level);
                    this.updateLook();
                }
            }
            catch
            {
                lock (this.applySync)
                {
                    this.writingLevel = null;
                    this.isApplying = false;
                }

                throw;
            }
        }


        /// <summary>
        /// Reads the brightness from the display and updates the look if it differs
        /// </summary>
        private void refreshFromDisplay()
        {
            lock (this.applySync)
                if (this.isApplying)
                    return;

            if (this.brightness.Refresh() && this.brightness.CurrentValue != this.brightnessValue)
                this.updateLook();
        }


        /// <summary>
        /// Switches the brightness
        /// </summary>
        private void switchBrightness(bool forward, bool cycle = false)
        {
            var value = this.getTargetBrightness();
            var levels = this.brightness.GetBrightnessLevels();


            if (forward)
            {
                // looking for the next level
                for (int i = 0; i < levels.Length; i++)
                {
                    if (levels[i] > value)
                    {
                        this.setBrightness(levels[i]);
                        return;
                    }
                }

                // setting the minimum value
                if (cycle && levels.Length > 0)
                    this.setBrightness(levels[0]);
                else
                    this.setBrightness(value);

            }
            else
            {
                // looking for the previous level
                for (int i = levels.Length - 1; i >= 0; i--)
                {
                    if (levels[i] < value)
                    {
                        this.setBrightness(levels[i]);
                        return;
                    }
                }

                // setting the maximum value
                if (cycle && levels.Length > 0)
                    this.setBrightness(levels[levels.Length - 1]);
                else
                    this.setBrightness(value);
            }
        }


        /// <summary>
        /// Fills the themes submenu (called when the menu opens): the theme the user came from is the first item,
        /// so it takes a single click to switch between two themes. The other themes follow in one list.
        /// </summary>
        private void refreshThemeButtons()
        {
            try
            {
                var current = ThemeManager.GetCurrentThemePath();
                var themes = ThemeManager.GetUserThemes().Concat(ThemeManager.GetWindowsThemes()).ToList();

                this.themesButton.MenuItems.Clear();

                // the theme the user came from goes last (nearest to the mouse when the menu opens from the bottom)
                var previousPath = AppConfigHelper.Get(PREVIOUS_THEME_KEY);
                var previous = themes.FirstOrDefault(t => ThemeManager.IsSame(t.Path, previousPath) && !ThemeManager.IsSame(t.Path, current));
                if (previous != null)
                    themes.Remove(previous);

                // the theme with unsaved changes is not a file the user could come back to
                if (!string.IsNullOrEmpty(current) && !themes.Any(t => ThemeManager.IsSame(t.Path, current)))
                    this.themesButton.MenuItems.Add(new MenuItem(ThemeManager.GetName(current).Replace("&", "&&")) { Checked = true, Enabled = false });

                foreach (var theme in themes)
                    this.themesButton.MenuItems.Add(new ThemeMenuItem(theme, this.onThemeClick) { Checked = ThemeManager.IsSame(theme.Path, current) });

                if (previous != null)
                {
                    this.themesButton.MenuItems.Add(new MenuItem("-"));
                    this.themesButton.MenuItems.Add(new ThemeMenuItem(previous, this.onThemeClick));
                }
            }
            catch { }
        }


        /// <summary>
        /// Applies the theme and remembers the one it replaces
        /// </summary>
        private void applyTheme(string path)
        {
            // applying takes seconds, only one at a time
            if (Interlocked.CompareExchange(ref this.isApplyingTheme, 1, 0) != 0)
                return;

            // The app remembers its own choices instead of asking Windows what the current theme is: Windows reports
            // the unsaved theme (or another file) as soon as anything is tweaked. Only the first switch has to ask.
            var lastTheme = AppConfigHelper.Get(LAST_THEME_KEY);
            var replacedTheme = File.Exists(lastTheme ?? string.Empty) ? lastTheme : ThemeManager.GetCurrentThemePath();

            if (!string.IsNullOrEmpty(replacedTheme) && !ThemeManager.IsUnsaved(replacedTheme) && !ThemeManager.IsSame(replacedTheme, path))
                AppConfigHelper.Set(PREVIOUS_THEME_KEY, replacedTheme);

            AppConfigHelper.Set(LAST_THEME_KEY, path);

            ThreadingHelper.DoAsync(() =>
            {
                try
                {
                    if (!ThemeManager.Apply(path))
                        BalloonTooltip.Show("Brightness Control", null, "The theme could not be applied.", 4000);
                }
                finally { Interlocked.Exchange(ref this.isApplyingTheme, 0); }
            });
        }


        /// <summary>
        /// Menu item holding the path of a theme
        /// </summary>
        private class ThemeMenuItem : MenuItem
        {
            public string ThemePath { get; }

            public ThemeMenuItem(ThemeInfo theme, EventHandler onClick) : base(theme.Name.Replace("&", "&&"), onClick)
            {
                this.ThemePath = theme.Path;
            }
        }


        /// <summary>
        /// Returns the tray icon bounds. The shell is asked at most once per interval as the call is expensive.
        /// </summary>
        private Rectangle getIconBounds()
        {
            if (!this.hasFreshIconBounds())
            {
                this.iconBoundsCache = this.IconBounds;
                this.iconBoundsTick = Environment.TickCount;
                this.iconBoundsKnown = true;
            }

            return this.iconBoundsCache;
        }


        private bool hasFreshIconBounds()
        {
            return this.iconBoundsKnown && Environment.TickCount - this.iconBoundsTick <= ICON_BOUNDS_TTL;
        }


        #endregion

        #region Event Handlers

        protected override void onTrayIconClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
                this.switchBrightness((Control.ModifierKeys & Keys.Shift) != Keys.Shift);
            else if (e.Button == MouseButtons.Middle)
                this.switchBrightness(false);
        }

        private void onBrightnessChanged(int brightness)
        {
            this.updateLook();
        }

        private void onBrightnessLevel(object sender, EventArgs e)
        {
            var btn = (sender as MenuItem);
            short level;

            if (short.TryParse(btn.Text.TrimEnd('%'), out level))
                this.setBrightness(level);
        }

        private void onContextMenuPopup(object sender, EventArgs e)
        {
            this.refreshThemeButtons();
            this.refreshHdrButton();
            this.refreshFromDisplay();
        }

        /// <summary>
        /// Shows the HDR item only if a display supports it
        /// </summary>
        private void refreshHdrButton()
        {
            try
            {
                this.hdrButton.Visible = HdrController.IsSupported();
                this.hdrButton.Checked = this.hdrButton.Visible && HdrController.IsEnabled();
            }
            catch { this.hdrButton.Visible = false; }
        }

        private void onHdrClick(object sender, EventArgs e)
        {
            // switching takes a moment (the displays blink), only one at a time
            if (Interlocked.CompareExchange(ref this.isSwitchingHdr, 1, 0) != 0)
                return;

            var enable = !this.hdrButton.Checked;
            ThreadingHelper.DoAsync(() =>
            {
                try
                {
                    if (!HdrController.SetEnabled(enable))
                        BalloonTooltip.Show("Brightness Control", null, "HDR could not be switched.", 4000);
                }
                finally { Interlocked.Exchange(ref this.isSwitchingHdr, 0); }
            });
        }

        private void onLidOptionClick(object sender, EventArgs e)
        {
            var btn = (MenuItem)sender;
            btn.Checked = !btn.Checked;
            AppConfigHelper.Set(LID_OPEN_KEY, btn.Checked);
        }

        private void onAutoUpdateClick(object sender, EventArgs e)
        {
            var btn = (MenuItem)sender;
            btn.Checked = !btn.Checked;
            this.updater.Enabled = btn.Checked;
            AppConfigHelper.Set(AUTO_UPDATE_KEY, btn.Checked);
        }

        private void onCheckUpdatesClick(object sender, EventArgs e)
        {
            this.updater.Check(true);
        }

        private void onThemeClick(object sender, EventArgs e)
        {
            this.applyTheme(((ThemeMenuItem)sender).ThemePath);
        }

        private void onTrayIconHover(object sender, MouseEventArgs e)
        {
            if (Environment.TickCount - this.lastRefreshTick < HOVER_REFRESH_INTERVAL)
                return;

            this.lastRefreshTick = Environment.TickCount;
            ThreadingHelper.DoAsync(this.refreshFromDisplay);
        }

        /// <summary>
        /// Called by the mouse hook for every wheel event in the system, so it must return fast.
        /// </summary>
        private void onMouseWheel(Point mousePosition, int val)
        {
            // the wheel is clearly elsewhere
            if (this.hasFreshIconBounds() && !this.iconBoundsCache.Contains(mousePosition))
                return;

            // asking the shell for the icon bounds outside of the hook
            this.BeginInvoke((Action)(() =>
            {
                if (this.getIconBounds().Contains(mousePosition))
                    ThreadingHelper.DoAsync(() => this.changeBrightness(Math.Sign(val) * 10));
            }));
        }

        private bool onKeyBrightnessUpPressed()
        {
            ThreadingHelper.DoAsync(() => this.changeBrightness(10));

            return false;
        }

        private bool onKeyBrightnessDownPressed()
        {
            ThreadingHelper.DoAsync(() => this.changeBrightness(-10));

            return false;
        }

        #endregion
    }
}
