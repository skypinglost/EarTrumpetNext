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

    // R7: Coalesce tray state updates so burst snapshots never flood the Dispatcher
    private AudioStateSnapshot? _pendingTraySnapshot;
    private int _trayUpdateScheduled;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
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
        await _audioEngine.StartAsync();

        _flyoutViewModel = new FlyoutViewModel(_audioEngine, _settingsService, _iconCache);
        _flyoutViewModel.SettingsRequested += (_, _) => OpenSettingsWindow();

        _flyoutWindow = new FlyoutWindow(_flyoutViewModel, _themeService);
        _flyoutWindow.PreWarm();

        _trayIconService = new TrayIconService();
        _trayIconService.LeftClicked += (_, _) => Dispatcher.BeginInvoke(() => _flyoutWindow?.ToggleFlyout());
        _trayIconService.MiddleClicked += (_, _) => ToggleDefaultDeviceMute();
        _trayIconService.RightClicked += (_, _) => Dispatcher.BeginInvoke(ShowTrayContextMenu);

        var initialDefault = GetDefaultDevice(_audioEngine.CurrentState);
        _trayIconService.Initialize(
            initialDefault?.Volume ?? 0f,
            initialDefault?.IsMuted ?? true,
            _themeService.IsTaskbarLightTheme,
            FormatTrayTooltip(initialDefault));

        _audioEngine.StateChanged += (_, snapshot) => ScheduleTrayUpdate(snapshot);
        _themeService.ThemeChanged += (_, _) =>
        {
            if (_audioEngine != null)
            {
                ScheduleTrayUpdate(_audioEngine.CurrentState);
            }
        };
    }

    private void ScheduleTrayUpdate(AudioStateSnapshot snapshot)
    {
        Interlocked.Exchange(ref _pendingTraySnapshot, snapshot);
        if (Interlocked.Exchange(ref _trayUpdateScheduled, 1) != 0)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _trayUpdateScheduled, 0);
            var latest = Interlocked.Exchange(ref _pendingTraySnapshot, null);
            if (latest != null)
            {
                UpdateTrayFromState(latest);
            }
        });
    }

    private void UpdateTrayFromState(AudioStateSnapshot snapshot)
    {
        if (_trayIconService == null || _themeService == null)
        {
            return;
        }

        var def = GetDefaultDevice(snapshot);
        bool effectiveMuted = def == null || !def.IsVolumeAvailable || def.IsMuted;
        float effectiveVol = (def != null && def.IsVolumeAvailable) ? def.Volume : 0f;
        _trayIconService.UpdateState(
            effectiveVol,
            effectiveMuted,
            _themeService.IsTaskbarLightTheme,
            FormatTrayTooltip(def));
    }

    private void ToggleDefaultDeviceMute()
    {
        if (_audioEngine == null)
        {
            return;
        }

        var def = GetDefaultDevice(_audioEngine.CurrentState);
        // R13: Do not blindly toggle mute when endpoint volume state is unavailable
        if (def != null && def.IsVolumeAvailable)
        {
            _ = _audioEngine.SetDeviceMuteAsync(def.DeviceId, !def.IsMuted);
        }
    }

    private void ShowTrayContextMenu()
    {
        _flyoutWindow?.HideFlyout();

        _trayContextMenu = new ContextMenu();

        var openItem = new MenuItem { Header = "打开音量混音器" };
        openItem.Click += (_, _) => _flyoutWindow?.ShowFlyout();

        var refreshItem = new MenuItem { Header = "刷新音频引擎" };
        refreshItem.Click += (_, _) => _ = _audioEngine?.RefreshAsync();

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
        exitItem.Click += (_, _) => _ = RequestShutdownAsync();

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
        string state = device.IsMuted ? "已静音" : $"{pct}%";
        return $"{device.FriendlyName}: {state}";
    }

    private async Task RequestShutdownAsync()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;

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
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
                // Ignore
            }
            _singleInstanceMutex.Dispose();
        }

        base.OnExit(e);
    }
}
