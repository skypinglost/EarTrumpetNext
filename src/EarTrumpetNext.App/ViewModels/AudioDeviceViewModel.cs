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

    private string _friendlyName = string.Empty;
    private string _shortName = string.Empty;
    private string _description = string.Empty;
    private double _volumePercent;
    private bool _isMuted;
    private double _peakLevel;
    private bool _isDefaultMultimedia;
    private bool _isDefaultCommunications;
    private bool _isExpanded;
    private bool _isHidden;
    private bool _suppressAudioPush;

    public string DeviceId { get; }

    public string FriendlyName
    {
        get => _friendlyName;
        private set => SetProperty(ref _friendlyName, value);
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
        private set => SetProperty(ref _isDefaultMultimedia, value);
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
            }
        }
    }

    public bool IsHidden
    {
        get => _isHidden;
        set => SetProperty(ref _isHidden, value);
    }

    public string ExpandGlyph => IsExpanded ? "\uE70E" : "\uE70D";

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
                    _ = _engine.SetDeviceVolumeAsync(DeviceId, (float)(clamped / 100.0));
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
                if (!_suppressAudioPush)
                {
                    _ = _engine.SetDeviceMuteAsync(DeviceId, value);
                }
            }
        }
    }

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

    public ObservableCollection<AudioSessionViewModel> Sessions { get; } = new();

    public bool HasSessions => Sessions.Count > 0;

    public RelayCommand ToggleMuteCommand { get; }
    public RelayCommand SetAsDefaultCommand { get; }
    public RelayCommand ToggleExpandCommand { get; }
    public RelayCommand ToggleHiddenCommand { get; }

    public AudioDeviceViewModel(
        AudioDeviceSnapshot snapshot,
        IAudioEngine engine,
        SettingsService settings,
        AppIconCache iconCache)
    {
        DeviceId = snapshot.DeviceId;
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;

        // Default device starts expanded; secondary devices start expanded only if they have active sessions
        _isExpanded = snapshot.IsDefaultMultimedia || snapshot.Sessions.Any(s => s.State == AudioSessionVisualState.Active && !s.IsSystemSounds);

        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
        SetAsDefaultCommand = new RelayCommand(() =>
            _ = _engine.SetDefaultDeviceAsync(DeviceId, _settings.Current.SyncCommunicationsDevice));
        ToggleExpandCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
        ToggleHiddenCommand = new RelayCommand(() =>
            _settings.SetDeviceHidden(DeviceId, !_settings.IsDeviceHidden(DeviceId)));

        UpdateFrom(snapshot);
    }

    public void UpdateFrom(AudioDeviceSnapshot snapshot)
    {
        FriendlyName = snapshot.FriendlyName;
        ShortName = snapshot.ShortName;
        Description = snapshot.Description;
        IsDefaultMultimedia = snapshot.IsDefaultMultimedia;
        IsDefaultCommunications = snapshot.IsDefaultCommunications;
        IsHidden = _settings.IsDeviceHidden(DeviceId);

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
                OnPropertyChanged(nameof(SpeakerGlyph));
            }
        }
        finally
        {
            _suppressAudioPush = false;
        }

        ReconcileSessions(snapshot.Sessions);
    }

    private void ReconcileSessions(IReadOnlyList<AudioSessionSnapshot> incoming)
    {
        bool showInactive = _settings.Current.ShowInactiveSessions;
        var filtered = showInactive
            ? incoming
            : incoming.Where(s => s.State == AudioSessionVisualState.Active || s.IsSystemSounds).ToList();

        var existingById = Sessions.ToDictionary(s => s.InstanceId, StringComparer.Ordinal);
        var incomingIds = new HashSet<string>(filtered.Select(s => s.InstanceId), StringComparer.Ordinal);

        // Remove gone sessions
        for (int i = Sessions.Count - 1; i >= 0; i--)
        {
            if (!incomingIds.Contains(Sessions[i].InstanceId))
            {
                Sessions.RemoveAt(i);
            }
        }

        // Update or insert in order
        for (int targetIndex = 0; targetIndex < filtered.Count; targetIndex++)
        {
            var snap = filtered[targetIndex];
            if (existingById.TryGetValue(snap.InstanceId, out var existing))
            {
                existing.UpdateFrom(snap);
                int currentIndex = Sessions.IndexOf(existing);
                if (currentIndex >= 0 && currentIndex != targetIndex)
                {
                    Sessions.Move(currentIndex, targetIndex);
                }
            }
            else
            {
                var created = new AudioSessionViewModel(snap, _engine, _settings, _iconCache);
                if (targetIndex <= Sessions.Count)
                {
                    Sessions.Insert(targetIndex, created);
                }
                else
                {
                    Sessions.Add(created);
                }
            }
        }

        OnPropertyChanged(nameof(HasSessions));
    }

    public void ApplyPeaks(AudioPeakSnapshot peaks)
    {
        if (peaks.DevicePeaks.TryGetValue(DeviceId, out float devPeak))
        {
            PeakLevel = IsMuted ? 0 : devPeak * (VolumePercent / 100.0);
        }
        else
        {
            PeakLevel = 0;
        }

        foreach (var session in Sessions)
        {
            if (peaks.SessionPeaks.TryGetValue(session.InstanceId, out float sPeak))
            {
                session.PeakLevel = (IsMuted || session.IsMuted) ? 0 : sPeak * (session.VolumePercent / 100.0);
            }
            else
            {
                session.PeakLevel = 0;
            }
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
}
