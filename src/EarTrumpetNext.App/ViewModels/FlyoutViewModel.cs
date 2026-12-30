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

    // M01: Coalesce latest snapshot & peak frame on UI thread so stale frames never pile up
    private AudioStateSnapshot? _pendingSnapshot;
    private int _pendingSettingsRefresh;
    private int _snapshotDispatchScheduled;
    private AudioPeakSnapshot? _pendingPeaks;
    private AudioPeakSnapshot? _lastPeaks;
    private readonly Action _applyPendingPeaksAction;
    private int _peaksDispatchScheduled;
    private AudioPeakMeterTargets? _lastPublishedPeakTargets;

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
        _applyPendingPeaksAction = ApplyPendingPeaks;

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
        _engine.SetFlyoutVisible(true);
        ApplyPendingChanges(opening: true);
    }

    public void OnFlyoutClosed()
    {
        _isFlyoutOpen = false;
        _lastPeaks = null;
        _lastPublishedPeakTargets = null;
        Interlocked.Exchange(ref _pendingPeaks, null);
        _engine.SetPeakMeteringEnabled(false);
        _engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
        _engine.SetFlyoutVisible(false);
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
        SchedulePendingChanges();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        Interlocked.Exchange(ref _pendingSettingsRefresh, 1);
        SchedulePendingChanges();
    }

    private void SchedulePendingChanges()
    {
        if (!_isFlyoutOpen || Interlocked.Exchange(ref _snapshotDispatchScheduled, 1) != 0)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null)
        {
            Interlocked.Exchange(ref _snapshotDispatchScheduled, 0);
            ApplyPendingChanges(opening: false);
            return;
        }

        _ = dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _snapshotDispatchScheduled, 0);
            if (!_disposed && _isFlyoutOpen)
            {
                ApplyPendingChanges(opening: false);
            }
        });
    }

    private void ApplyPendingChanges(bool opening)
    {
        if (opening)
        {
            Interlocked.Exchange(ref _snapshotDispatchScheduled, 0);
        }

        bool settingsChanged = Interlocked.Exchange(ref _pendingSettingsRefresh, 0) != 0;
        var snapshot = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (settingsChanged)
        {
            OnPropertyChanged(nameof(ShowPeakMeters));
        }
        if (opening || snapshot != null || settingsChanged)
        {
            ApplySnapshot(snapshot ?? _engine.CurrentState);
        }
        if (opening || settingsChanged)
        {
            _engine.SetPeakMeteringEnabled(_settings.Current.ShowPeakMeters);
        }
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

        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, _applyPendingPeaksAction);
    }

    private void ApplyPendingPeaks()
    {
        Interlocked.Exchange(ref _peaksDispatchScheduled, 0);
        var latest = Interlocked.Exchange(ref _pendingPeaks, null);
        if (_disposed || !_isFlyoutOpen || !ShowPeakMeters || latest == null)
        {
            return;
        }

        _lastPeaks = latest;
        for (int i = 0; i < VisibleDevices.Count; i++)
        {
            VisibleDevices[i].ApplyPeaks(latest);
        }
    }

    private void UpdatePeakMeterTargets()
    {
        if (_disposed || !_isFlyoutOpen)
        {
            return;
        }
        if (!ShowPeakMeters)
        {
            _lastPeaks = null;
            Interlocked.Exchange(ref _pendingPeaks, null);
            if (_lastPublishedPeakTargets == null || !_lastPublishedPeakTargets.IsEmpty)
            {
                _engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
                _lastPublishedPeakTargets = AudioPeakMeterTargets.Empty;
            }
            foreach (var device in VisibleDevices)
            {
                device.ClearPeaks();
            }
            return;
        }

        var deviceIds = new List<string>();
        var sessions = new List<(string DeviceId, string InstanceId)>();
        for (int i = 0; i < VisibleDevices.Count; i++)
        {
            var device = VisibleDevices[i];
            if (!device.CanSampleDevicePeak)
            {
                device.ClearPeaks();
                continue;
            }
            // A constant raw frame won't be published again after a volume or visibility change.
            if (_lastPeaks != null)
            {
                device.ApplyPeaks(_lastPeaks);
            }
            deviceIds.Add(device.DeviceId);
            if (!device.IsExpanded)
            {
                device.ClearSessionPeaks();
                continue;
            }
            foreach (var session in device.Sessions)
            {
                if (!session.CanSamplePeak)
                {
                    session.PeakLevel = 0;
                    continue;
                }
                foreach (string id in session.GroupedInstanceIds)
                {
                    sessions.Add((device.DeviceId, id));
                }
            }
        }

        if (_lastPublishedPeakTargets == null ||
            !PeakTargetsMatch(_lastPublishedPeakTargets, deviceIds, sessions))
        {
            var nextTargets = deviceIds.Count == 0
                ? AudioPeakMeterTargets.Empty
                : new AudioPeakMeterTargets(deviceIds, sessions);
            _lastPublishedPeakTargets = nextTargets;
            _engine.SetPeakMeterTargets(nextTargets);
        }
    }

    private static bool PeakTargetsMatch(
        AudioPeakMeterTargets cached,
        List<string> deviceIds,
        List<(string DeviceId, string InstanceId)> sessions)
    {
        if (deviceIds.Count == 0)
        {
            return cached.IsEmpty;
        }

        if (cached.DeviceIds.Count != deviceIds.Count)
        {
            return false;
        }

        for (int i = 0; i < deviceIds.Count; i++)
        {
            if (!cached.DeviceIds.Contains(deviceIds[i]))
            {
                return false;
            }
        }

        int cachedSessionCount = 0;
        foreach (var kvp in cached.SessionIdsByDevice)
        {
            cachedSessionCount += kvp.Value.Count;
        }

        if (cachedSessionCount != sessions.Count)
        {
            return false;
        }

        for (int i = 0; i < sessions.Count; i++)
        {
            var (deviceId, instanceId) = sessions[i];
            if (!cached.SessionIdsByDevice.TryGetValue(deviceId, out var instanceIds) ||
                !instanceIds.Contains(instanceId))
            {
                return false;
            }
        }

        return true;
    }

    internal void ApplySnapshot(AudioStateSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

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
                    UpdatePeakMeterTargets);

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

        bool prevHasVisibleDevices = HasVisibleDevices;
        bool prevIsEmptyStateVisible = IsEmptyStateVisible;
        bool prevIsEmptyDueToHidden = IsEmptyDueToHiddenDevices;
        string prevEmptyStateTitle = EmptyStateTitle;
        string prevEmptyStateDescription = EmptyStateDescription;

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

        if (HasVisibleDevices != prevHasVisibleDevices)
        {
            OnPropertyChanged(nameof(HasVisibleDevices));
        }
        if (IsEmptyStateVisible != prevIsEmptyStateVisible)
        {
            OnPropertyChanged(nameof(IsEmptyStateVisible));
        }
        if (IsEmptyDueToHiddenDevices != prevIsEmptyDueToHidden)
        {
            OnPropertyChanged(nameof(IsEmptyDueToHiddenDevices));
        }
        if (!string.Equals(EmptyStateTitle, prevEmptyStateTitle, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(EmptyStateTitle));
        }
        if (!string.Equals(EmptyStateDescription, prevEmptyStateDescription, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(EmptyStateDescription));
        }

        UpdatePeakMeterTargets();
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
        if (_isFlyoutOpen)
        {
            OnFlyoutClosed();
        }
        _transientErrorTimer.Stop();
        _transientErrorTimer.Tick -= OnTransientErrorTimerTick;
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.PeaksUpdated -= OnEnginePeaksUpdated;
        _settings.SettingsChanged -= OnSettingsChanged;
    }
}
