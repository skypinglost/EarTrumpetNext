using System.Collections.ObjectModel;
using System.ComponentModel;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.App.ViewModels;

public sealed class AudioDeviceViewModel : ObservableObject
{
    private static readonly PropertyChangedEventArgs PeakLevelChangedArgs = new(nameof(PeakLevel));
    private readonly record struct PendingDeviceVolumePush(float Volume, long Sequence);

    private readonly IAudioEngine _engine;
    private readonly SettingsService _settings;
    private readonly AppIconCache _iconCache;
    private readonly Action<string?> _reportTransientError;
    private readonly Action? _updatePeakMeterTargets;

    private string _friendlyName = string.Empty;
    private double _volumePercent;
    private bool _isMuted;
    private bool _isVolumeAvailable = true;
    private bool _isMuteAvailable = true;
    private double _peakLevel;
    private bool _isDefaultMultimedia;
    private bool _isExpanded;
    private bool _isHidden;
    private bool _suppressAudioPush;
    private bool _volumePushInFlight;
    private PendingDeviceVolumePush? _pendingVolumeToPush;
    private long _volumePushSequence;
    private long _lastCompletedVolumePushSequence;
    private double? _lastSnapshotVolumePercent;
    private bool? _lastSnapshotMuted;
    private readonly Dictionary<string, AudioSessionViewModel> _sessionsByKey = new(StringComparer.Ordinal);
    private readonly List<AudioSessionSnapshot> _filteredSessions = new();
    private readonly HashSet<string> _incomingSessionKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenSessionKeys = new(StringComparer.Ordinal);
    private AudioDeviceSnapshot? _lastSnapshot;
    private IReadOnlyList<AudioSessionSnapshot>? _lastSessions;
    private bool _lastIsRoutingSupported;
    private bool _lastShowInactiveSessions;

    internal int AllDevicesIndex { get; set; } = -1;
    internal int VisibleDevicesIndex { get; set; } = -1;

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
                _updatePeakMeterTargets?.Invoke();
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
    internal bool CanSampleDevicePeak => !IsEffectivelyMuted;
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
                OnPropertyChanged(nameof(IsEffectivelyMuted));
                OnPropertyChanged(nameof(MuteToolTip));
                OnPropertyChanged(nameof(MuteAutomationName));
                OnPropertyChanged(nameof(ToggleMuteMenuHeader));
                if (!_suppressAudioPush)
                {
                    _updatePeakMeterTargets?.Invoke();
                    _ = PushMuteAsync(value);
                }
            }
        }
    }

    public double PeakLevel
    {
        get => _peakLevel;
        set => SetPeakLevel(ref _peakLevel, value, PeakLevelChangedArgs);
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
        Action<string?> reportTransientError,
        Action? updatePeakMeterTargets = null)
    {
        DeviceId = snapshot.DeviceId;
        _engine = engine;
        _settings = settings;
        _iconCache = iconCache;
        _reportTransientError = reportTransientError;
        _updatePeakMeterTargets = updatePeakMeterTargets;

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
        bool isHidden = _settings.IsDeviceHidden(DeviceId);
        bool showInactive = _settings.Current.ShowInactiveSessions;

        if (ReferenceEquals(_lastSnapshot, snapshot) &&
            _lastIsRoutingSupported == isRoutingSupported &&
            _isHidden == isHidden &&
            _lastShowInactiveSessions == showInactive &&
            !HasActiveVolumePush)
        {
            return;
        }

        FriendlyName = snapshot.FriendlyName;
        IsDefaultMultimedia = snapshot.IsDefaultMultimedia;
        IsHidden = isHidden;
        IsVolumeAvailable = snapshot.IsVolumeAvailable;
        IsMuteAvailable = snapshot.IsMuteAvailable;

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
                OnPropertyChanged(nameof(SpeakerGlyph));
                OnPropertyChanged(nameof(IsEffectivelyMuted));
                OnPropertyChanged(nameof(MuteToolTip));
                OnPropertyChanged(nameof(MuteAutomationName));
                OnPropertyChanged(nameof(ToggleMuteMenuHeader));
            }
        }
        finally
        {
            _suppressAudioPush = false;
        }

        if (!ReferenceEquals(_lastSessions, snapshot.Sessions) ||
            _lastIsRoutingSupported != isRoutingSupported ||
            _lastShowInactiveSessions != showInactive)
        {
            ReconcileSessions(snapshot.Sessions, isRoutingSupported, showInactive);
            _lastSessions = snapshot.Sessions;
        }

        _lastIsRoutingSupported = isRoutingSupported;
        _lastShowInactiveSessions = showInactive;
        _lastSnapshot = HasActiveVolumePush ? null : snapshot;
    }

    private void ReconcileSessions(IReadOnlyList<AudioSessionSnapshot> incoming, bool isRoutingSupported, bool showInactive)
    {
        bool hadSessions = Sessions.Count > 0;
        IReadOnlyList<AudioSessionSnapshot> filtered;
        if (showInactive)
        {
            filtered = incoming;
        }
        else
        {
            _filteredSessions.Clear();
            for (int i = 0; i < incoming.Count; i++)
            {
                var s = incoming[i];
                if (s.State == AudioSessionVisualState.Active || s.IsSystemSounds)
                {
                    _filteredSessions.Add(s);
                }
            }
            filtered = _filteredSessions;
        }

        // M04: Match existing rows by stable GroupKey so multi-stream apps don't jump or lose focus
        _incomingSessionKeys.Clear();
        for (int i = 0; i < filtered.Count; i++)
        {
            var snap = filtered[i];
            _incomingSessionKeys.Add(string.IsNullOrWhiteSpace(snap.GroupKey) ? snap.InstanceId : snap.GroupKey);
        }

        // Remove gone sessions
        bool removedAny = false;
        for (int i = Sessions.Count - 1; i >= 0; i--)
        {
            var session = Sessions[i];
            if (!_incomingSessionKeys.Contains(session.GroupKey))
            {
                _sessionsByKey.Remove(session.GroupKey);
                session.SessionListIndex = -1;
                Sessions.RemoveAt(i);
                removedAny = true;
            }
        }
        if (removedAny)
        {
            RefreshSessionIndices(0, Sessions.Count - 1);
        }

        // Update or insert in order
        int targetIndex = 0;
        _seenSessionKeys.Clear();
        for (int i = 0; i < filtered.Count; i++)
        {
            var snap = filtered[i];
            string key = string.IsNullOrWhiteSpace(snap.GroupKey) ? snap.InstanceId : snap.GroupKey;
            if (!_seenSessionKeys.Add(key))
            {
                if (_sessionsByKey.TryGetValue(key, out var dupExisting))
                {
                    dupExisting.UpdateFrom(snap, isRoutingSupported);
                }
                continue;
            }

            if (_sessionsByKey.TryGetValue(key, out var existing))
            {
                existing.UpdateFrom(snap, isRoutingSupported);
                int currentIndex = existing.SessionListIndex;
                if (currentIndex >= 0 && currentIndex != targetIndex && targetIndex < Sessions.Count)
                {
                    Sessions.Move(currentIndex, targetIndex);
                    RefreshSessionIndices(Math.Min(currentIndex, targetIndex), Math.Max(currentIndex, targetIndex));
                }
            }
            else
            {
                var created = new AudioSessionViewModel(
                    snap,
                    isRoutingSupported,
                    _engine,
                    _settings,
                    _iconCache,
                    _reportTransientError,
                    _updatePeakMeterTargets);

                _sessionsByKey[key] = created;
                if (targetIndex <= Sessions.Count)
                {
                    Sessions.Insert(targetIndex, created);
                    RefreshSessionIndices(targetIndex, Sessions.Count - 1);
                }
                else
                {
                    Sessions.Add(created);
                    created.SessionListIndex = Sessions.Count - 1;
                }
            }

            targetIndex++;
        }

        _filteredSessions.Clear();
        _incomingSessionKeys.Clear();
        _seenSessionKeys.Clear();

        if ((Sessions.Count > 0) != hadSessions)
        {
            OnPropertyChanged(nameof(HasSessions));
        }
    }

    private void RefreshSessionIndices(int startIndex, int endIndex)
    {
        for (int i = startIndex; i <= endIndex; i++)
        {
            Sessions[i].SessionListIndex = i;
        }
    }

    public void ApplyPeaks(AudioPeakSnapshot peaks)
    {
        if (!CanSampleDevicePeak)
        {
            return;
        }

        peaks.DevicePeaks.TryGetValue(DeviceId, out float devPeak);
        PeakLevel = devPeak * (VolumePercent / 100.0);
        if (!IsExpanded)
        {
            return;
        }

        for (int i = 0; i < Sessions.Count; i++)
        {
            var session = Sessions[i];
            if (!session.CanSamplePeak)
            {
                session.PeakLevel = 0;
                continue;
            }
            float maxPeak = 0f;
            for (int j = 0; j < session.GroupedInstanceIds.Count; j++)
            {
                string instId = session.GroupedInstanceIds[j];
                if (peaks.SessionPeaks.TryGetValue(instId, out float sPeak) && sPeak > maxPeak)
                {
                    maxPeak = sPeak;
                }
            }

            session.PeakLevel = maxPeak * (session.VolumePercent / 100.0);
        }
    }

    public void ClearSessionPeaks()
    {
        for (int i = 0; i < Sessions.Count; i++)
        {
            Sessions[i].PeakLevel = 0;
        }
    }

    public void ClearPeaks()
    {
        PeakLevel = 0;
        ClearSessionPeaks();
    }

    private void QueueVolumePush(float volume)
    {
        long sequence = ++_volumePushSequence;
        _pendingVolumeToPush = new PendingDeviceVolumePush(volume, sequence);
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
                    var result = await _engine.SetDeviceVolumeAsync(DeviceId, pending.Volume);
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
                OnPropertyChanged(nameof(SpeakerGlyph));
                OnPropertyChanged(nameof(IsEffectivelyMuted));
                OnPropertyChanged(nameof(MuteToolTip));
                OnPropertyChanged(nameof(MuteAutomationName));
                OnPropertyChanged(nameof(ToggleMuteMenuHeader));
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
            var result = await _engine.SetDeviceMuteAsync(DeviceId, muted);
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
            _updatePeakMeterTargets?.Invoke();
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
