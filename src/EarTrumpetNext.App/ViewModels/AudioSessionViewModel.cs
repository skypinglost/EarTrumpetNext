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

    private string _displayName = string.Empty;
    private string _processName = string.Empty;
    private string? _executablePath;
    private ImageSource? _icon;
    private double _volumePercent;
    private bool _isMuted;
    private double _peakLevel;
    private bool _isActive;
    private string? _persistedDeviceId;
    private bool _isSystemSounds;
    private bool _suppressAudioPush;

    public string InstanceId { get; }
    public string DeviceId { get; private set; }
    public int ProcessId { get; private set; }
    public IReadOnlyList<string> GroupedInstanceIds { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<int> GroupedProcessIds { get; private set; } = Array.Empty<int>();

    public string DisplayName
    {
        get => _displayName;
        private set => SetProperty(ref _displayName, value);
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

    public bool CanRoute => !IsSystemSounds && GroupedProcessIds.Count > 0;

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
            }
        }
    }

    public bool HasCustomRoute => !string.IsNullOrWhiteSpace(PersistedDeviceId);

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
                    _ = _engine.SetSessionVolumeAsync(DeviceId, GroupedInstanceIds, (float)(clamped / 100.0));
                    if (IsMuted && clamped > 0)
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
                if (!_suppressAudioPush)
                {
                    _ = _engine.SetSessionMuteAsync(DeviceId, GroupedInstanceIds, value);
                }
            }
        }
    }

    public double IconOpacity => IsMuted ? 0.38 : 1.0;

    public double PeakLevel
    {
        get => _peakLevel;
        set => SetProperty(ref _peakLevel, Math.Clamp(value, 0.0, 1.0));
    }

    public string VolumeText => ((int)Math.Round(VolumePercent)).ToString();

    public string SpeakerGlyph
    {
        get
        {
            if (IsMuted || VolumePercent <= 0.1) return "\uE74F";
            if (VolumePercent < 34) return "\uE993";
            if (VolumePercent < 67) return "\uE994";
            return "\uE995";
        }
    }

    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand RouteToDeviceCommand { get; }

    public AudioSessionViewModel(
        AudioSessionSnapshot snapshot,
        IAudioEngine engine,
        SettingsService settings,
        AppIconCache iconCache)
    {
        InstanceId = snapshot.InstanceId;
        DeviceId = snapshot.DeviceId;
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;

        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
        RouteToDeviceCommand = new RelayCommand(param =>
        {
            if (!CanRoute)
            {
                return;
            }

            string? targetDeviceId = param as string;
            _ = _engine.RouteProcessesToDeviceAsync(GroupedProcessIds, targetDeviceId, _settings.Current.SyncCommunicationsDevice);
        });

        UpdateFrom(snapshot);
    }

    public void UpdateFrom(AudioSessionSnapshot snapshot)
    {
        DeviceId = snapshot.DeviceId;
        ProcessId = snapshot.ProcessId;
        GroupedInstanceIds = snapshot.GroupedInstanceIds;
        GroupedProcessIds = snapshot.GroupedProcessIds;
        DisplayName = snapshot.DisplayName;
        ProcessName = snapshot.ProcessName;
        IsSystemSounds = snapshot.IsSystemSounds;
        IsActive = snapshot.State == AudioSessionVisualState.Active;
        PersistedDeviceId = snapshot.PersistedDeviceId;
        OnPropertyChanged(nameof(CanRoute));

        if (!string.Equals(_executablePath, snapshot.ExecutablePath, StringComparison.OrdinalIgnoreCase))
        {
            _executablePath = snapshot.ExecutablePath;
            Icon = _iconCache.GetIcon(_executablePath);
        }

        _suppressAudioPush = true;
        try
        {
            double newVol = Math.Round(snapshot.Volume * 100.0);
            if (Math.Abs(_volumePercent - newVol) >= 1.0)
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
                OnPropertyChanged(nameof(SpeakerGlyph));
            }
        }
        finally
        {
            _suppressAudioPush = false;
        }
    }
}
