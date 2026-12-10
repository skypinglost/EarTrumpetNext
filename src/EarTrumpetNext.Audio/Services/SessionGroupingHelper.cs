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
        if (session.IsSystemSounds)
        {
            return "__SYSTEM_SOUNDS__";
        }

        if (!string.IsNullOrWhiteSpace(session.PackageFamilyName))
        {
            return $"pkg:{session.PackageFamilyName.ToLowerInvariant()}";
        }

        if (!string.IsNullOrWhiteSpace(session.ExecutablePath))
        {
            string fileName = Path.GetFileName(session.ExecutablePath);
            if (!SharedHostExecutables.Contains(fileName))
            {
                return $"exe:{session.ExecutablePath.ToLowerInvariant()}";
            }
        }

        // Unknown path or shared system host: do not merge across distinct PIDs.
        return session.ProcessId > 0
            ? $"pid:{session.ProcessId}|{session.GroupingParam:N}"
            : $"inst:{session.InstanceId}";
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
                grouped.Add(primary with { GroupKey = groupKey });
                continue;
            }

            var allInstanceIds = items.Select(x => x.InstanceId).Distinct(StringComparer.Ordinal).ToList();
            var allPids = items.Select(x => x.ProcessId).Where(p => p > 0).Distinct().ToList();
            bool anyActive = items.Any(x => x.State == AudioSessionVisualState.Active);

            // Only aggregate volume/mute over members whose getter succeeded (fallback to all if none)
            var volumeMembers = items.Where(x => x.IsVolumeAvailable).ToList();
            if (volumeMembers.Count == 0)
            {
                volumeMembers = items;
            }

            // Never report muted if any member is still unmuted
            bool allMuted = volumeMembers.All(x => x.IsMuted);
            bool anyMuted = volumeMembers.Any(x => x.IsMuted);
            bool hasMixedMute = anyMuted && !allMuted;

            float minVol = volumeMembers.Min(x => x.Volume);
            float maxVol = volumeMembers.Max(x => x.Volume);
            bool hasMixedVolume = (maxVol - minVol) > 0.015f;

            // Volume display: prefer max active unmuted volume, then max active, then max overall
            float aggregateVolume = volumeMembers
                .Where(x => x.State == AudioSessionVisualState.Active && !x.IsMuted)
                .Select(x => (float?)x.Volume)
                .Max()
                ?? volumeMembers.Where(x => x.State == AudioSessionVisualState.Active).Select(x => (float?)x.Volume).Max()
                ?? maxVol;

            var (routeState, persistedDeviceId) = AggregateRouteState(items);

            grouped.Add(primary with
            {
                GroupKey = groupKey,
                Volume = Math.Clamp(aggregateVolume, 0f, 1f),
                State = anyActive ? AudioSessionVisualState.Active : primary.State,
                IsMuted = allMuted,
                HasMixedVolume = hasMixedVolume,
                HasMixedMute = hasMixedMute,
                RouteState = routeState,
                PersistedDeviceId = persistedDeviceId,
                GroupedInstanceIds = allInstanceIds,
                GroupedProcessIds = allPids,
                IsVolumeAvailable = items.Any(x => x.IsVolumeAvailable)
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
