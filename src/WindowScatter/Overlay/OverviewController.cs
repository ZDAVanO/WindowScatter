using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using static WindowScatter.Win32Interop;

namespace WindowScatter
{
    internal enum OverlayState { Hidden, Opening, Open, Closing }

    /// <summary>One input owner and animation timeline for all monitors in an overview.</summary>
    internal sealed class OverviewController : DispatcherObject
    {
        private readonly List<MainWindow> overlays = new();
        private readonly WindowAnimationManager animation;
        private int generation;
        private double refreshPeriodMs;
        public OverlayState State { get; private set; }
        public AppSettings Settings { get; private set; }
        public WindowThumb? Selected { get; private set; }
        public IntPtr StartedFrom { get; private set; }
        public IntPtr PreviousForeground { get; set; }
        public bool HasKeyboardHook => keyboardHook.IsInstalled;
        public bool IncludeMinimized { get; private set; }
        public bool SeparateRow { get; private set; }
        public bool HasWindows => overlays.Any(o => o.Thumbnails.Thumbs.Count > 0);
        public readonly WallpaperKeeper WallpaperKeeper = new();

        private bool scatterStarted;
        private bool pendingDismiss;
        private bool shuttingDown;

        private readonly KeyboardHook keyboardHook;
        private readonly HotCornerManager hotCorners;
        private readonly TrayIcon tray;
        private readonly WindowEnumerator enumerator = new WindowEnumerator();
        private readonly PerformanceBoost boost = new PerformanceBoost();
        private readonly WindowWatcher watcher;
        private readonly UpdateChecker updates;
        private string? appFilter; // current-app mode: only this process's windows

        private FileSystemWatcher? settingsWatcher;
        private DispatcherTimer? settingsReloadTimer;

        public OverviewController()
        {
            Settings = AppSettings.Load(writeBack: true);
            Settings.ApplyRunOnStartup();

            animation = new WindowAnimationManager(Dispatcher);
            watcher = new WindowWatcher(Dispatcher);
            watcher.Changed += SyncWindows;
            watcher.ForegroundChanged += OnForegroundChanged;

            keyboardHook = new KeyboardHook(HotkeyParser.Parse(Settings.Hotkey));
            keyboardHook.HotkeyPressed += app => Dispatcher.BeginInvoke(new Action(() => Toggle(app)));
            keyboardHook.OverlayKey += (vk, shift) => Dispatcher.BeginInvoke(new Action(() => HandleOverlayKey(vk, shift)));
            if (!keyboardHook.IsInstalled)
                Log.Info("Keyboard hook unavailable; hotkey disabled, overlay keys handled by WPF");

            // The hot corner toggles: hitting it again while the overview is up goes
            // back to the window you started from.
            hotCorners = new HotCornerManager(() => Settings, () =>
            {
                if (State == OverlayState.Hidden)
                {
                    Open();
                }
                else if (State == OverlayState.Open || State == OverlayState.Opening)
                {
                    if (StartedFrom != IntPtr.Zero && IsWindow(StartedFrom))
                        PreviousForeground = StartedFrom;
                    Dismiss(null);
                }
            });

            tray = new TrayIcon(
                onScatter: () => Dispatcher.BeginInvoke(new Action(() => Toggle())),
                onSettings: () => Dispatcher.BeginInvoke(new Action(ShowSettings)),
                updateSettings: UpdateSettings,
                onExit: () => Application.Current.Shutdown());

            updates = new UpdateChecker(() => Settings.CheckForUpdates, (version, url) => tray.ShowUpdate(version, url));
            updates.Start();

            SystemEvents.DisplaySettingsChanged += OnDisplayOrSessionChanged;
            SystemEvents.SessionSwitch += OnDisplayOrSessionChanged;
            SystemEvents.PowerModeChanged += OnDisplayOrSessionChanged;

            ApplySettings();
            WatchSettingsFile();
        }

        public void Initialize()
        {
            AddOverlay();
            WallpaperKeeper.RecoverFromPreviousRun();

            Log.Info($"Started. Hotkey {keyboardHook.Hotkey}, settings at {AppSettings.SettingsPath}");
        }

        #region Settings

        private void ApplySettings()
        {
            keyboardHook.Hotkey = HotkeyParser.Parse(Settings.Hotkey);
            keyboardHook.AppHotkey = HotkeyParser.TryParse(Settings.AppWindowsHotkey, out var appKey) ? appKey : null;
            hotCorners.Refresh();
            if (State != OverlayState.Hidden)
                foreach (var overlay in overlays)
                    overlay.Thumbnails.SetHighlightColor(Settings.ResolveHighlightColor(), Settings.HighlightGlow);
            tray.Update(Settings, keyboardHook.Hotkey.ToString());
        }

        private void UpdateSettings(Action<AppSettings> change)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                bool wasStartup = Settings.RunOnStartup;
                change(Settings);
                Settings.Normalize();
                Settings.Save();
                if (Settings.RunOnStartup != wasStartup)
                    Settings.ApplyRunOnStartup();
                ApplySettings();
            }));
        }

        private SettingsWindow? settingsWindow;

        public void ShowSettings()
        {
            if (settingsWindow == null)
            {
                settingsWindow = new SettingsWindow(Settings, UpdateSettings);
                settingsWindow.Closed += (_, _) =>
                {
                    settingsWindow = null;
                    WindowEnumerator.ShownOwnWindow = IntPtr.Zero;
                };
                settingsWindow.Show();
                WindowEnumerator.ShownOwnWindow = new WindowInteropHelper(settingsWindow).Handle;
            }
            if (settingsWindow.WindowState == WindowState.Minimized) settingsWindow.WindowState = WindowState.Normal;
            settingsWindow.Activate();
            // From the tray or --settings the app isn't in front, so a plain Activate is refused.
            ForceForegroundWindow(new WindowInteropHelper(settingsWindow).Handle);
        }

        /// <summary>Edits to settings.json take effect immediately, no restart needed.</summary>
        private void WatchSettingsFile()
        {
            try
            {
                settingsReloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                settingsReloadTimer.Tick += (_, _) =>
                {
                    settingsReloadTimer.Stop();
                    var loaded = AppSettings.TryLoadExisting(out string? error);
                    if (loaded == null)
                    {
                        if (error != null)
                            tray.ShowBalloon("settings.json has an error", $"Keeping the previous settings ({error}).");
                        return;
                    }
                    bool startupChanged = loaded.RunOnStartup != Settings.RunOnStartup;
                    Settings = loaded;
                    if (startupChanged) Settings.ApplyRunOnStartup();
                    ApplySettings();
                };

                settingsWatcher = new FileSystemWatcher(Path.GetDirectoryName(AppSettings.SettingsPath)!, Path.GetFileName(AppSettings.SettingsPath))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                };
                FileSystemEventHandler onChange = (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    settingsReloadTimer.Stop();
                    settingsReloadTimer.Start();
                }));
                settingsWatcher.Changed += onChange;
                settingsWatcher.Created += onChange;
                settingsWatcher.Renamed += (s, e) => onChange(s, e);
                settingsWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                Log.Error("Watching settings file", ex);
            }
        }

        #endregion

        #region Open / close

        public bool IsPrimaryOverlay(MainWindow overlay) => overlay == overlays[0];

        private void AddOverlay()
        {
            var overlay = new MainWindow(this);
            overlays.Add(overlay);
            overlay.Initialize();
        }

        /// <summary>Hotkey, tray click and --toggle: open when hidden, otherwise dismiss.</summary>
        public void Toggle(bool currentAppOnly = false)
        {
            if (State == OverlayState.Hidden) Open(currentAppOnly);
            else Dismiss(null);
        }

        /// <summary>
        /// The process whose windows the current-app mode shows: the active window's.
        /// Null (show everything) when the desktop or a window we don't list is active.
        /// </summary>
        internal static string? ActiveAppProcess(IEnumerable<WindowInfo> windows, IntPtr foreground)
        {
            var active = windows.FirstOrDefault(w => w.Handle == foreground);
            return active?.ProcessName is { Length: > 0 } name ? name : null;
        }

        private async void Open(bool currentAppOnly = false)
        {
            if (State != OverlayState.Hidden || shuttingDown) return;
            State = OverlayState.Opening;
            scatterStarted = false;
            pendingDismiss = false;

            try
            {
                GetCursorPos(out POINT cursor);
                IncludeMinimized = Settings.IncludeMinimizedWindows;
                SeparateRow = Settings.UseMinimizedRow;
                var monitors = MonitorHelper.GetOverviewMonitors(cursor, Settings.ShowOnAllMonitors);
                var groups = enumerator.EnumerateVisibleWindows(monitors, IncludeMinimized);
                if (groups.Values.All(group => group.Count == 0))
                {
                    State = OverlayState.Hidden;
                    ShowToast("No windows to show");
                    return;
                }

                PreviousForeground = StartedFrom = GetForegroundWindow();
                appFilter = currentAppOnly ? ActiveAppProcess(groups.Values.SelectMany(g => g), StartedFrom) : null;
                watcher.Start();
                boost.Enter();
                while (overlays.Count < monitors.Count) AddOverlay();
                for (int i = 0; i < monitors.Count; i++)
                    overlays[i].Prepare(monitors[i], groups[monitors[i]], appFilter);
                if (!HasWindows)
                {
                    HideOverlay();
                    ShowToast("No windows to show");
                    return;
                }

                if (overlays.Any(o => !o.HasDesktop))
                {
                    // Let WPF render fallback wallpapers off-screen.
                    int opening = generation;
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                    if (generation != opening) return;
                }

                DwmFlush();
                foreach (var overlay in overlays) overlay.Reveal(cursor);
                overlays[0].TakeFocus();
                keyboardHook.CaptureOverlayKeys = true;

                var visible = overlays.SelectMany(o => o.Thumbnails.Thumbs).ToArray();
                if (Settings.KeepWallpaperAnimating)
                    WallpaperKeeper.Release(visible.Where(t => !t.Window.IsMinimized).Select(t => t.WindowHandle));

                // Submit all displays together at the fastest refresh period. DWM
                // presents each display at its own cadence.
                refreshPeriodMs = overlays.Min(o => o.RefreshPeriodMs);
                var backstage = overlays.SelectMany(o => o.Thumbnails.Backstage).ToHashSet();
                var surfaces = overlays.ToArray();
                var pulseTarget = visible.LastOrDefault(t => !t.Window.IsMinimized);
                scatterStarted = true;
                animation.Animate(visible.Concat(backstage).ToArray(), t => t.Slot, Settings.AnimationSpeed, refreshPeriodMs,
                    e => { foreach (var surface in surfaces) surface.ScatterFrame(e); },
                    OnScatterComplete, "scatter",
                    warmUp: toggle => surfaces[0].Pulse(toggle, pulseTarget),
                    pop: t => t.Window.IsMinimized,
                    fade: t => backstage.Contains(t) ? ThumbFade.Out : ThumbFade.None);

                if (pendingDismiss)
                    Dismiss(null);
            }
            catch (Exception ex)
            {
                Log.Error("Opening overlay", ex);
                HideOverlay();
            }
        }

        private void OnScatterComplete()
        {
            if (State != OverlayState.Opening) return;
            State = OverlayState.Open;
            foreach (var overlay in overlays) overlay.OnScatterComplete();
            SyncWindows();
        }

        internal void SyncWindows()
        {
            if (State != OverlayState.Open || shuttingDown) return;
            var previous = Selected;
            var monitors = overlays.Select(o => o.MonitorBounds).ToList();
            var groups = enumerator.EnumerateVisibleWindows(monitors, IncludeMinimized);
            foreach (var overlay in overlays)
                overlay.SyncWindows(groups[overlay.MonitorBounds], appFilter, overlays.Count > 1);
            if (!HasWindows) Dismiss(null);
            else if (IncludeMinimized && previous != null && previous != Selected)
            {
                var candidates = overlays.SelectMany(o => o.Thumbnails.Thumbs).Where(t => t.MatchesFilter);
                Select(candidates.FirstOrDefault(t => t.WindowHandle == previous.WindowHandle)
                    ?? Selected ?? candidates.FirstOrDefault());
            }
        }

        private MainWindow CursorOverlay()
        {
            if (overlays.Count == 1 || !GetCursorPos(out POINT cursor)) return overlays[0];
            var handle = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
            return overlays.FirstOrDefault(o => o.MonitorBounds.Handle == handle) ?? overlays[0];
        }

        public void HandleOverlayKey(int vk, bool shift)
        {
            // Navigation follows the pointer. Enter and Delete act on the visible selection.
            var owner = (vk is VK_RETURN or VK_DELETE) && Selected is { } target
                ? overlays.FirstOrDefault(o => o.Thumbnails.Thumbs.Contains(target))
                : null;
            (owner ?? CursorOverlay()).HandleOverlayKey(vk, shift);
        }

        public void Select(WindowThumb? thumb)
        {
            Selected = thumb;
            // Only the overlay containing this thumbnail can show its ring and close button.
            foreach (var overlay in overlays) overlay.Thumbnails.SetSelected(thumb);
        }

        public void SetFilter(string text)
        {
            foreach (var overlay in overlays) overlay.SetFilter(text);
            var preferred = CursorOverlay();
            Select(FilterSelection(Selected, preferred.Thumbnails.Thumbs,
                overlays.Where(o => o != preferred).SelectMany(o => o.Thumbnails.Thumbs)));
        }

        internal static WindowThumb? FilterSelection(WindowThumb? current, IEnumerable<WindowThumb> preferred,
            IEnumerable<WindowThumb> others)
        {
            if (current?.MatchesFilter == true) return current;
            static WindowThumb? FirstMatch(IEnumerable<WindowThumb> group) =>
                group.Where(t => t.MatchesFilter).OrderBy(t => t.Slot.Y).ThenBy(t => t.Slot.X).FirstOrDefault();

            return FirstMatch(preferred) ?? FirstMatch(others);
        }

        /// <summary>
        /// The user switched to a window some other way while the overview is up (a
        /// taskbar button, Alt+Tab): go there, as if its thumbnail had been clicked,
        /// instead of leaving it hidden behind the overlay. Newly opened windows are
        /// handled by <see cref="SyncWindows"/>; the Start menu, taskbar and other shell
        /// surfaces are ignored.
        /// </summary>
        private void OnForegroundChanged(IntPtr h)
        {
            if (State != OverlayState.Open || overlays.Any(o => o.Handle == h) || watcher.WasJustShown(h)) return;
            if (watcher.WindowJustMinimized)
            {
                // Windows handed the focus on after a window minimized itself; the
                // user didn't pick this window, so keep the overview (and the keys).
                overlays[0].TakeFocus();
                return;
            }

            var thumb = overlays.SelectMany(o => o.Thumbnails.Thumbs).FirstOrDefault(t => t.WindowHandle == h);
            if (thumb != null)
            {
                Dismiss(thumb);
            }
            else if (WindowEnumerator.IsSwitchable(h))
            {
                PreviousForeground = h;
                Dismiss(null);
            }
        }

        /// <summary>
        /// Animates everything back to the real windows (from wherever the
        /// thumbnails currently are, so it can interrupt the opening animation),
        /// then activates <paramref name="target"/> or the previously active window.
        /// </summary>
        public void Dismiss(WindowThumb? target, bool userSelected = false)
        {
            if (State == OverlayState.Hidden || State == OverlayState.Closing) return;
            if (State == OverlayState.Opening && !scatterStarted)
            {
                pendingDismiss = true;
                return;
            }

            State = OverlayState.Closing;
            animation.Stop();
            foreach (var overlay in overlays) overlay.PrepareReturn(target);
            var returning = overlays.SelectMany(o => o.Thumbnails.Backstage).ToHashSet();
            var all = overlays.SelectMany(o => o.Thumbnails.Thumbs).Concat(returning).ToArray();
            var surfaces = overlays.ToArray();
            animation.Animate(all, t => t.Window.IsMinimized ? t.Current.Scaled(0.85) : t.Original, Settings.ReturnDuration, refreshPeriodMs,
                e => { foreach (var surface in surfaces) surface.ReturnFrame(e); },
                () => FinishDismiss(target, userSelected), "return",
                fade: t => t.Window.IsMinimized ? ThumbFade.Out : returning.Contains(t) ? ThumbFade.In : ThumbFade.None);
        }

        private void FinishDismiss(WindowThumb? target, bool userSelected)
        {
            try
            {
                if (target != null && IsWindow(target.WindowHandle))
                {
                    bool minimized = IsIconic(target.WindowHandle);
                    if (!minimized || !IncludeMinimized || userSelected)
                    {
                        if (minimized) ShowWindow(target.WindowHandle, SW_RESTORE);
                        ForceForegroundWindow(target.WindowHandle);
                    }
                }
                else if (PreviousForeground != IntPtr.Zero && IsWindow(PreviousForeground) && (!IncludeMinimized || !IsIconic(PreviousForeground)))
                {
                    ForceForegroundWindow(PreviousForeground);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Activating window", ex);
            }
            HideOverlay();
        }

        /// <summary>Hides immediately and releases every resource held while open.</summary>
        private void HideOverlay()
        {
            keyboardHook.CaptureOverlayKeys = false;
            watcher.Stop();
            animation.Stop();

            generation++;
            Selected = null;
            foreach (var overlay in overlays) overlay.HideOverlay();
            // Only the cursor overlay stays resident between sessions.
            while (overlays.Count > 1)
            {
                overlays[^1].CloseOverlay();
                overlays.RemoveAt(overlays.Count - 1);
            }
            WallpaperKeeper.Restore();
            PreviousForeground = StartedFrom = IntPtr.Zero;
            appFilter = null;
            boost.Exit();
            State = OverlayState.Hidden;
        }

        private void OnDisplayOrSessionChanged(object? sender, EventArgs e)
        {
            // Monitor layout/DPI changed, session locked or system suspending:
            // the overlay's geometry is stale, so just get out of the way.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (State != OverlayState.Hidden) HideOverlay();
            }));
        }

        /// <summary>Called by the App on exit.</summary>
        public void Shutdown()
        {
            if (shuttingDown) return;
            shuttingDown = true;

            SystemEvents.DisplaySettingsChanged -= OnDisplayOrSessionChanged;
            SystemEvents.SessionSwitch -= OnDisplayOrSessionChanged;
            SystemEvents.PowerModeChanged -= OnDisplayOrSessionChanged;

            if (State != OverlayState.Hidden) HideOverlay();
            WallpaperKeeper.Restore();
            WallpaperKeeper.Flush(1500);
            settingsWatcher?.Dispose();
            hotCorners.Stop();
            updates.Stop();
            keyboardHook.Dispose();
            tray.Dispose();
            boost.Exit();
            settingsWindow?.Close();
            overlays[0].CloseOverlay();
        }

        #endregion

        private void ShowToast(string message)
        {
            try
            {
                var m = MonitorHelper.GetMonitorFromCursor();
                double scale = MonitorHelper.GetDpiScaleForMonitor(m);
                const double w = 280, h = 64;

                var toast = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    Topmost = true,
                    ShowActivated = false,
                    AllowsTransparency = true,
                    Opacity = 0,
                    Background = Brushes.Transparent,
                    Width = w,
                    Height = h,
                    Left = (m.Left + m.Width / 2.0) / scale - w / 2,
                    Top = (m.Top + m.Height / 2.0) / scale - h / 2,
                    Content = new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(230, 30, 30, 30)),
                        CornerRadius = new CornerRadius(10),
                        Child = new TextBlock
                        {
                            Text = message,
                            Foreground = Brushes.White,
                            FontSize = 14,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                };
                toast.Show();
                toast.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                });

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    var fadeOut = new DoubleAnimation(0, TimeSpan.FromMilliseconds(280))
                    {
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
                    };
                    fadeOut.Completed += (_, _) => toast.Close();
                    toast.BeginAnimation(UIElement.OpacityProperty, fadeOut);
                };
                timer.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Toast", ex);
            }
        }
    }
}
