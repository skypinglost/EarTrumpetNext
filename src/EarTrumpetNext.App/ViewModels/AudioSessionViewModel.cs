using System.ComponentModel;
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
    private static readonly PropertyChangedEventArgs PeakLevelChangedEventArgs = new(nameof(PeakLevel));

    private readonly record struct PendingSessionVolumePush(
        IReadOnlyList<string> TargetInstanceIds,
        string DeviceId,
        float Volume,
        long Sequence);

    private readonly IAudioEngine _engine;
    private readonly SettingsService _settings;
    private readonly AppIconCache _iconCache;
    private readonly Action<string?> _reportTransientError;
    private readonly Action? _onMeteringStateChanged;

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
    private bool _suppressAudioPush;
    private int _iconRequestVersion;
    private bool _volumePushInFlight;
    private PendingSessionVolumePush? _pendingVolumeToPush;
    private long _volumePushSequence;
    private long _lastCompletedVolumePushSequence;
    private double? _lastSnapshotVolumePercent;
    private bool? _lastSnapshotMuted;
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
                if (!_suppressAudioPush)
                {
                    QueueVolumePush((float)(clamped / 100.0));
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
                if (ShowMutedIndicator)
                {
                    PeakLevel = 0;
                }
                _onMeteringStateChanged?.Invoke();
                if (!_suppressAudioPush)
                {
                    _ = PushMuteAsync(value);
                }
            }
        }
    }

    public double IconOpacity => (IsMuteAvailable && IsMuted) ? 0.38 : 1.0;

    public double PeakLevel
    {
        get => _peakLevel;
        set => SetProperty(ref _peakLevel, AudioDeviceViewModel.QuantizePeakLevel(value), PeakLevelChangedEventArgs);
    }

    public string VolumeText => IsVolumeAvailable ? ((int)Math.Round(VolumePercent)).ToString() : "--";

    public string SpeakerGlyph
    {
        get
        {
            if (IsMuteAvailable && IsMuted) return "\uE74F";
            if (!IsVolumeAvailable) return "\uE992";
            if (VolumePercent <= 0.1) return IsMuteAvailable ? "\uE74F" : "\uE992";
            if (VolumePercent < 34) return "\uE993";
            if (VolumePercent < 67) return "\uE994";
            return "\uE995";
        }
    }

    private bool HasActiveVolumePush =>
        _volumePushInFlight ||
        _pendingVolumeToPush.HasValue ||
        _lastCompletedVolumePushSequence < _volumePushSequence;

    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand RouteToDeviceCommand { get; }

    public AudioSessionViewModel(
        AudioSessionSnapshot snapshot,
        bool isRoutingSupported,
        IAudioEngine engine,
        SettingsService settings,
        AppIconCache iconCache,
        Action<string?> reportTransientError,
        Action? onMeteringStateChanged = null)
    {
        GroupKey = string.IsNullOrWhiteSpace(snapshot.GroupKey) ? snapshot.InstanceId : snapshot.GroupKey;
        InstanceId = snapshot.InstanceId;
        DeviceId = snapshot.DeviceId;
        _isRoutingSupported = isRoutingSupported;
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;
        _reportTransientError = reportTransientError;
        _onMeteringStateChanged = onMeteringStateChanged;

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

        double newVol = Math.Round(snapshot.Volume * 100.0);
        _lastSnapshotVolumePercent = newVol;
        _lastSnapshotMuted = snapshot.IsMuted;

        _suppressAudioPush = true;
        try
        {
            if (!HasActiveVolumePush && Math.Abs(_volumePercent - newVol) >= 1.0)
            {
                _volumePercent = newVol;
                OnPropertyChanged(nameof(VolumePercent));
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(SpeakerGlyph));
            }

            if (_isMuted != snapshot.IsMuted)
            {
                _isMuted = snapshot.IsMuted;
                OnPropertyChanged(nameof(IsMuted));
                OnPropertyChanged(nameof(IconOpacity));
                OnPropertyChanged(nameof(ShowMutedIndicator));
                OnPropertyChanged(nameof(SpeakerGlyph));
                OnPropertyChanged(nameof(MuteToolTip));
                OnPropertyChanged(nameof(MuteAutomationName));
            }

            if (ShowMutedIndicator || !IsActive)
            {
                PeakLevel = 0;
            }
        }
        finally
        {
            _suppressAudioPush = false;
        }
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

    private void QueueVolumePush(float volume)
    {
        long sequence = ++_volumePushSequence;
        var capturedInstanceIds = GroupedInstanceIds.Count == 0
            ? Array.Empty<string>()
            : GroupedInstanceIds.ToArray();
        _pendingVolumeToPush = new PendingSessionVolumePush(capturedInstanceIds, DeviceId, volume, sequence);

        if (_volumePushInFlight)
        {
            return;
        }

        _ = DrainVolumePushAsync();
    }

    private async Task DrainVolumePushAsync()
    {
        _volumePushInFlight = true;
        bool lastWriteFailed = false;
        try
        {
            while (_pendingVolumeToPush.HasValue)
            {
                var pending = _pendingVolumeToPush.Value;
                _pendingVolumeToPush = null;
                lastWriteFailed = false;

                try
                {
                    var result = await _engine.SetSessionVolumeAsync(
                        pending.DeviceId,
                        pending.TargetInstanceIds,
                        pending.Volume);
                    if (!result.Succeeded)
                    {
                        lastWriteFailed = true;
                        if (!string.IsNullOrWhiteSpace(result.Message))
                        {
                            _reportTransientError(result.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    lastWriteFailed = true;
                    _reportTransientError(ex.Message);
                }
                finally
                {
                    if (pending.Sequence > _lastCompletedVolumePushSequence)
                    {
                        _lastCompletedVolumePushSequence = pending.Sequence;
                    }
                }
            }
        }
        finally
        {
            _volumePushInFlight = false;
            if (lastWriteFailed && !HasActiveVolumePush && _lastSnapshotVolumePercent.HasValue)
            {
                ApplySnapshotVolume(_lastSnapshotVolumePercent.Value);
            }
        }
    }

    private void ApplySnapshotVolume(double volumePercent)
    {
        _suppressAudioPush = true;
        try
        {
            if (Math.Abs(_volumePercent - volumePercent) >= 1.0)
            {
                _volumePercent = volumePercent;
                OnPropertyChanged(nameof(VolumePercent));
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(SpeakerGlyph));
            }
        }
        finally
        {
            _suppressAudioPush = false;
        }
    }

    private void ApplySnapshotMute(bool muted)
    {
        _suppressAudioPush = true;
        try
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
                if (ShowMutedIndicator)
                {
                    PeakLevel = 0;
                }
                _onMeteringStateChanged?.Invoke();
            }
        }
        finally
        {
            _suppressAudioPush = false;
        }
    }

    private async Task PushMuteAsync(bool muted)
    {
        bool failed = false;
        try
        {
            var result = await _engine.SetSessionMuteAsync(DeviceId, GroupedInstanceIds, muted);
            if (!result.Succeeded)
            {
                failed = true;
                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    _reportTransientError(result.Message);
                }
            }
        }
        catch (Exception ex)
        {
            failed = true;
            _reportTransientError(ex.Message);
        }

        if (failed && _lastSnapshotMuted.HasValue)
        {
            ApplySnapshotMute(_lastSnapshotMuted.Value);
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
