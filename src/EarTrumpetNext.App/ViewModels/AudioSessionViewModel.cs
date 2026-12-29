using System.Windows;
using System.Windows.Media;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.App.ViewModels;

public sealed class RouteTargetItem(string? deviceId, string displayName, bool isCurrent)
{
    public string? DeviceId { get; } = deviceId;
    public string DisplayName { get; } = displayName;
    public bool IsCurrent { get; } = isCurrent;
}

public sealed class AudioSessionViewModel : ObservableObject
{
    private readonly IAudioEngine _engine;
    private readonly SettingsService _settings;
    private readonly AppIconCache _iconCache;
    private readonly Action<string?> _reportTransientError;
    private readonly AudioVolumePushCoordinator _volumePush;

    private string _displayName = string.Empty;
    private string _processName = string.Empty;
    private string? _executablePath;
    private string? _inFlightIconPath;
    private ImageSource? _icon;
    private double _volumePercent;
    private bool _isMuted;
    private bool _isVolumeAvailable = true;
    private bool _isMuteAvailable = true;
    private double _peakLevel;
    private bool _isActive;
    private string? _persistedDeviceId;
    private PersistedRouteState _routeState;
    private bool _isSystemSounds;
    private bool _isRoutingSupported;
    private bool _hasMixedVolume;
    private bool _hasMixedMute;
    private int _iconRequestVersion;
    private readonly bool _hasWpfApplication = Application.Current != null;

    public string GroupKey { get; }
    public string InstanceId { get; private set; }
    public string DeviceId { get; private set; }
    public int ProcessId { get; private set; }
    public IReadOnlyList<string> GroupedInstanceIds { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<int> GroupedProcessIds { get; private set; } = Array.Empty<int>();

    public string DisplayName
    {
        get => _displayName;
        private set
        {
            if (SetProperty(ref _displayName, value))
            {
                OnPropertyChanged(nameof(MuteAutomationName));
                OnPropertyChanged(nameof(VolumeSliderAutomationName));
                OnPropertyChanged(nameof(RouteAutomationName));
            }
        }
    }

    public string ProcessName
    {
        get => _processName;
        private set => SetProperty(ref _processName, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            if (SetProperty(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => Icon != null;

    public bool IsSystemSounds
    {
        get => _isSystemSounds;
        private set
        {
            if (SetProperty(ref _isSystemSounds, value))
            {
                OnPropertyChanged(nameof(CanRoute));
            }
        }
    }

    public bool CanRoute => _isRoutingSupported && !IsSystemSounds && GroupedProcessIds.Count > 0;

    public bool IsActive
    {
        get => _isActive;
        private set => SetProperty(ref _isActive, value);
    }

    public string? PersistedDeviceId
    {
        get => _persistedDeviceId;
        private set
        {
            if (SetProperty(ref _persistedDeviceId, value))
            {
                OnPropertyChanged(nameof(HasCustomRoute));
                OnPropertyChanged(nameof(RouteBadgeText));
            }
        }
    }

    public PersistedRouteState RouteState
    {
        get => _routeState;
        private set
        {
            if (SetProperty(ref _routeState, value))
            {
                OnPropertyChanged(nameof(HasCustomRoute));
                OnPropertyChanged(nameof(RouteBadgeText));
            }
        }
    }

    public bool HasCustomRoute =>
        RouteState == PersistedRouteState.CustomDevice ||
        RouteState == PersistedRouteState.Mixed;

    public string RouteBadgeText => RouteState == PersistedRouteState.Mixed ? "部分定向" : "已定向";

    public bool HasMixedVolume
    {
        get => _hasMixedVolume;
        private set => SetProperty(ref _hasMixedVolume, value);
    }

    public bool HasMixedMute
    {
        get => _hasMixedMute;
        private set => SetProperty(ref _hasMixedMute, value);
    }

    public bool IsVolumeAvailable
    {
        get => _isVolumeAvailable;
        private set
        {
            if (SetProperty(ref _isVolumeAvailable, value))
            {
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(SpeakerGlyph));
            }
        }
    }

    public bool IsMuteAvailable
    {
        get => _isMuteAvailable;
        private set
        {
            if (SetProperty(ref _isMuteAvailable, value))
            {
                OnPropertyChanged(nameof(SpeakerGlyph));
                OnPropertyChanged(nameof(IconOpacity));
                OnPropertyChanged(nameof(ShowMutedIndicator));
                OnPropertyChanged(nameof(MuteToolTip));
                ToggleMuteCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool ShowMutedIndicator => IsMuteAvailable && IsMuted;
    public string MuteToolTip => !IsMuteAvailable ? "此应用不支持静音控制" : (IsMuted ? "取消静音" : "静音");
    public string MuteAutomationName => IsMuted ? $"取消静音 {DisplayName}" : $"静音 {DisplayName}";
    public string VolumeSliderAutomationName => $"{DisplayName} 音量";
    public string RouteAutomationName => $"切换 {DisplayName} 的输出设备";

    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            double clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (SetProperty(ref _volumePercent, clamped))
            {
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(SpeakerGlyph));
                if (!_volumePush.IsSuppressed)
                {
                    float volume = (float)(clamped / 100.0);
                    var capturedInstanceIds = GroupedInstanceIds.Count == 0
                        ? Array.Empty<string>()
                        : GroupedInstanceIds.ToArray();
                    string capturedDeviceId = DeviceId;
                    _volumePush.QueueVolumePush(() => _engine.SetSessionVolumeAsync(
                        capturedDeviceId,
                        capturedInstanceIds,
                        volume));
                    if (IsMuteAvailable && IsMuted && clamped > 0)
                    {
                        IsMuted = false;
                    }
                }
            }
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(SpeakerGlyph));
                OnPropertyChanged(nameof(IconOpacity));
                OnPropertyChanged(nameof(ShowMutedIndicator));
                OnPropertyChanged(nameof(MuteToolTip));
                OnPropertyChanged(nameof(MuteAutomationName));
                if (!_volumePush.IsSuppressed)
                {
                    _ = _volumePush.PushMuteAsync(() => _engine.SetSessionMuteAsync(DeviceId, GroupedInstanceIds, value));
                }
            }
        }
    }

    public double IconOpacity => (IsMuteAvailable && IsMuted) ? 0.38 : 1.0;

    public double PeakLevel
    {
        get => _peakLevel;
        set => SetProperty(ref _peakLevel, Math.Clamp(value, 0.0, 1.0));
    }

    public string VolumeText => VolumeDisplayHelper.FormatVolumeText(IsVolumeAvailable, VolumePercent);

    public string SpeakerGlyph => VolumeDisplayHelper.GetSpeakerGlyph(
        IsVolumeAvailable,
        IsMuteAvailable,
        VolumePercent,
        IsMuted);

    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand RouteToDeviceCommand { get; }

    public AudioSessionViewModel(
        AudioSessionSnapshot snapshot,
        bool isRoutingSupported,
        IAudioEngine engine,
        SettingsService settings,
        AppIconCache iconCache,
        Action<string?> reportTransientError)
    {
        GroupKey = string.IsNullOrWhiteSpace(snapshot.GroupKey) ? snapshot.InstanceId : snapshot.GroupKey;
        InstanceId = snapshot.InstanceId;
        DeviceId = snapshot.DeviceId;
        _isRoutingSupported = isRoutingSupported;
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;
        _reportTransientError = reportTransientError;
        _volumePush = new AudioVolumePushCoordinator(
            reportTransientError,
            SetVolumeFromSnapshot,
            SetMuteFromSnapshot);

        ToggleMuteCommand = new RelayCommand(
            () =>
            {
                if (!IsMuteAvailable)
                {
                    return;
                }
                IsMuted = !IsMuted;
            },
            () => IsMuteAvailable);
        RouteToDeviceCommand = new RelayCommand(param =>
        {
            if (!CanRoute)
            {
                return;
            }

            string? targetDeviceId = param as string;
            _ = PushRouteAsync(targetDeviceId);
        });

        UpdateFrom(snapshot, isRoutingSupported);
    }

    public void UpdateFrom(AudioSessionSnapshot snapshot, bool isRoutingSupported)
    {
        InstanceId = snapshot.InstanceId;
        DeviceId = snapshot.DeviceId;
        ProcessId = snapshot.ProcessId;
        GroupedInstanceIds = snapshot.GroupedInstanceIds;
        GroupedProcessIds = snapshot.GroupedProcessIds;
        DisplayName = snapshot.DisplayName;
        ProcessName = snapshot.ProcessName;
        IsSystemSounds = snapshot.IsSystemSounds;
        IsActive = snapshot.State == AudioSessionVisualState.Active;
        RouteState = snapshot.RouteState;
        PersistedDeviceId = snapshot.PersistedDeviceId;
        HasMixedVolume = snapshot.HasMixedVolume;
        HasMixedMute = snapshot.HasMixedMute;
        IsVolumeAvailable = snapshot.IsVolumeAvailable;
        IsMuteAvailable = snapshot.IsMuteAvailable;

        if (_isRoutingSupported != isRoutingSupported)
        {
            _isRoutingSupported = isRoutingSupported;
        }
        OnPropertyChanged(nameof(CanRoute));

        if (!string.Equals(_executablePath, snapshot.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            _executablePath = snapshot.ExecutablePath;
            _inFlightIconPath = null;
            _ = LoadIconAsync(_executablePath);
        }
        else if (Icon == null && !string.IsNullOrWhiteSpace(_executablePath))
        {
            var cached = _iconCache.TryGetCachedIcon(_executablePath);
            if (cached != null)
            {
                Icon = cached;
            }
            else if (!string.Equals(_inFlightIconPath, _executablePath, StringComparison.OrdinalIgnoreCase) &&
                     _iconCache.ShouldRetryLoad(_executablePath))
            {
                // R10 / F12: Retry previously failed loads without attaching duplicate waiters while in-flight
                _ = LoadIconAsync(_executablePath);
            }
        }

        _volumePush.ApplySnapshot(snapshot.Volume, snapshot.IsMuted);
    }

    private async Task LoadIconAsync(string? path)
    {
        int version = ++_iconRequestVersion;
        if (string.IsNullOrWhiteSpace(path))
        {
            _inFlightIconPath = null;
            Icon = null;
            return;
        }

        var cached = _iconCache.TryGetCachedIcon(path);
        if (cached != null)
        {
            _inFlightIconPath = null;
            Icon = cached;
            return;
        }

        _inFlightIconPath = path;
        try
        {
            var loaded = await _iconCache.GetIconAsync(path);
            if (version == _iconRequestVersion && string.Equals(_executablePath, path, StringComparison.OrdinalIgnoreCase))
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null)
                {
                    if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    {
                        return;
                    }

                    if (!dispatcher.CheckAccess())
                    {
                        _ = dispatcher.BeginInvoke(() =>
                        {
                            if (version == _iconRequestVersion && string.Equals(_executablePath, path, StringComparison.OrdinalIgnoreCase))
                            {
                                Icon = loaded;
                            }
                        });
                    }
                    else
                    {
                        Icon = loaded;
                    }
                }
                else if (!_hasWpfApplication)
                {
                    Icon = loaded;
                }
            }
        }
        catch
        {
            // Ignore icon load failures
        }
        finally
        {
            if (version == _iconRequestVersion &&
                string.Equals(_inFlightIconPath, path, StringComparison.OrdinalIgnoreCase))
            {
                _inFlightIconPath = null;
            }
        }
    }

    private void SetVolumeFromSnapshot(double volumePercent)
    {
        if (Math.Abs(_volumePercent - volumePercent) >= 1.0)
        {
            _volumePercent = volumePercent;
            OnPropertyChanged(nameof(VolumePercent));
            OnPropertyChanged(nameof(VolumeText));
            OnPropertyChanged(nameof(SpeakerGlyph));
        }
    }

    private void SetMuteFromSnapshot(bool muted)
    {
        if (_isMuted != muted)
        {
            _isMuted = muted;
            OnPropertyChanged(nameof(IsMuted));
            OnPropertyChanged(nameof(IconOpacity));
            OnPropertyChanged(nameof(ShowMutedIndicator));
            OnPropertyChanged(nameof(SpeakerGlyph));
            OnPropertyChanged(nameof(MuteToolTip));
            OnPropertyChanged(nameof(MuteAutomationName));
        }
    }

    private async Task PushRouteAsync(string? targetDeviceId)
    {
        try
        {
            var result = await _engine.RouteProcessesToDeviceAsync(
                GroupedProcessIds,
                targetDeviceId,
                _settings.Current.SyncCommunicationsDevice,
                expectedInstanceIds: GroupedInstanceIds);

            if (!result.Succeeded && !string.IsNullOrWhiteSpace(result.Message))
            {
                _reportTransientError(result.Message);
            }
        }
        catch (Exception ex)
        {
            _reportTransientError(ex.Message);
        }
    }
}
