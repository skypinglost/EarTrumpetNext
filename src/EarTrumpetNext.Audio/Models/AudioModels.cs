using System.Collections.Frozen;

namespace EarTrumpetNext.Audio.Models;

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

public sealed class AudioPeakMeterTargets
{
    public static AudioPeakMeterTargets Empty { get; } = new(
        Array.Empty<string>(),
        Array.Empty<(string DeviceId, string InstanceId)>());

    public FrozenSet<string> DeviceIds { get; }
    public FrozenDictionary<string, FrozenSet<string>> SessionIdsByDevice { get; }
    public bool IsEmpty => DeviceIds.Count == 0 && SessionIdsByDevice.Count == 0;

    public AudioPeakMeterTargets(
        IEnumerable<string> deviceIds,
        IEnumerable<(string DeviceId, string InstanceId)> sessions)
    {
        DeviceIds = deviceIds.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        SessionIdsByDevice = sessions.GroupBy(s => s.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(
                group => group.Key,
                group => group.Select(s => s.InstanceId).ToFrozenSet(StringComparer.Ordinal),
                StringComparer.OrdinalIgnoreCase);
    }
}

public sealed record AudioPeakSnapshot(
    IReadOnlyDictionary<string, float> DevicePeaks,
    IReadOnlyDictionary<string, float> SessionPeaks);
