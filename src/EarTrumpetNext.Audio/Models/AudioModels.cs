namespace EarTrumpetNext.Audio.Models;

public enum AudioRole
{
    Console = 0,
    Multimedia = 1,
    Communications = 2
}

public enum AudioSessionVisualState
{
    Inactive = 0,
    Active = 1,
    Expired = 2
}

public enum PersistedRouteState
{
    Unknown = 0,
    SystemDefault = 1,
    CustomDevice = 2,
    Mixed = 3
}

public sealed record AudioCommandResult(
    bool Succeeded,
    bool PartiallySucceeded = false,
    int HResult = 0,
    string? Message = null)
{
    public static AudioCommandResult Ok() => new(true, false, 0, null);
    public static AudioCommandResult Fail(int hResult, string message) => new(false, false, hResult, message);
    public static AudioCommandResult Partial(int hResult, string message) => new(false, true, hResult, message);
}

public sealed record AudioSessionSnapshot(
    string SessionId,
    string InstanceId,
    string DeviceId,
    int ProcessId,
    string DisplayName,
    string ProcessName,
    string? ExecutablePath,
    string? IconPath,
    bool IsSystemSounds,
    float Volume,
    bool IsMuted,
    AudioSessionVisualState State,
    string? PersistedDeviceId,
    Guid GroupingParam,
    IReadOnlyList<string> GroupedInstanceIds,
    IReadOnlyList<int> GroupedProcessIds,
    string GroupKey = "",
    PersistedRouteState RouteState = PersistedRouteState.Unknown,
    bool HasMixedVolume = false,
    bool HasMixedMute = false,
    string? PackageFamilyName = null,
    bool IsMultiProcessSession = false,
    bool IsVolumeAvailable = true,
    bool IsMuteAvailable = true);

public sealed record AudioDeviceSnapshot(
    string DeviceId,
    string FriendlyName,
    string ShortName,
    string Description,
    string? IconPath,
    float Volume,
    bool IsMuted,
    bool IsDefaultMultimedia,
    bool IsDefaultCommunications,
    bool IsActive,
    IReadOnlyList<AudioSessionSnapshot> Sessions,
    bool IsVolumeAvailable = true,
    bool IsMuteAvailable = true);

public sealed record AudioStateSnapshot(
    long Version,
    DateTimeOffset Timestamp,
    bool IsConnected,
    string? ErrorMessage,
    string? DefaultMultimediaDeviceId,
    string? DefaultCommunicationsDeviceId,
    IReadOnlyList<AudioDeviceSnapshot> Devices,
    bool IsPerAppRoutingSupported = false,
    int PerAppRoutingInitHResult = 0);

public sealed record AudioPeakSnapshot(
    IReadOnlyDictionary<string, float> DevicePeaks,
    IReadOnlyDictionary<string, float> SessionPeaks);

public sealed class AudioPeakMeterTargets
{
    public static AudioPeakMeterTargets Empty { get; } = new(
        Array.Empty<string>(),
        Array.Empty<string>());

    public IReadOnlySet<string> DeviceIds { get; }
    public IReadOnlySet<string> SessionInstanceIds { get; }

    public bool IsEmpty => DeviceIds.Count == 0 && SessionInstanceIds.Count == 0;

    public AudioPeakMeterTargets(
        IEnumerable<string>? deviceIds,
        IEnumerable<string>? sessionInstanceIds)
    {
        var devSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (deviceIds != null)
        {
            foreach (var id in deviceIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    devSet.Add(id);
                }
            }
        }

        var sessSet = new HashSet<string>(StringComparer.Ordinal);
        if (sessionInstanceIds != null)
        {
            foreach (var id in sessionInstanceIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    sessSet.Add(id);
                }
            }
        }

        DeviceIds = devSet;
        SessionInstanceIds = sessSet;
    }
}
