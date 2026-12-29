using System.Threading;
using System.Windows;
using System.Windows.Controls;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.App.ViewModels;
using EarTrumpetNext.App.Views;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Models;
using EarTrumpetNext.Audio.Services;

namespace EarTrumpetNext.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\EarTrumpetNext_SingleInstance_Mutex";

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private IAudioEngine? _audioEngine;
    private SettingsService? _settingsService;
    private ThemeService? _themeService;
    private TrayIconService? _trayIconService;
    private AppIconCache? _iconCache;
    private FlyoutViewModel? _flyoutViewModel;
    private FlyoutWindow? _flyoutWindow;
    private SettingsWindow? _settingsWindow;
    private ContextMenu? _trayContextMenu;
    private bool _isShuttingDown;

    // R7 / F9: Coalesce tray updates via single in-flight UI dispatch reading latest engine state
    private int _trayUpdateScheduled;
    private int _trayForceRedrawPending;
    private long _lastTraySnapshotVersion = -1;
    private TrayVisualState? _lastTrayVisualState;
    private volatile bool _trayInitialized;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
            _ownsSingleInstanceMutex = createdNew;
            if (!createdNew)
            {
                Shutdown();
                return;
            }

            _settingsService = new SettingsService();
            _themeService = new ThemeService();
            _themeService.ApplyCurrentTheme();
            _iconCache = new AppIconCache();

            _audioEngine = new AudioEngine();
            _audioEngine.SetFlyoutVisible(false);
            await _audioEngine.StartAsync();

            if (_isShuttingDown || _audioEngine == null || _themeService == null || _settingsService == null || _iconCache == null)
            {
                return;
            }

            _flyoutViewModel = new FlyoutViewModel(_audioEngine, _settingsService, _iconCache);
            _flyoutViewModel.SettingsRequested += (_, _) => OpenSettingsWindow();

            _flyoutWindow = new FlyoutWindow(_flyoutViewModel, _themeService);
            _flyoutWindow.PreWarm();

            _trayIconService = new TrayIconService();
            _trayIconService.LeftClicked += (_, _) => Dispatcher.BeginInvoke(() => _flyoutWindow?.ToggleFlyout());
            _trayIconService.MiddleClicked += (_, _) => Dispatcher.BeginInvoke(ToggleDefaultDeviceMute);
            _trayIconService.RightClicked += (_, _) => Dispatcher.BeginInvoke(ShowTrayContextMenu);

            // F9: Subscribe before initial tray initialization so no state/theme change can slip through
            _audioEngine.StateChanged += OnAudioEngineStateChanged;
            _themeService.ThemeChanged += OnThemeServiceChanged;

            InitializeOrUpdateTrayFromLatest(forceRedraw: true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[EarTrumpetNext] OnStartup failed: {ex}");
            Shutdown(-1);
        }
    }

    private void OnAudioEngineStateChanged(object? sender, AudioStateSnapshot snapshot)
    {
        if (!ShouldScheduleTrayUpdate(
                snapshot,
                Volatile.Read(ref _lastTrayVisualState),
                _trayInitialized,
                forceRedraw: false))
        {
            return;
        }

        ScheduleTrayUpdate(forceRedraw: false);
    }

    private void OnThemeServiceChanged(object? sender, EventArgs e)
    {
        ScheduleTrayUpdate(forceRedraw: true);
    }

    private void ScheduleTrayUpdate(bool forceRedraw)
    {
        if (_isShuttingDown)
        {
            return;
        }

        if (forceRedraw)
        {
            Interlocked.Exchange(ref _trayForceRedrawPending, 1);
        }

        if (Interlocked.Exchange(ref _trayUpdateScheduled, 1) != 0)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _trayUpdateScheduled, 0);
            bool force = Interlocked.Exchange(ref _trayForceRedrawPending, 0) != 0;
            InitializeOrUpdateTrayFromLatest(force);
        });
    }

    private void InitializeOrUpdateTrayFromLatest(bool forceRedraw)
    {
        if (_isShuttingDown || _audioEngine == null || _trayIconService == null || _themeService == null)
        {
            return;
        }

        var snapshot = _audioEngine.CurrentState;
        if (!ShouldApplyTraySnapshot(snapshot.Version, _lastTraySnapshotVersion, forceRedraw))
        {
            return;
        }

        if (!ShouldScheduleTrayUpdate(
                snapshot,
                Volatile.Read(ref _lastTrayVisualState),
                _trayInitialized,
                forceRedraw))
        {
            if (snapshot.Version > _lastTraySnapshotVersion)
            {
                _lastTraySnapshotVersion = snapshot.Version;
            }
            return;
        }

        if (snapshot.Version > _lastTraySnapshotVersion)
        {
            _lastTraySnapshotVersion = snapshot.Version;
        }

        var trayState = TrayVisualState.FromSnapshot(snapshot);
        if (!_trayInitialized)
        {
            _trayIconService.Initialize(
                trayState.EffectiveVolume,
                trayState.EffectiveMuted,
                _themeService.IsTaskbarLightTheme,
                trayState.Tooltip);
            Volatile.Write(ref _lastTrayVisualState, trayState);
            _trayInitialized = true;
        }
        else
        {
            _trayIconService.UpdateState(
                trayState.EffectiveVolume,
                trayState.EffectiveMuted,
                _themeService.IsTaskbarLightTheme,
                trayState.Tooltip);
            Volatile.Write(ref _lastTrayVisualState, trayState);
        }
    }

    internal sealed record TrayVisualState(
        float EffectiveVolume,
        bool EffectiveMuted,
        bool IsVolumeAvailable,
        string Tooltip)
    {
        public static TrayVisualState FromSnapshot(AudioStateSnapshot snapshot)
        {
            var def = GetDefaultDevice(snapshot);
            bool isVolumeAvailable = def != null && def.IsVolumeAvailable;
            bool effectiveMuted = def == null || !def.IsVolumeAvailable || (def.IsMuteAvailable && def.IsMuted);
            float effectiveVol = isVolumeAvailable ? def!.Volume : 0f;
            string tooltip = FormatTrayTooltip(def);
            return new TrayVisualState(effectiveVol, effectiveMuted, isVolumeAvailable, tooltip);
        }

        public bool Matches(TrayVisualState other)
        {
            return IsVolumeAvailable == other.IsVolumeAvailable &&
                EffectiveMuted == other.EffectiveMuted &&
                Math.Abs(EffectiveVolume - other.EffectiveVolume) < 0.0001f &&
                string.Equals(Tooltip, other.Tooltip, StringComparison.Ordinal);
        }
    }

    internal static bool ShouldScheduleTrayUpdate(
        AudioStateSnapshot incomingSnapshot,
        TrayVisualState? lastAppliedState,
        bool trayInitialized,
        bool forceRedraw)
    {
        if (forceRedraw || !trayInitialized || lastAppliedState == null)
        {
            return true;
        }

        var incomingState = TrayVisualState.FromSnapshot(incomingSnapshot);
        return !incomingState.Matches(lastAppliedState);
    }

    internal static bool ShouldApplyTraySnapshot(long incomingVersion, long lastAppliedVersion, bool forceRedraw)
    {
        return forceRedraw || incomingVersion >= lastAppliedVersion;
    }

    private void ToggleDefaultDeviceMute()
    {
        if (_audioEngine == null)
        {
            return;
        }

        var def = GetDefaultDevice(_audioEngine.CurrentState);
        // R13 / F9: Do not blindly toggle mute when endpoint volume or mute state is unavailable
        if (def != null && def.IsVolumeAvailable && def.IsMuteAvailable)
        {
            ObserveTask(_audioEngine.SetDeviceMuteAsync(def.DeviceId, !def.IsMuted));
        }
    }

    private void ShowTrayContextMenu()
    {
        _flyoutWindow?.HideFlyout();

        if (_trayContextMenu != null)
        {
            _trayContextMenu.IsOpen = false;
            _trayContextMenu = null;
        }

        _trayIconService?.ActivateMessageWindow();

        _trayContextMenu = new ContextMenu();

        var openItem = new MenuItem { Header = "打开音量混音器" };
        openItem.Click += (_, _) => _flyoutWindow?.ShowFlyout();

        var refreshItem = new MenuItem { Header = "刷新音频设备" };
        refreshItem.Click += (_, _) => ObserveTask(_audioEngine?.RefreshAsync());

        var soundSettingsItem = new MenuItem { Header = "Windows 声音设置" };
        soundSettingsItem.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ms-settings:sound",
                    UseShellExecute = true
                });
            }
            catch
            {
                // Ignore
            }
        };

        var settingsItem = new MenuItem { Header = "EarTrumpetNext 设置..." };
        settingsItem.Click += (_, _) => OpenSettingsWindow();

        var exitItem = new MenuItem { Header = "退出 EarTrumpetNext" };
        exitItem.Click += (_, _) => ObserveTask(RequestShutdownAsync());

        _trayContextMenu.Items.Add(openItem);
        _trayContextMenu.Items.Add(refreshItem);
        _trayContextMenu.Items.Add(new Separator());
        _trayContextMenu.Items.Add(soundSettingsItem);
        _trayContextMenu.Items.Add(settingsItem);
        _trayContextMenu.Items.Add(new Separator());
        _trayContextMenu.Items.Add(exitItem);

        _trayContextMenu.IsOpen = true;
    }

    private void OpenSettingsWindow()
    {
        _flyoutWindow?.HideFlyout();

        if (_settingsWindow != null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.Activate();
            return;
        }

        if (_settingsService == null || _themeService == null)
        {
            return;
        }

        _settingsWindow = new SettingsWindow(_settingsService, _themeService);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private static AudioDeviceSnapshot? GetDefaultDevice(AudioStateSnapshot snapshot)
    {
        return snapshot.Devices.FirstOrDefault(d => d.IsDefaultMultimedia)
            ?? snapshot.Devices.FirstOrDefault();
    }

    internal static string FormatTrayTooltip(AudioDeviceSnapshot? device)
    {
        if (device == null)
        {
            return "EarTrumpetNext — 无可用音频设备";
        }

        if (!device.IsVolumeAvailable)
        {
            return $"{device.FriendlyName}: 音量不可用";
        }

        int pct = (int)Math.Round(device.Volume * 100f);
        string state = (device.IsMuteAvailable && device.IsMuted) ? "已静音" : $"{pct}%";
        return $"{device.FriendlyName}: {state}";
    }

    private async Task RequestShutdownAsync()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;

        if (_audioEngine != null)
        {
            _audioEngine.StateChanged -= OnAudioEngineStateChanged;
        }
        if (_themeService != null)
        {
            _themeService.ThemeChanged -= OnThemeServiceChanged;
        }

        _trayIconService?.Dispose();
        _trayIconService = null;

        _flyoutWindow?.AllowCloseForShutdown();
        _flyoutWindow?.Close();
        _flyoutWindow = null;

        _settingsWindow?.Close();
        _settingsWindow = null;

        _flyoutViewModel?.Dispose();
        _flyoutViewModel = null;

        _themeService?.Dispose();
        _themeService = null;

        if (_audioEngine != null)
        {
            var engine = _audioEngine;
            _audioEngine = null;
            try
            {
                await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2.5));
            }
            catch
            {
                // Ignore shutdown timeout
            }
        }

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isShuttingDown = true;
        if (_audioEngine != null)
        {
            _audioEngine.StateChanged -= OnAudioEngineStateChanged;
        }
        if (_themeService != null)
        {
            _themeService.ThemeChanged -= OnThemeServiceChanged;
        }

        _trayIconService?.Dispose();
        _flyoutWindow?.AllowCloseForShutdown();
        _flyoutViewModel?.Dispose();
        _themeService?.Dispose();

        if (_audioEngine != null)
        {
            var engine = _audioEngine;
            _audioEngine = null;
            try
            {
                // Fallback if OS / SessionEnding triggered Exit directly without RequestShutdownAsync.
                // AudioEngine.DisposeAsync uses ConfigureAwait(false), so Task.Run avoids UI context deadlock.
                Task.Run(() => engine.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore shutdown timeout
            }
        }

        if (_singleInstanceMutex != null)
        {
            if (_ownsSingleInstanceMutex)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch
                {
                    // Ignore
                }
                _ownsSingleInstanceMutex = false;
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        base.OnExit(e);
    }

    private static void ObserveTask(Task? task)
    {
        if (task == null)
        {
            return;
        }

        _ = task.ContinueWith(
            static t =>
            {
                if (t.Exception != null)
                {
                    System.Diagnostics.Debug.WriteLine($"[EarTrumpetNext] Background task failed: {t.Exception}");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
