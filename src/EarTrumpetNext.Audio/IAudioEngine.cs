using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.Audio;

public interface IAudioEngine : IAsyncDisposable
{
    AudioStateSnapshot CurrentState { get; }

    event EventHandler<AudioStateSnapshot>? StateChanged;
    event EventHandler<AudioPeakSnapshot>? PeaksUpdated;

    Task StartAsync(CancellationToken cancellationToken = default);
    Task RefreshAsync();

    Task SetDeviceVolumeAsync(string deviceId, float volume);
    Task SetDeviceMuteAsync(string deviceId, bool isMuted);
    Task SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true);

    Task SetSessionVolumeAsync(string deviceId, string sessionInstanceId, float volume);
    Task SetSessionMuteAsync(string deviceId, string sessionInstanceId, bool isMuted);
    Task RouteProcessToDeviceAsync(int processId, string? targetDeviceId, bool includeCommunications = true);

    void SetPeakMeteringEnabled(bool enabled);
}
