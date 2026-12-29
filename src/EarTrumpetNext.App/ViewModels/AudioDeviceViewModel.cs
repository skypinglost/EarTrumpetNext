using System.Collections.ObjectModel;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.App.ViewModels;

public sealed class AudioDeviceViewModel : ObservableObject
{
    private readonly IAudioEngine _engine;
    private readonly SettingsService _settings;
    private readonly AppIconCache _iconCache;
    private readonly Action<string?> _reportTransientError;
    private readonly AudioVolumePushCoordinator _volumePush;

    private string _friendlyName = string.Empty;
    private string _shortName = string.Empty;
    private string _description = string.Empty;
    private double _volumePercent;
    private bool _isMuted;
    private bool _isVolumeAvailable = true;
    private bool _isMuteAvailable = true;
    private double _peakLevel;
    private bool _isDefaultMultimedia;
    private bool _isDefaultCommunications;
    private bool _isExpanded;
    private bool _isHidden;

    public string DeviceId { get; }

    public string FriendlyName
    {
        get => _friendlyName;
        private set
        {
            if (SetProperty(ref _friendlyName, value))
            {
                OnPropertyChanged(nameof(ExpandAutomationName));
                OnPropertyChanged(nameof(MuteAutomationName));
                OnPropertyChanged(nameof(DefaultButtonAutomationName));
                OnPropertyChanged(nameof(VolumeSliderAutomationName));
            }
        }
    }

    public string ShortName
    {
        get => _shortName;
        private set => SetProperty(ref _shortName, value);
    }

    public string Description
    {
        get => _description;
        private set => SetProperty(ref _description, value);
    }

    public bool IsDefaultMultimedia
    {
        get => _isDefaultMultimedia;
        private set
        {
            if (SetProperty(ref _isDefaultMultimedia, value))
            {
                SetAsDefaultCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsDefaultCommunications
    {
        get => _isDefaultCommunications;
        private set => SetProperty(ref _isDefaultCommunications, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ExpandGlyph));
                OnPropertyChanged(nameof(ExpandToolTip));
                OnPropertyChanged(nameof(ExpandAutomationName));
            }
        }
    }

    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            if (SetProperty(ref _isHidden, value))
            {
                OnPropertyChanged(nameof(ToggleHiddenMenuHeader));
            }
        }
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
                OnPropertyChanged(nameof(IsEffectivelyMuted));
                OnPropertyChanged(nameof(MuteToolTip));
                ToggleMuteCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsEffectivelyMuted => IsMuteAvailable && IsMuted;
    public string ExpandGlyph => IsExpanded ? "\uE70E" : "\uE70D";
    public string ExpandToolTip => IsExpanded ? "收起应用混音" : "展开应用混音";
    public string ExpandAutomationName => IsExpanded ? $"收起 {FriendlyName} 的应用混音" : $"展开 {FriendlyName} 的应用混音";
    public string MuteToolTip => !IsMuteAvailable ? "此设备不支持静音控制" : (IsMuted ? "取消静音" : "静音");
    public string MuteAutomationName => IsMuted ? $"取消静音 {FriendlyName}" : $"静音 {FriendlyName}";
    public string ToggleMuteMenuHeader => IsMuted ? "取消静音" : "静音";
    public string ToggleHiddenMenuHeader => IsHidden ? "显示此设备" : "隐藏此设备";
    public string DefaultButtonAutomationName => $"将 {FriendlyName} 设为默认播放设备";
    public string VolumeSliderAutomationName => $"{FriendlyName} 主音量";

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
                    _volumePush.QueueVolumePush(() => _engine.SetDeviceVolumeAsync(DeviceId, volume));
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
                OnPropertyChanged(nameof(IsEffectivelyMuted));
                OnPropertyChanged(nameof(MuteToolTip));
                OnPropertyChanged(nameof(MuteAutomationName));
                OnPropertyChanged(nameof(ToggleMuteMenuHeader));
                if (!_volumePush.IsSuppressed)
                {
                    _ = _volumePush.PushMuteAsync(() => _engine.SetDeviceMuteAsync(DeviceId, value));
                }
            }
        }
    }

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

    public ObservableCollection<AudioSessionViewModel> Sessions { get; } = new();

    public bool HasSessions => Sessions.Count > 0;

    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand SetAsDefaultCommand { get; }
    public RelayCommand ToggleExpandCommand { get; }
    public RelayCommand ToggleHiddenCommand { get; }

    public AudioDeviceViewModel(
        AudioDeviceSnapshot snapshot,
        bool isRoutingSupported,
        IAudioEngine engine,
        SettingsService settings,
        AppIconCache iconCache,
        Action<string?> reportTransientError)
    {
        DeviceId = snapshot.DeviceId;
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;
        _reportTransientError = reportTransientError;
        _volumePush = new AudioVolumePushCoordinator(
            reportTransientError,
            SetVolumeFromSnapshot,
            SetMuteFromSnapshot);

        // Only default device starts expanded so secondary / virtual devices stay compact and accessible
        _isExpanded = snapshot.IsDefaultMultimedia;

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
        SetAsDefaultCommand = new RelayCommand(
            () => _ = PushSetDefaultAsync(),
            () => !IsDefaultMultimedia);
        ToggleExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        ToggleHiddenCommand = new RelayCommand(() =>
            _settings.SetDeviceHidden(DeviceId, !_settings.IsDeviceHidden(DeviceId)));

        UpdateFrom(snapshot, isRoutingSupported);
    }

    public void UpdateFrom(AudioDeviceSnapshot snapshot, bool isRoutingSupported)
    {
        FriendlyName = snapshot.FriendlyName;
        ShortName = snapshot.ShortName;
        Description = snapshot.Description;
        IsDefaultMultimedia = snapshot.IsDefaultMultimedia;
        IsDefaultCommunications = snapshot.IsDefaultCommunications;
        IsHidden = _settings.IsDeviceHidden(DeviceId);
        IsVolumeAvailable = snapshot.IsVolumeAvailable;
        IsMuteAvailable = snapshot.IsMuteAvailable;

        _volumePush.ApplySnapshot(snapshot.Volume, snapshot.IsMuted);

        ReconcileSessions(snapshot.Sessions, isRoutingSupported);
    }

    private void ReconcileSessions(IReadOnlyList<AudioSessionSnapshot> incoming, bool isRoutingSupported)
    {
        bool showInactive = _settings.Current.ShowInactiveSessions;
        var filtered = showInactive
            ? incoming
            : incoming.Where(s => s.State == AudioSessionVisualState.Active || s.IsSystemSounds).ToList();

        // M04: Match existing rows by stable GroupKey so multi-stream apps don't jump or lose focus
        KeyedCollectionReconciler.Reconcile(
            Sessions,
            filtered,
            static session => session.GroupKey,
            static snap => string.IsNullOrWhiteSpace(snap.GroupKey) ? snap.InstanceId : snap.GroupKey,
            StringComparer.Ordinal,
            snap => new AudioSessionViewModel(
                snap,
                isRoutingSupported,
                _engine,
                _settings,
                _iconCache,
                _reportTransientError),
            (existing, snap) => existing.UpdateFrom(snap, isRoutingSupported));

        OnPropertyChanged(nameof(HasSessions));
    }

    public void ApplyPeaks(AudioPeakSnapshot peaks)
    {
        bool deviceKnownMuted = IsMuteAvailable && IsMuted;
        if (peaks.DevicePeaks.TryGetValue(DeviceId, out float devPeak))
        {
            PeakLevel = deviceKnownMuted ? 0 : devPeak * (VolumePercent / 100.0);
        }
        else
        {
            PeakLevel = 0;
        }

        foreach (var session in Sessions)
        {
            float maxPeak = 0f;
            foreach (var instId in session.GroupedInstanceIds)
            {
                if (peaks.SessionPeaks.TryGetValue(instId, out float sPeak) && sPeak > maxPeak)
                {
                    maxPeak = sPeak;
                }
            }

            bool sessionKnownMuted = session.IsMuteAvailable && session.IsMuted;
            session.PeakLevel = (deviceKnownMuted || sessionKnownMuted) ? 0 : maxPeak * (session.VolumePercent / 100.0);
        }
    }

    public void ClearPeaks()
    {
        PeakLevel = 0;
        foreach (var session in Sessions)
        {
            session.PeakLevel = 0;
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
            OnPropertyChanged(nameof(SpeakerGlyph));
            OnPropertyChanged(nameof(IsEffectivelyMuted));
            OnPropertyChanged(nameof(MuteToolTip));
            OnPropertyChanged(nameof(MuteAutomationName));
            OnPropertyChanged(nameof(ToggleMuteMenuHeader));
        }
    }

    private async Task PushSetDefaultAsync()
    {
        try
        {
            var result = await _engine.SetDefaultDeviceAsync(DeviceId, _settings.Current.SyncCommunicationsDevice);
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
