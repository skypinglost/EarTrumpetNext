using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.Audio;

public interface IAudioEngine : IAsyncDisposable
{
    AudioStateSnapshot CurrentState { get; }

    event EventHandler<AudioStateSnapshot>? StateChanged;
    event EventHandler<AudioPeakSnapshot>? PeaksUpdated;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task RefreshAsync();

    Task<AudioCommandResult> SetDeviceVolumeAsync(string deviceId, float volume);
    Task<AudioCommandResult> SetDeviceMuteAsync(string deviceId, bool isMuted);
    Task<AudioCommandResult> SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true);

    Task<AudioCommandResult> SetSessionVolumeAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, float volume);
    Task<AudioCommandResult> SetSessionMuteAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, bool isMuted);
    Task<AudioCommandResult> RouteProcessesToDeviceAsync(
        IReadOnlyList<int> processIds,
        string? targetDeviceId,
        bool includeCommunications = true,
        IReadOnlyList<string>? expectedInstanceIds = null);

    void SetFlyoutVisible(bool visible);
    // null samples all tracked meters. Empty explicitly requests silence.
    void SetPeakMeterTargets(AudioPeakMeterTargets? targets);
    void SetPeakMeteringEnabled(bool enabled);
}
