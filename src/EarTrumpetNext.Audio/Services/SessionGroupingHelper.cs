using System.IO;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.Audio.Services;

internal static class SessionGroupingHelper
{
    private static readonly HashSet<string> SharedHostExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "applicationframehost.exe",
        "svchost.exe",
        "dllhost.exe",
        "wwahost.exe",
        "runtimebroker.exe",
        "backgroundtaskhost.exe"
    };

    public static string ComputeGroupKey(AudioSessionSnapshot session)
    {
        return ComputeGroupKey(
            session.IsSystemSounds,
            session.PackageFamilyName,
            session.ExecutablePath,
            session.ProcessId,
            session.GroupingParam,
            session.InstanceId);
    }

    internal static string ComputeGroupKey(
        bool isSystemSounds,
        string? packageFamilyName,
        string? executablePath,
        int processId,
        Guid groupingParam,
        string instanceId)
    {
        if (isSystemSounds)
        {
            return "__SYSTEM_SOUNDS__";
        }

        if (!string.IsNullOrWhiteSpace(packageFamilyName))
        {
            return $"pkg:{packageFamilyName.ToLowerInvariant()}";
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string fileName = Path.GetFileName(executablePath);
            if (!SharedHostExecutables.Contains(fileName))
            {
                return $"exe:{executablePath.ToLowerInvariant()}";
            }
        }

        // Unknown path or shared system host: do not merge across distinct PIDs.
        return processId > 0
            ? $"pid:{processId}|{groupingParam:N}"
            : $"inst:{instanceId}";
    }

    internal static bool IsReusableGroupKey(string? groupKey)
    {
        return !string.IsNullOrWhiteSpace(groupKey) &&
               !groupKey.StartsWith("inst:", StringComparison.Ordinal);
    }

    public static List<AudioSessionSnapshot> GroupAndSort(IEnumerable<AudioSessionSnapshot> rawSessions)
    {
        var grouped = new List<AudioSessionSnapshot>();

        foreach (var group in rawSessions.GroupBy(ComputeGroupKey, StringComparer.Ordinal))
        {
            string groupKey = group.Key;
            var items = group.OrderBy(x => x.InstanceId, StringComparer.Ordinal).ToList();

            // Deterministic representative selection: first active (ordered by InstanceId), else first item
            var primary = items.FirstOrDefault(x => x.State == AudioSessionVisualState.Active) ?? items[0];

            if (items.Count == 1)
            {
                var singlePids = (!primary.IsMultiProcessSession && !primary.IsSystemSounds)
                    ? primary.GroupedProcessIds.Where(p => p > 0).Distinct().ToList()
                    : (IReadOnlyList<int>)Array.Empty<int>();
                grouped.Add(primary with
                {
                    GroupKey = groupKey,
                    Volume = AudioEngine.SanitizeScalar(primary.Volume),
                    IsMuted = primary.IsMuteAvailable && primary.IsMuted,
                    GroupedProcessIds = singlePids
                });
                continue;
            }

            var allInstanceIds = items.Select(x => x.InstanceId).Distinct(StringComparer.Ordinal).ToList();
            // F6: Aggregate only from already-filtered GroupedProcessIds and never re-include multi-process sessions
            var allPids = items
                .Where(x => !x.IsMultiProcessSession && !x.IsSystemSounds)
                .SelectMany(x => x.GroupedProcessIds)
                .Where(p => p > 0)
                .Distinct()
                .ToList();
            bool anyActive = items.Any(x => x.State == AudioSessionVisualState.Active);

            // F8: Aggregate volume/mixed-volume strictly over members with IsVolumeAvailable
            var volumeMembers = items.Where(x => x.IsVolumeAvailable).ToList();
            bool isVolumeAvailable = volumeMembers.Count > 0;
            float aggregateVolume;
            bool hasMixedVolume;
            if (isVolumeAvailable)
            {
                float minVol = volumeMembers.Min(x => AudioEngine.SanitizeScalar(x.Volume));
                float maxVol = volumeMembers.Max(x => AudioEngine.SanitizeScalar(x.Volume));
                hasMixedVolume = (maxVol - minVol) > 0.015f;

                // Volume display: prefer max active unmuted (or mute-unknown) volume, then max active, then max overall
                aggregateVolume = volumeMembers
                    .Where(x => x.State == AudioSessionVisualState.Active && !(x.IsMuteAvailable && x.IsMuted))
                    .Select(x => (float?)AudioEngine.SanitizeScalar(x.Volume))
                    .Max()
                    ?? volumeMembers.Where(x => x.State == AudioSessionVisualState.Active).Select(x => (float?)AudioEngine.SanitizeScalar(x.Volume)).Max()
                    ?? maxVol;
            }
            else
            {
                aggregateVolume = AudioEngine.SanitizeScalar(primary.Volume);
                hasMixedVolume = false;
            }

            // F8: Aggregate mute/mixed-mute strictly over members with IsMuteAvailable
            var muteMembers = items.Where(x => x.IsMuteAvailable).ToList();
            bool isMuteAvailable = muteMembers.Count > 0;
            bool isMuted;
            bool hasMixedMute;
            if (!isMuteAvailable)
            {
                isMuted = false;
                hasMixedMute = false;
            }
            else
            {
                bool hasUnreadableMute = muteMembers.Count < items.Count;
                bool allReadableMuted = muteMembers.All(x => x.IsMuted);
                bool anyReadableMuted = muteMembers.Any(x => x.IsMuted);

                if (!hasUnreadableMute)
                {
                    isMuted = allReadableMuted;
                    hasMixedMute = anyReadableMuted && !allReadableMuted;
                }
                else
                {
                    // Never treat unknown/unreadable members as muted
                    isMuted = false;
                    hasMixedMute = anyReadableMuted;
                }
            }

            var (routeState, persistedDeviceId) = AggregateRouteState(items);

            grouped.Add(primary with
            {
                GroupKey = groupKey,
                Volume = AudioEngine.SanitizeScalar(aggregateVolume),
                State = anyActive ? AudioSessionVisualState.Active : primary.State,
                IsMuted = isMuted,
                HasMixedVolume = hasMixedVolume,
                HasMixedMute = hasMixedMute,
                RouteState = routeState,
                PersistedDeviceId = persistedDeviceId,
                GroupedInstanceIds = allInstanceIds,
                GroupedProcessIds = allPids,
                IsMultiProcessSession = items.All(x => x.IsMultiProcessSession),
                IsVolumeAvailable = isVolumeAvailable,
                IsMuteAvailable = isMuteAvailable
            });
        }

        grouped.Sort((a, b) =>
        {
            if (a.IsSystemSounds != b.IsSystemSounds)
            {
                return a.IsSystemSounds ? 1 : -1;
            }
            if (a.State != b.State)
            {
                return a.State == AudioSessionVisualState.Active ? -1 : 1;
            }
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
        });

        return grouped;
    }

    internal static (PersistedRouteState State, string? DeviceId) AggregateRouteState(IReadOnlyList<AudioSessionSnapshot> items)
    {
        var customDevices = items
            .Where(x => x.RouteState == PersistedRouteState.CustomDevice && !string.IsNullOrWhiteSpace(x.PersistedDeviceId))
            .Select(x => x.PersistedDeviceId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool hasDefault = items.Any(x => x.RouteState == PersistedRouteState.SystemDefault);
        bool hasMixed = items.Any(x => x.RouteState == PersistedRouteState.Mixed);
        bool hasUnknown = items.Any(x => x.RouteState == PersistedRouteState.Unknown);
        bool allUnknown = items.All(x => x.RouteState == PersistedRouteState.Unknown);

        if (allUnknown)
        {
            return (PersistedRouteState.Unknown, null);
        }

        // R8: Never promote partial Unknown into a definite SystemDefault or CustomDevice
        if (hasMixed || hasUnknown || customDevices.Count > 1 || (customDevices.Count == 1 && hasDefault))
        {
            return (PersistedRouteState.Mixed, customDevices.FirstOrDefault());
        }

        if (customDevices.Count == 1)
        {
            return (PersistedRouteState.CustomDevice, customDevices[0]);
        }

        return (PersistedRouteState.SystemDefault, null);
    }
}
