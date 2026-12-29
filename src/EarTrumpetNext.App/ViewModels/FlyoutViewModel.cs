using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.App.ViewModels;

public sealed class FlyoutViewModel : ObservableObject, IDisposable
{
    private readonly IAudioEngine _engine;
    private readonly SettingsService _settings;
    private readonly AppIconCache _iconCache;
    private readonly DispatcherTimer _transientErrorTimer;

    private bool _isConnected = true;
    private string? _engineErrorMessage;
    private string? _transientErrorMessage;
    private bool _showHiddenDevices;
    private int _hiddenDeviceCount;
    private volatile bool _isFlyoutOpen;
    private volatile bool _disposed;
    private bool _reconcilingSnapshot;

    // M01: Coalesce latest snapshot & peak frame on UI thread so stale frames never pile up
    private AudioStateSnapshot? _pendingSnapshot;
    private int _snapshotDispatchScheduled;
    private AudioPeakSnapshot? _pendingPeaks;
    private int _peaksDispatchScheduled;

    public ObservableCollection<AudioDeviceViewModel> VisibleDevices { get; } = new();
    public ObservableCollection<AudioDeviceViewModel> AllDevices { get; } = new();

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(IsStatusError));
                OnPropertyChanged(nameof(EmptyStateTitle));
                OnPropertyChanged(nameof(EmptyStateDescription));
            }
        }
    }

    public string? StatusMessage => !string.IsNullOrWhiteSpace(_engineErrorMessage)
        ? _engineErrorMessage
        : _transientErrorMessage;

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool IsStatusError => HasStatusMessage &&
        (!IsConnected ||
         !string.IsNullOrWhiteSpace(_transientErrorMessage) ||
         (!string.IsNullOrWhiteSpace(_engineErrorMessage) &&
          !_engineErrorMessage.Contains("正在初始化", StringComparison.Ordinal)));

    public bool ShowHiddenDevices
    {
        get => _showHiddenDevices;
        set
        {
            if (SetProperty(ref _showHiddenDevices, value))
            {
                OnPropertyChanged(nameof(ShowHiddenToolTip));
                OnPropertyChanged(nameof(ShowHiddenAutomationName));
                OnPropertyChanged(nameof(IsEmptyDueToHiddenDevices));
                OnPropertyChanged(nameof(EmptyStateTitle));
                OnPropertyChanged(nameof(EmptyStateDescription));
                ApplySnapshot(_engine.CurrentState);
            }
        }
    }

    public int HiddenDeviceCount
    {
        get => _hiddenDeviceCount;
        private set
        {
            if (SetProperty(ref _hiddenDeviceCount, value))
            {
                OnPropertyChanged(nameof(HasHiddenDevices));
                OnPropertyChanged(nameof(ShowHiddenToolTip));
                OnPropertyChanged(nameof(ShowHiddenAutomationName));
                OnPropertyChanged(nameof(IsEmptyDueToHiddenDevices));
                OnPropertyChanged(nameof(EmptyStateTitle));
                OnPropertyChanged(nameof(EmptyStateDescription));
            }
        }
    }

    public bool HasHiddenDevices => HiddenDeviceCount > 0;
    public bool HasVisibleDevices => VisibleDevices.Count > 0;
    public bool IsEmptyStateVisible => VisibleDevices.Count == 0;
    public bool IsEmptyDueToHiddenDevices => VisibleDevices.Count == 0 && HasHiddenDevices && !ShowHiddenDevices;

    public string EmptyStateTitle => IsEmptyDueToHiddenDevices
        ? "所有音频设备均已隐藏"
        : (!IsConnected ? "音频服务暂不可用" : "未检测到可用播放设备");

    public string EmptyStateDescription => IsEmptyDueToHiddenDevices
        ? "你可以立即恢复显示已隐藏的设备，或在设置中管理隐藏列表。"
        : "请检查扬声器或耳机连接状态，然后点击下方刷新重试。";

    public string ShowHiddenToolTip => ShowHiddenDevices
        ? "隐藏已折叠的设备"
        : $"显示已隐藏的设备（{HiddenDeviceCount}）";

    public string ShowHiddenAutomationName => ShowHiddenDevices
        ? "隐藏已折叠的设备"
        : $"显示已隐藏的设备，共 {HiddenDeviceCount} 个";

    public bool ShowPeakMeters => _settings.Current.ShowPeakMeters;

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ToggleShowHiddenCommand { get; }
    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenSoundSettingsCommand { get; }

    public event EventHandler? SettingsRequested;

    public FlyoutViewModel(IAudioEngine engine, SettingsService settings, AppIconCache iconCache)
    {
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;

        _transientErrorTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3.5)
        };
        _transientErrorTimer.Tick += OnTransientErrorTimerTick;

        RefreshCommand = new RelayCommand(() => _ = _engine.RefreshAsync());
        ToggleShowHiddenCommand = new RelayCommand(() => ShowHiddenDevices = !ShowHiddenDevices);
        OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke(this, EventArgs.Empty));
        OpenSoundSettingsCommand = new RelayCommand(OpenWindowsSoundSettings);

        _engine.StateChanged += OnEngineStateChanged;
        _engine.PeaksUpdated += OnEnginePeaksUpdated;
        _settings.SettingsChanged += OnSettingsChanged;

        ApplySnapshot(_engine.CurrentState);
    }

    public void OnFlyoutOpened()
    {
        _isFlyoutOpen = true;
        UpdatePeakMeterTargets();
        _engine.SetPeakMeteringEnabled(_settings.Current.ShowPeakMeters);
    }

    public void OnFlyoutClosed()
    {
        _isFlyoutOpen = false;
        Interlocked.Exchange(ref _pendingPeaks, null);
        _engine.SetPeakMeteringEnabled(false);
        _engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
        foreach (var dev in AllDevices)
        {
            dev.ClearPeaks();
        }
    }

    public IReadOnlyList<RouteTargetItem> BuildRouteTargets(AudioSessionViewModel session)
    {
        // H04: Only check "跟随系统默认" when RouteState is confirmed SystemDefault (never when Unknown/Mixed)
        bool isSystemDefault = session.RouteState == PersistedRouteState.SystemDefault;
        var list = new List<RouteTargetItem>
        {
            new(null, "跟随系统默认", isSystemDefault)
        };

        foreach (var dev in AllDevices)
        {
            bool isCurrent = session.RouteState == PersistedRouteState.CustomDevice &&
                string.Equals(session.PersistedDeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase);
            list.Add(new RouteTargetItem(dev.DeviceId, dev.FriendlyName, isCurrent));
        }

        return list;
    }

    internal void ReportTransientError(string? message)
    {
        if (_disposed)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                {
                    return;
                }
                ReportTransientError(message);
            });
            return;
        }

        _transientErrorMessage = message;
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(IsStatusError));

        _transientErrorTimer.Stop();
        if (!string.IsNullOrWhiteSpace(message))
        {
            _transientErrorTimer.Start();
        }
    }

    private void OnTransientErrorTimerTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _transientErrorTimer.Stop();
        _transientErrorMessage = null;
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(IsStatusError));
    }

    private void OnEngineStateChanged(object? sender, AudioStateSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingSnapshot, snapshot);
        if (Interlocked.Exchange(ref _snapshotDispatchScheduled, 1) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Interlocked.Exchange(ref _snapshotDispatchScheduled, 0);
            return;
        }

        _ = dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _snapshotDispatchScheduled, 0);
            if (_disposed)
            {
                return;
            }

            var latest = Interlocked.Exchange(ref _pendingSnapshot, null);
            if (latest != null)
            {
                ApplySnapshot(latest);
            }
        });
    }

    private void OnEnginePeaksUpdated(object? sender, AudioPeakSnapshot peaks)
    {
        if (_disposed || !_isFlyoutOpen || !_settings.Current.ShowPeakMeters)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingPeaks, peaks);
        if (Interlocked.Exchange(ref _peaksDispatchScheduled, 1) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Interlocked.Exchange(ref _peaksDispatchScheduled, 0);
            return;
        }

        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref _peaksDispatchScheduled, 0);
            if (_disposed)
            {
                return;
            }

            var latest = Interlocked.Exchange(ref _pendingPeaks, null);
            if (!_isFlyoutOpen || latest == null)
            {
                return;
            }

            foreach (var device in VisibleDevices)
            {
                device.ApplyPeaks(latest);
            }
        });
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed)
            {
                return;
            }

            OnPropertyChanged(nameof(ShowPeakMeters));
            ApplySnapshot(_engine.CurrentState);
            if (_isFlyoutOpen)
            {
                bool showPeaks = _settings.Current.ShowPeakMeters;
                _engine.SetPeakMeteringEnabled(showPeaks);
                if (!showPeaks)
                {
                    foreach (var dev in AllDevices)
                    {
                        dev.ClearPeaks();
                    }
                }
            }
        });
    }

    internal void ApplySnapshot(AudioStateSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        _reconcilingSnapshot = true;
        try
        {
            ApplySnapshotCore(snapshot);
        }
        finally
        {
            _reconcilingSnapshot = false;
        }

        UpdatePeakMeterTargets();
    }

    private void ApplySnapshotCore(AudioStateSnapshot snapshot)
    {
        IsConnected = snapshot.IsConnected;
        if (!string.Equals(_engineErrorMessage, snapshot.ErrorMessage, StringComparison.Ordinal))
        {
            _engineErrorMessage = snapshot.ErrorMessage;
            OnPropertyChanged(nameof(StatusMessage));
            OnPropertyChanged(nameof(HasStatusMessage));
            OnPropertyChanged(nameof(IsStatusError));
        }

        bool isRoutingSupported = snapshot.IsPerAppRoutingSupported;
        var existingById = new Dictionary<string, AudioDeviceViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var dev in AllDevices)
        {
            existingById.TryAdd(dev.DeviceId, dev);
        }
        var incomingIds = new HashSet<string>(snapshot.Devices.Select(d => d.DeviceId), StringComparer.OrdinalIgnoreCase);

        for (int i = AllDevices.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(AllDevices[i].DeviceId))
            {
                AllDevices.RemoveAt(i);
            }
        }

        int targetIndex = 0;
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < snapshot.Devices.Count; i++)
        {
            var snap = snapshot.Devices[i];
            if (!seenIds.Add(snap.DeviceId))
            {
                if (existingById.TryGetValue(snap.DeviceId, out var dupExisting))
                {
                    dupExisting.UpdateFrom(snap, isRoutingSupported);
                }
                continue;
            }

            if (existingById.TryGetValue(snap.DeviceId, out var existing))
            {
                existing.UpdateFrom(snap, isRoutingSupported);
                int currentIdx = AllDevices.IndexOf(existing);
                if (currentIdx >= 0 && currentIdx != targetIndex && targetIndex < AllDevices.Count)
                {
                    AllDevices.Move(currentIdx, targetIndex);
                }
            }
            else
            {
                var created = new AudioDeviceViewModel(
                    snap,
                    isRoutingSupported,
                    _engine,
                    _settings,
                    _iconCache,
                    ReportTransientError,
                    OnMeteringStateChanged);

                existingById[snap.DeviceId] = created;
                if (targetIndex <= AllDevices.Count)
                {
                    AllDevices.Insert(targetIndex, created);
                }
                else
                {
                    AllDevices.Add(created);
                }
            }

            targetIndex++;
        }

        int hiddenCount = 0;
        var desiredVisible = new List<AudioDeviceViewModel>();
        foreach (var dev in AllDevices)
        {
            bool isHidden = _settings.IsDeviceHidden(dev.DeviceId) && !dev.IsDefaultMultimedia;
            if (isHidden)
            {
                hiddenCount++;
            }

            if (!isHidden || ShowHiddenDevices)
            {
                desiredVisible.Add(dev);
            }
        }

        HiddenDeviceCount = hiddenCount;

        // Reconcile VisibleDevices in-place
        for (int i = VisibleDevices.Count - 1; i >= 0; i--)
        {
            if (!desiredVisible.Contains(VisibleDevices[i]))
            {
                VisibleDevices[i].ClearPeaks();
                VisibleDevices.RemoveAt(i);
            }
        }

        for (int i = 0; i < desiredVisible.Count; i++)
        {
            var item = desiredVisible[i];
            int idx = VisibleDevices.IndexOf(item);
            if (idx < 0)
            {
                VisibleDevices.Insert(i, item);
            }
            else if (idx != i)
            {
                VisibleDevices.Move(idx, i);
            }
        }

        OnPropertyChanged(nameof(HasVisibleDevices));
        OnPropertyChanged(nameof(IsEmptyStateVisible));
        OnPropertyChanged(nameof(IsEmptyDueToHiddenDevices));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateDescription));
    }

    private void OnMeteringStateChanged()
    {
        if (_disposed || _reconcilingSnapshot)
        {
            return;
        }

        UpdatePeakMeterTargets();
    }

    private void UpdatePeakMeterTargets()
    {
        if (_disposed)
        {
            return;
        }

        if (!_isFlyoutOpen || !_settings.Current.ShowPeakMeters)
        {
            _engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
            return;
        }

        var deviceIds = new List<string>(VisibleDevices.Count);
        var sessionInstanceIds = new List<string>();

        foreach (var device in VisibleDevices)
        {
            if (device.IsEffectivelyMuted)
            {
                continue;
            }

            deviceIds.Add(device.DeviceId);

            if (!device.IsExpanded)
            {
                continue;
            }

            foreach (var session in device.Sessions)
            {
                if (!session.IsActive || session.ShowMutedIndicator)
                {
                    continue;
                }

                if (session.GroupedInstanceIds.Count > 0)
                {
                    foreach (var instId in session.GroupedInstanceIds)
                    {
                        sessionInstanceIds.Add(instId);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(session.InstanceId))
                {
                    sessionInstanceIds.Add(session.InstanceId);
                }
            }
        }

        _engine.SetPeakMeterTargets(
            deviceIds.Count == 0 && sessionInstanceIds.Count == 0
                ? AudioPeakMeterTargets.Empty
                : new AudioPeakMeterTargets(deviceIds, sessionInstanceIds));
    }

    private static void OpenWindowsSoundSettings()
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
    }

    public void Dispose()
    {
        _disposed = true;
        _transientErrorTimer.Stop();
        _transientErrorTimer.Tick -= OnTransientErrorTimerTick;
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.PeaksUpdated -= OnEnginePeaksUpdated;
        _settings.SettingsChanged -= OnSettingsChanged;
    }
}
