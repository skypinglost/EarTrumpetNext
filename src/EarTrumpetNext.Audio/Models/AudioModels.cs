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
    IReadOnlyList<int> GroupedProcessIds);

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
    IReadOnlyList<AudioSessionSnapshot> Sessions);

public sealed record AudioStateSnapshot(
    long Version,
    DateTimeOffset Timestamp,
    bool IsConnected,
    string? ErrorMessage,
    string? DefaultMultimediaDeviceId,
    string? DefaultCommunicationsDeviceId,
    IReadOnlyList<AudioDeviceSnapshot> Devices);

public sealed record AudioPeakSnapshot(
    IReadOnlyDictionary<string, float> DevicePeaks,
    IReadOnlyDictionary<string, float> SessionPeaks);
