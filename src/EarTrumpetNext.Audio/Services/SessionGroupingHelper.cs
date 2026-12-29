using System.IO;
using System.Runtime.InteropServices;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.Audio.Services;

internal static class SessionGroupingHelper
{
    private struct SessionGroupBucket
    {
        public AudioSessionSnapshot First;
        public List<AudioSessionSnapshot>? Multiple;
    }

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
        int initialCapacity = 0;
        if (rawSessions is IReadOnlyCollection<AudioSessionSnapshot> readOnlyCollection)
        {
            initialCapacity = readOnlyCollection.Count;
            if (initialCapacity == 0)
            {
                return new List<AudioSessionSnapshot>();
            }
        }

        var buckets = initialCapacity > 0
            ? new Dictionary<string, SessionGroupBucket>(initialCapacity, StringComparer.Ordinal)
            : new Dictionary<string, SessionGroupBucket>(StringComparer.Ordinal);

        foreach (var session in rawSessions)
        {
            string groupKey = ComputeGroupKey(session);
            ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(buckets, groupKey, out bool exists);
            if (!exists)
            {
                bucket.First = session;
            }
            else if (bucket.Multiple == null)
            {
                bucket.Multiple = new List<AudioSessionSnapshot>(2) { bucket.First, session };
            }
            else
            {
                bucket.Multiple.Add(session);
            }
        }

        if (buckets.Count == 0)
        {
            return new List<AudioSessionSnapshot>();
        }

        var grouped = new List<AudioSessionSnapshot>(buckets.Count);

        foreach (var kvp in buckets)
        {
            string groupKey = kvp.Key;
            var bucket = kvp.Value;

            if (bucket.Multiple == null)
            {
                var single = bucket.First;
                IReadOnlyList<int> singlePids = (!single.IsMultiProcessSession && !single.IsSystemSounds)
                    ? SanitizeSingleSessionPids(single.GroupedProcessIds)
                    : Array.Empty<int>();
                grouped.Add(single with
                {
                    GroupKey = groupKey,
                    Volume = AudioEngine.SanitizeScalar(single.Volume),
                    IsMuted = single.IsMuteAvailable && single.IsMuted,
                    GroupedProcessIds = singlePids
                });
                continue;
            }

            var items = bucket.Multiple;
            items.Sort(static (a, b) => string.CompareOrdinal(a.InstanceId, b.InstanceId));

            AudioSessionSnapshot? firstActive = null;
            var allInstanceIds = new List<string>(items.Count);
            var seenInstanceIds = new HashSet<string>(items.Count, StringComparer.Ordinal);
            List<int>? allPids = null;
            HashSet<int>? seenPids = null;

            bool isVolumeAvailable = false;
            float minVol = float.MaxValue;
            float maxVol = float.MinValue;
            bool hasActiveVol = false;
            float maxActiveVol = float.MinValue;
            bool hasActiveUnmutedVol = false;
            float maxActiveUnmutedVol = float.MinValue;

            int readableMuteCount = 0;
            bool anyReadableMuted = false;
            bool allReadableMuted = true;
            bool allMultiProcess = true;

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                bool isActive = item.State == AudioSessionVisualState.Active;
                if (isActive && firstActive == null)
                {
                    firstActive = item;
                }

                if (seenInstanceIds.Add(item.InstanceId))
                {
                    allInstanceIds.Add(item.InstanceId);
                }

                // F6: Aggregate only from already-filtered GroupedProcessIds and never re-include multi-process sessions
                if (!item.IsMultiProcessSession && !item.IsSystemSounds)
                {
                    var itemPids = item.GroupedProcessIds;
                    for (int p = 0; p < itemPids.Count; p++)
                    {
                        int pid = itemPids[p];
                        if (pid <= 0)
                        {
                            continue;
                        }

                        seenPids ??= new HashSet<int>();
                        if (seenPids.Add(pid))
                        {
                            allPids ??= new List<int>();
                            allPids.Add(pid);
                        }
                    }
                }

                if (!item.IsMultiProcessSession)
                {
                    allMultiProcess = false;
                }

                // F8: Aggregate volume/mixed-volume strictly over members with IsVolumeAvailable
                if (item.IsVolumeAvailable)
                {
                    float sanitizedVol = AudioEngine.SanitizeScalar(item.Volume);
                    if (!isVolumeAvailable)
                    {
                        isVolumeAvailable = true;
                        minVol = sanitizedVol;
                        maxVol = sanitizedVol;
                    }
                    else
                    {
                        if (sanitizedVol < minVol) minVol = sanitizedVol;
                        if (sanitizedVol > maxVol) maxVol = sanitizedVol;
                    }

                    if (isActive)
                    {
                        if (!hasActiveVol || sanitizedVol > maxActiveVol)
                        {
                            hasActiveVol = true;
                            maxActiveVol = sanitizedVol;
                        }

                        if (!(item.IsMuteAvailable && item.IsMuted))
                        {
                            if (!hasActiveUnmutedVol || sanitizedVol > maxActiveUnmutedVol)
                            {
                                hasActiveUnmutedVol = true;
                                maxActiveUnmutedVol = sanitizedVol;
                            }
                        }
                    }
                }

                // F8: Aggregate mute/mixed-mute strictly over members with IsMuteAvailable
                if (item.IsMuteAvailable)
                {
                    readableMuteCount++;
                    if (item.IsMuted)
                    {
                        anyReadableMuted = true;
                    }
                    else
                    {
                        allReadableMuted = false;
                    }
                }
            }

            // Deterministic representative selection: first active (ordered by InstanceId), else first item
            var primary = firstActive ?? items[0];
            bool anyActive = firstActive != null;

            float aggregateVolume;
            bool hasMixedVolume;
            if (isVolumeAvailable)
            {
                hasMixedVolume = (maxVol - minVol) > 0.015f;

                // Volume display: prefer max active unmuted (or mute-unknown) volume, then max active, then max overall
                aggregateVolume = hasActiveUnmutedVol
                    ? maxActiveUnmutedVol
                    : (hasActiveVol ? maxActiveVol : maxVol);
            }
            else
            {
                aggregateVolume = AudioEngine.SanitizeScalar(primary.Volume);
                hasMixedVolume = false;
            }

            bool isMuteAvailable = readableMuteCount > 0;
            bool isMuted;
            bool hasMixedMute;
            if (!isMuteAvailable)
            {
                isMuted = false;
                hasMixedMute = false;
            }
            else if (readableMuteCount == items.Count)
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
                GroupedProcessIds = allPids ?? (IReadOnlyList<int>)Array.Empty<int>(),
                IsMultiProcessSession = allMultiProcess,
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

    private static IReadOnlyList<int> SanitizeSingleSessionPids(IReadOnlyList<int> pids)
    {
        int count = pids.Count;
        if (count == 0)
        {
            return Array.Empty<int>();
        }

        if (count == 1)
        {
            return pids[0] > 0 ? pids : Array.Empty<int>();
        }

        int firstPositive = 0;
        List<int>? result = null;
        HashSet<int>? seen = null;

        for (int i = 0; i < count; i++)
        {
            int pid = pids[i];
            if (pid <= 0)
            {
                continue;
            }

            if (firstPositive == 0)
            {
                firstPositive = pid;
                continue;
            }

            if (result == null)
            {
                if (pid == firstPositive)
                {
                    continue;
                }

                result = new List<int>(count) { firstPositive, pid };
                seen = new HashSet<int> { firstPositive, pid };
            }
            else if (seen!.Add(pid))
            {
                result.Add(pid);
            }
        }

        if (result != null)
        {
            return result;
        }

        return firstPositive > 0 ? new[] { firstPositive } : Array.Empty<int>();
    }

    internal static (PersistedRouteState State, string? DeviceId) AggregateRouteState(IReadOnlyList<AudioSessionSnapshot> items)
    {
        if (items.Count == 0)
        {
            return (PersistedRouteState.Unknown, null);
        }

        string? firstCustomDeviceId = null;
        bool hasMultipleCustomDevices = false;
        bool hasDefault = false;
        bool hasMixed = false;
        bool hasUnknown = false;
        bool allUnknown = true;

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            switch (item.RouteState)
            {
                case PersistedRouteState.Unknown:
                    hasUnknown = true;
                    break;
                case PersistedRouteState.SystemDefault:
                    allUnknown = false;
                    hasDefault = true;
                    break;
                case PersistedRouteState.Mixed:
                    allUnknown = false;
                    hasMixed = true;
                    break;
                case PersistedRouteState.CustomDevice:
                    allUnknown = false;
                    if (!string.IsNullOrWhiteSpace(item.PersistedDeviceId))
                    {
                        if (firstCustomDeviceId == null)
                        {
                            firstCustomDeviceId = item.PersistedDeviceId;
                        }
                        else if (!string.Equals(firstCustomDeviceId, item.PersistedDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            hasMultipleCustomDevices = true;
                        }
                    }
                    break;
                default:
                    allUnknown = false;
                    break;
            }
        }

        if (allUnknown)
        {
            return (PersistedRouteState.Unknown, null);
        }

        bool hasCustom = firstCustomDeviceId != null;

        // R8: Never promote partial Unknown into a definite SystemDefault or CustomDevice
        if (hasMixed || hasUnknown || hasMultipleCustomDevices || (hasCustom && hasDefault))
        {
            return (PersistedRouteState.Mixed, firstCustomDeviceId);
        }

        if (hasCustom)
        {
            return (PersistedRouteState.CustomDevice, firstCustomDeviceId);
        }

        return (PersistedRouteState.SystemDefault, null);
    }
}
