using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using EarTrumpetNext.Audio.Interop;
using EarTrumpetNext.Audio.Models;

namespace EarTrumpetNext.Audio.Services;

/// <summary>
/// Thread-isolated Windows Core Audio engine.
/// All COM objects live exclusively on a single dedicated background MTA thread.
/// UI consumers only receive immutable AudioStateSnapshot / AudioPeakSnapshot objects.
/// </summary>
public sealed class AudioEngine : IAudioEngine
{
    private const int DebounceMs = 75;
    private const int PeakIntervalMs = 33; // ~30 fps when flyout is open
    private const float PeakChangeEpsilon = 0.002f;
    private const int UnregisteredSessionPollMs = 1500;
    private const int BaseReconnectDelayMs = 400;
    private const int MaxReconnectDelayMs = 30_000;
    private const int EFail = unchecked((int)0x80004005);
    private const int ENotImpl = unchecked((int)0x80004001);
    private const int EInvalidArg = unchecked((int)0x80070057);
    private const int ErrorNotFoundHr = unchecked((int)0x80070490);
    private const int AudclntSNoSingleProcess = 0x0889000D;

    private readonly record struct WorkItem(Action Execute, Action? Cancel);

    private readonly WorkItem _samplePeaksWorkItem;
    private readonly Channel<WorkItem> _workQueue = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly ProcessInfoResolver _processResolver;
    private readonly Func<IMMDeviceEnumerator>? _enumeratorFactory;
    private readonly IAudioPolicyConfigBridge? _injectedPolicyConfigBridge;
    private readonly Func<int, long>? _processCreationTimeProvider;
    private readonly Action<int>? _onReconnectScheduled;
    private Action<object>? _onReleaseComObject;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TaskCompletionSource _workerExitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _timerLock = new();
    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<string, long> _confirmedRemovedDeviceIds = new(StringComparer.OrdinalIgnoreCase);

    private Thread? _workerThread;
    private Task? _startTask;
    private Task? _disposeTask;
    private bool _workerStarted;
    private int _shutdownCtsRefCount = 1;
    private Timer? _debounceTimer;
    private long _debounceDueTick;
    private Timer? _peakTimer;
    private bool _peakTimerRunning;
    private Timer? _reconnectTimer;

    private volatile bool _peakMeteringEnabled;
    private volatile AudioPeakMeterTargets? _peakMeterTargets;
    private int _resetPeakHistory;
    private volatile bool _disposed;
    private long _snapshotVersion;
    private long _deviceGenerationCounter;
    private long _deviceEventSeq;
    private int _reconnectAttempt;
    private int _peakSampleQueued;
    private long _peakSampleTicks;
    private int _refreshQueued;
    private int _flyoutVisible = 1;
    private int _mutedGroupCount;
    private int _hiddenDirty;
    private int _hasPendingRetry;
    private int _enumerationRetryCount;
    private readonly ConcurrentDictionary<string, int> _deviceRetryCounts = new(StringComparer.OrdinalIgnoreCase);

    // COM state — ONLY touched on _workerThread
    private IMMDeviceEnumerator? _enumerator;
    private EndpointNotificationClient? _notificationClient;
    private IPolicyConfig? _policyConfig;
    private IAudioPolicyConfigBridge? _policyConfigBridge;
    private readonly Dictionary<string, TrackedDevice> _trackedDevices = new(StringComparer.OrdinalIgnoreCase);

    private static readonly AudioPeakSnapshot EmptyPeaks = new(
        FrozenDictionary<string, float>.Empty, FrozenDictionary<string, float>.Empty);
    private AudioPeakSnapshot _lastPeaks = EmptyPeaks;
    private readonly Dictionary<string, float> _devicePeaks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float> _sessionPeaks = new(StringComparer.Ordinal);

    private AudioStateSnapshot _currentState = new(
        Version: 0,
        Timestamp: DateTimeOffset.UtcNow,
        IsConnected: false,
        ErrorMessage: "正在初始化音频引擎...",
        DefaultMultimediaDeviceId: null,
        DefaultCommunicationsDeviceId: null,
        Devices: Array.Empty<AudioDeviceSnapshot>(),
        IsPerAppRoutingSupported: false,
        PerAppRoutingInitHResult: 0);

    public AudioEngine()
        : this(null, null, null, null, null)
    {
    }

    internal AudioEngine(
        Func<IMMDeviceEnumerator>? enumeratorFactory = null,
        IAudioPolicyConfigBridge? policyConfigBridge = null,
        Func<int, long>? processCreationTimeProvider = null,
        Action<int>? onReconnectScheduled = null,
        Action<object>? onReleaseComObject = null)
    {
        _enumeratorFactory = enumeratorFactory;
        _injectedPolicyConfigBridge = policyConfigBridge;
        _processCreationTimeProvider = processCreationTimeProvider;
        _onReconnectScheduled = onReconnectScheduled;
        _onReleaseComObject = onReleaseComObject;
        _processResolver = new ProcessInfoResolver(processCreationTimeProvider);
        _samplePeaksWorkItem = new WorkItem(SamplePeaksOnWorker, () => Interlocked.Exchange(ref _peakSampleQueued, 0));
    }

    internal Action<object>? OnReleaseComObject
    {
        get => Volatile.Read(ref _onReleaseComObject);
        set => Volatile.Write(ref _onReleaseComObject, value);
    }

    public AudioStateSnapshot CurrentState => Volatile.Read(ref _currentState);

    public event EventHandler<AudioStateSnapshot>? StateChanged;
    public event EventHandler<AudioPeakSnapshot>? PeaksUpdated;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        Task startTask;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            if (_startTask != null)
            {
                startTask = _startTask;
            }
            else
            {
                var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startTask = readyTcs.Task;
                _workerStarted = true;
                Interlocked.Increment(ref _shutdownCtsRefCount);

                var thread = new Thread(() => WorkerLoop(readyTcs))
                {
                    Name = "EarTrumpetNext.AudioWorker",
                    IsBackground = true
                };
                thread.SetApartmentState(ApartmentState.MTA);
                _workerThread = thread;

                try
                {
                    thread.Start();
                }
                catch
                {
                    _workerThread = null;
                    _workerStarted = false;
                    _startTask = null;
                    ReleaseShutdownCtsRef();
                    throw;
                }

                startTask = readyTcs.Task;
            }
        }

        return startTask.WaitAsync(cancellationToken);
    }

    public Task RefreshAsync()
    {
        return EnqueueAsync(() =>
        {
            ResetRetryCounters();
            RebuildAllDevicesAndPublish();
            return AudioCommandResult.Ok();
        });
    }

    public void SetFlyoutVisible(bool visible)
    {
        if (!visible)
        {
            Volatile.Write(ref _flyoutVisible, 0);
            return;
        }

        Volatile.Write(ref _flyoutVisible, 1);
        ResetRetryCounters();
        if (Interlocked.Exchange(ref _hiddenDirty, 0) != 0 ||
            Interlocked.Exchange(ref _hasPendingRetry, 0) != 0)
        {
            ScheduleDebouncedRefresh(0);
        }
    }

    internal static int ComputeRetryDelayMs(int retryCount, int initialDelayMs, int maxDelayMs = 30_000)
    {
        if (initialDelayMs <= 0 || maxDelayMs <= 0)
        {
            return 0;
        }

        long delay = initialDelayMs;
        int shifts = Math.Max(0, retryCount - 1);
        for (int i = 0; i < shifts && delay < maxDelayMs; i++)
        {
            delay = Math.Min(maxDelayMs, delay * 2);
        }

        return (int)Math.Min(maxDelayMs, delay);
    }

    private bool IsFlyoutVisible => Volatile.Read(ref _flyoutVisible) != 0;

    private void RecalculateMutedGroupCount()
    {
        int total = 0;
        foreach (var device in _trackedDevices.Values)
        {
            total += device.MutedGroupCount;
        }

        Volatile.Write(ref _mutedGroupCount, total);
    }

    private bool IsDefaultMultimediaDevice(string deviceId)
    {
        return string.Equals(
            Volatile.Read(ref _currentState).DefaultMultimediaDeviceId,
            deviceId,
            StringComparison.OrdinalIgnoreCase);
    }

    internal void MarkHiddenDirty()
    {
        Interlocked.Exchange(ref _hiddenDirty, 1);
        if (Volatile.Read(ref _flyoutVisible) != 0 &&
            Interlocked.Exchange(ref _hiddenDirty, 0) != 0)
        {
            ScheduleDebouncedRefresh(0);
        }
    }

    private void ResetRetryCounters()
    {
        Interlocked.Exchange(ref _reconnectAttempt, 0);
        Interlocked.Exchange(ref _enumerationRetryCount, 0);
        _deviceRetryCounts.Clear();
    }

    private void ScheduleDeviceRetry(string deviceId, int initialDelayMs, int maxDelayMs = 30_000)
    {
        int delay = ComputeDeviceRetryDelay(deviceId, initialDelayMs, maxDelayMs);
        ScheduleRetryOrMarkHidden(deviceId, delay);
    }

    private int ComputeDeviceRetryDelay(string deviceId, int initialDelayMs, int maxDelayMs = 30_000)
    {
        int retry = _deviceRetryCounts.AddOrUpdate(deviceId, 1, (_, previous) => previous + 1);
        return ComputeRetryDelayMs(retry, initialDelayMs, maxDelayMs);
    }

    private void ScheduleRetryOrMarkHidden(string deviceId, int delay)
    {
        if (!IsFlyoutVisible && !IsDefaultMultimediaDevice(deviceId))
        {
            MarkHiddenDirty();
            return;
        }

        Interlocked.Exchange(ref _hasPendingRetry, 1);
        ScheduleDebouncedRefresh(delay, preserveEarlier: true);
    }

    private void ResetDeviceRetry(string deviceId)
    {
        _deviceRetryCounts.TryRemove(deviceId, out _);
    }

    public Task<AudioCommandResult> SetDeviceVolumeAsync(string deviceId, float volume)
    {
        if (!float.IsFinite(volume))
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "音量值无效"));
        }

        float clamped = SanitizeScalar(volume);
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked) || tracked.EndpointVolume == null)
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(ErrorNotFoundHr, "目标音频设备不可用");
            }

            Guid ctx = CoreAudioGuids.EventContext;
            int hr = tracked.EndpointVolume.SetMasterVolumeLevelScalar(clamped, ref ctx);
            if (IsFatalAudioError(hr))
            {
                TriggerRecovery($"设置设备音量失败 (0x{hr:X8})");
                return AudioCommandResult.Fail(hr, $"设置设备音量失败 (0x{hr:X8})");
            }

            if (hr != 0)
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(hr, $"设置设备音量失败 (0x{hr:X8})");
            }

            UpdateSnapshotFast(state =>
            {
                var updated = state.Devices.Select(d =>
                    string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                        ? d with { Volume = clamped, IsVolumeAvailable = true }
                        : d).ToList();
                return state with { Devices = updated };
            });

            return AudioCommandResult.Ok();
        });
    }

    public Task<AudioCommandResult> SetDeviceMuteAsync(string deviceId, bool isMuted)
    {
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked) || tracked.EndpointVolume == null)
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(ErrorNotFoundHr, "目标音频设备不可用");
            }

            Guid ctx = CoreAudioGuids.EventContext;
            int hr = tracked.EndpointVolume.SetMute(isMuted, ref ctx);
            if (IsFatalAudioError(hr))
            {
                TriggerRecovery($"设置设备静音失败 (0x{hr:X8})");
                return AudioCommandResult.Fail(hr, $"设置设备静音失败 (0x{hr:X8})");
            }

            if (hr != 0)
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(hr, $"设置设备静音失败 (0x{hr:X8})");
            }

            UpdateSnapshotFast(state =>
            {
                var updated = state.Devices.Select(d =>
                    string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                        ? d with { IsMuted = isMuted, IsMuteAvailable = true }
                        : d).ToList();
                return state with { Devices = updated };
            });

            return AudioCommandResult.Ok();
        });
    }

    public Task<AudioCommandResult> SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定有效的目标设备"));
        }

        return EnqueueAsync(() =>
        {
            if (_policyConfig == null)
            {
                TryCreatePolicyConfig();
            }

            if (_policyConfig == null)
            {
                return AudioCommandResult.Fail(ENotImpl, "当前系统不支持默认设备切换接口");
            }

            var roles = includeCommunications
                ? new[] { ERole.Console, ERole.Multimedia, ERole.Communications }
                : new[] { ERole.Console, ERole.Multimedia };

            int succeeded = 0;
            int lastErrorHr = 0;
            bool fatal = false;
            foreach (var role in roles)
            {
                int hr = _policyConfig.SetDefaultEndpoint(deviceId, role);
                if (hr == 0)
                {
                    succeeded++;
                }
                else
                {
                    lastErrorHr = hr;
                    if (IsFatalAudioError(hr))
                    {
                        fatal = true;
                        break;
                    }
                }
            }

            if (fatal)
            {
                TriggerRecovery($"切换默认设备失败 (0x{lastErrorHr:X8})");
                return AudioCommandResult.Fail(lastErrorHr, $"切换默认设备失败 (0x{lastErrorHr:X8})");
            }

            ScheduleDebouncedRefresh(30);

            if (succeeded == roles.Length)
            {
                return AudioCommandResult.Ok();
            }

            if (succeeded > 0)
            {
                return AudioCommandResult.Partial(lastErrorHr, $"默认设备仅部分角色切换成功 (0x{lastErrorHr:X8})");
            }

            return AudioCommandResult.Fail(lastErrorHr, $"切换默认设备失败 (0x{lastErrorHr:X8})");
        });
    }

    public Task<AudioCommandResult> SetSessionVolumeAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, float volume)
    {
        if (sessionInstanceIds == null || sessionInstanceIds.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定音频会话"));
        }

        if (!float.IsFinite(volume))
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "音量值无效"));
        }

        float clamped = SanitizeScalar(volume);
        var idSet = new HashSet<string>(sessionInstanceIds, StringComparer.Ordinal);
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(ErrorNotFoundHr, "音频设备不存在或已断开");
            }

            Guid ctx = CoreAudioGuids.EventContext;
            int succeeded = 0;
            int failed = 0;
            int missing = 0;
            int lastErrorHr = 0;
            bool fatal = false;

            foreach (var instanceId in idSet)
            {
                if (!tracked.Sessions.TryGetValue(instanceId, out var session) || session.SimpleVolume == null)
                {
                    missing++;
                    lastErrorHr = ErrorNotFoundHr;
                    continue;
                }

                int hr = session.SimpleVolume.SetMasterVolume(clamped, ref ctx);
                if (hr == 0)
                {
                    succeeded++;
                }
                else
                {
                    failed++;
                    lastErrorHr = hr;
                    if (IsFatalAudioError(hr))
                    {
                        fatal = true;
                    }
                }
            }

            if (fatal)
            {
                TriggerRecovery($"设置应用音量失败 (0x{lastErrorHr:X8})");
                return AudioCommandResult.Fail(lastErrorHr, $"设置应用音量失败 (0x{lastErrorHr:X8})");
            }

            // R1: Only fast-update snapshot if EVERY member succeeded AND idSet exactly matches
            // the current snapshot's full group membership (so newly joined member B is never falsely marked updated).
            if (failed == 0 && missing == 0 && succeeded == idSet.Count &&
                CanFastUpdateSessionGroup(Volatile.Read(ref _currentState), deviceId, idSet))
            {
                UpdateSnapshotFast(state =>
                {
                    var updatedDevices = state.Devices.Select(d =>
                    {
                        if (!string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            return d;
                        }

                        var updatedSessions = d.Sessions.Select(s =>
                            IsExactGroupMatch(s, idSet)
                                ? s with { Volume = clamped, HasMixedVolume = false, IsVolumeAvailable = true }
                                : s).ToList();

                        return d with { Sessions = updatedSessions };
                    }).ToList();

                    return state with { Devices = updatedDevices };
                });

                return AudioCommandResult.Ok();
            }

            // Partial failure or group membership changed: re-read true member states instead of publishing fake success
            RebuildAllDevicesAndPublish();

            if (failed == 0 && missing == 0 && succeeded == idSet.Count)
            {
                return AudioCommandResult.Partial(0, "应用组成员已变化，已同步各流真实音量");
            }

            if (succeeded > 0)
            {
                return AudioCommandResult.Partial(lastErrorHr, $"应用组内仅 {succeeded}/{idSet.Count} 个音频流音量生效");
            }

            return AudioCommandResult.Fail(lastErrorHr, $"设置应用音量失败 (0x{lastErrorHr:X8})");
        });
    }

    public Task<AudioCommandResult> SetSessionMuteAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, bool isMuted)
    {
        if (sessionInstanceIds == null || sessionInstanceIds.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定音频会话"));
        }

        var idSet = new HashSet<string>(sessionInstanceIds, StringComparer.Ordinal);
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(ErrorNotFoundHr, "音频设备不存在或已断开");
            }

            var targetGroupKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var instanceId in idSet)
            {
                if (tracked.TryGetSessionGroupKey(instanceId, out string knownGroupKey))
                {
                    targetGroupKeys.Add(knownGroupKey);
                    continue;
                }

                if (tracked.Sessions.TryGetValue(instanceId, out var session) &&
                    TryResolveSessionGroupKey(session.Control, instanceId, out string groupKey))
                {
                    tracked.SetSessionGroupKey(instanceId, groupKey);
                    targetGroupKeys.Add(groupKey);
                }
            }

            if (!isMuted)
            {
                foreach (var groupKey in targetGroupKeys)
                {
                    tracked.ClearGroupMuted(groupKey);
                }

                RecalculateMutedGroupCount();
            }

            foreach (var (instanceId, session) in tracked.Sessions)
            {
                if (!tracked.TryGetSessionGroupKey(instanceId, out _) &&
                    TryResolveSessionGroupKey(session.Control, instanceId, out string groupKey))
                {
                    tracked.SetSessionGroupKey(instanceId, groupKey);
                }
            }

            var effectiveIdSet = new HashSet<string>(idSet, StringComparer.Ordinal);
            if (targetGroupKeys.Count > 0)
            {
                foreach (var (instanceId, session) in tracked.Sessions)
                {
                    if (session.IsDisconnected || session.IsExpired ||
                        !tracked.TryGetSessionGroupKey(instanceId, out string groupKey) ||
                        !targetGroupKeys.Contains(groupKey))
                    {
                        continue;
                    }

                    effectiveIdSet.Add(instanceId);
                }
            }

            Guid ctx = CoreAudioGuids.EventContext;
            int succeeded = 0;
            int failed = 0;
            int missing = 0;
            int lastErrorHr = 0;
            bool fatal = false;

            foreach (var instanceId in effectiveIdSet)
            {
                if (!tracked.Sessions.TryGetValue(instanceId, out var session))
                {
                    if (idSet.Contains(instanceId))
                    {
                        missing++;
                        lastErrorHr = ErrorNotFoundHr;
                    }
                    continue;
                }

                if (session.SimpleVolume == null)
                {
                    failed++;
                    lastErrorHr = ENotImpl;
                    continue;
                }

                int hr = session.SimpleVolume.SetMute(isMuted, ref ctx);
                if (hr == 0)
                {
                    session.IsMuted = isMuted;
                    succeeded++;
                }
                else
                {
                    failed++;
                    lastErrorHr = hr;
                    if (IsFatalAudioError(hr))
                    {
                        fatal = true;
                    }
                }
            }

            if (fatal)
            {
                TriggerRecovery($"设置应用静音失败 (0x{lastErrorHr:X8})");
                return AudioCommandResult.Fail(lastErrorHr, $"设置应用静音失败 (0x{lastErrorHr:X8})");
            }

            if (isMuted && failed == 0 && succeeded > 0)
            {
                foreach (var groupKey in targetGroupKeys)
                {
                    tracked.MarkGroupMuted(groupKey);
                }

                RecalculateMutedGroupCount();
            }

            // R1: Require exact group membership match before fast-updating mute state
            if (failed == 0 && missing == 0 && effectiveIdSet.Count == idSet.Count &&
                succeeded == idSet.Count &&
                CanFastUpdateSessionGroup(Volatile.Read(ref _currentState), deviceId, effectiveIdSet))
            {
                UpdateSnapshotFast(state =>
                {
                    var updatedDevices = state.Devices.Select(d =>
                    {
                        if (!string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            return d;
                        }

                        var updatedSessions = d.Sessions.Select(s =>
                            IsExactGroupMatch(s, effectiveIdSet)
                                ? s with { IsMuted = isMuted, HasMixedMute = false, IsMuteAvailable = true }
                                : s).ToList();

                        return d with { Sessions = updatedSessions };
                    }).ToList();

                    return state with { Devices = updatedDevices };
                });

                return AudioCommandResult.Ok();
            }

            // Partial failure or group membership changed: re-read real state so a still-playing stream is never shown as muted
            RebuildAllDevicesAndPublish();

            if (failed == 0 && missing == 0 && succeeded == effectiveIdSet.Count &&
                effectiveIdSet.Count > idSet.Count)
            {
                return AudioCommandResult.Ok();
            }

            if (failed == 0 && missing == 0 && succeeded == idSet.Count)
            {
                return AudioCommandResult.Partial(0, "应用组成员已变化，已同步各流真实静音状态");
            }

            if (succeeded > 0)
            {
                return AudioCommandResult.Partial(lastErrorHr, $"应用组内仅 {succeeded}/{effectiveIdSet.Count} 个音频流静音生效");
            }

            return AudioCommandResult.Fail(lastErrorHr, $"设置应用静音失败 (0x{lastErrorHr:X8})");
        });
    }

    public Task<AudioCommandResult> RouteProcessesToDeviceAsync(
        IReadOnlyList<int> processIds,
        string? targetDeviceId,
        bool includeCommunications = true,
        IReadOnlyList<string>? expectedInstanceIds = null)
    {
        if (processIds == null || processIds.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定有效的目标进程"));
        }

        // F3: Count ALL distinct requested targets (including invalid PIDs <= 0) in the denominator
        var distinctRequestedPids = processIds.Distinct().ToList();
        var validPids = distinctRequestedPids.Where(p => p > 0).ToList();
        if (validPids.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定有效的目标进程"));
        }

        // F3: Require valid expectedInstanceIds to prevent blind PID routing / PID reuse attacks
        var expectedSet = expectedInstanceIds is { Count: > 0 }
            ? new HashSet<string>(expectedInstanceIds.Where(id => !string.IsNullOrWhiteSpace(id)), StringComparer.Ordinal)
            : null;
        if (expectedSet == null || expectedSet.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "缺少会话实例标识，拒绝执行应用路由"));
        }

        return EnqueueAsync(() =>
        {
            if (_policyConfigBridge == null || !_policyConfigBridge.IsSupported)
            {
                int initHr = _policyConfigBridge?.InitHResult ?? ENotImpl;
                return AudioCommandResult.Fail(initHr, $"当前系统不支持按应用音频路由 (0x{initHr:X8})");
            }

            if (!string.IsNullOrWhiteSpace(targetDeviceId) && !_trackedDevices.ContainsKey(targetDeviceId))
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(ErrorNotFoundHr, "目标输出设备已离线或不可用");
            }

            // F3 & F6: Guard against stale menus, PID reuse, unknown creation time, and multi-process sessions.
            var livePidCreationTimes = new Dictionary<int, long>();
            var disqualifiedPids = new HashSet<int>();
            foreach (var device in _trackedDevices.Values)
            {
                foreach (var (instId, session) in device.Sessions)
                {
                    if (!expectedSet.Contains(instId))
                    {
                        continue;
                    }

                    if (session.IsDisconnected || session.IsExpired || session.IsMultiProcessSession)
                    {
                        continue;
                    }

                    int stateHr = session.Control.GetState(out var sessionState);
                    if (stateHr != 0 || sessionState == AudioSessionState.Expired)
                    {
                        continue;
                    }

                    int pidHr = session.Control.GetProcessId(out uint livePid);
                    // F6: Multi-process sessions (AUDCLNT_S_NO_SINGLE_PROCESS) must never enter single-PID routing
                    if (pidHr == AudclntSNoSingleProcess)
                    {
                        session.IsMultiProcessSession = true;
                        continue;
                    }

                    if (pidHr < 0 || livePid == 0)
                    {
                        continue;
                    }

                    int pidInt = unchecked((int)livePid);
                    if (session.IsProcessIdentityCompromised)
                    {
                        disqualifiedPids.Add(pidInt);
                        continue;
                    }

                    long pinnedCreation = session.ProcessCreationTimeUtcTicks;
                    if (pinnedCreation == 0)
                    {
                        continue;
                    }

                    if (livePidCreationTimes.TryGetValue(pidInt, out long existingCreation) &&
                        existingCreation != pinnedCreation)
                    {
                        disqualifiedPids.Add(pidInt);
                        continue;
                    }

                    livePidCreationTimes[pidInt] = pinnedCreation;
                }
            }

            var verifiedTargets = new List<(int Pid, long ExpectedCreation)>(validPids.Count);
            foreach (int pid in validPids)
            {
                if (disqualifiedPids.Contains(pid) ||
                    !livePidCreationTimes.TryGetValue(pid, out long expectedCreation) ||
                    expectedCreation == 0)
                {
                    continue;
                }

                long currentCreation = GetCurrentProcessCreationTime(pid);
                if (currentCreation == 0 || currentCreation != expectedCreation)
                {
                    // Creation time unreadable or PID was recycled by a different process
                    continue;
                }

                verifiedTargets.Add((pid, expectedCreation));
            }

            if (verifiedTargets.Count == 0)
            {
                ScheduleDebouncedRefresh(50);
                return AudioCommandResult.Fail(ErrorNotFoundHr, "目标应用会话已退出、身份无法验证或进程已变更，未执行路由");
            }

            var roles = includeCommunications
                ? new[] { ERole.Console, ERole.Multimedia, ERole.Communications }
                : new[] { ERole.Console, ERole.Multimedia };

            int totalCalls = distinctRequestedPids.Count * roles.Length;
            int succeededCalls = 0;
            int lastErrorHr = verifiedTargets.Count < validPids.Count
                ? ErrorNotFoundHr
                : (validPids.Count < distinctRequestedPids.Count ? EInvalidArg : 0);

            foreach (var (processId, expectedCreation) in verifiedTargets)
            {
                uint pid = (uint)processId;
                if (_processCreationTimeProvider != null)
                {
                    foreach (var role in roles)
                    {
                        long liveCreation = _processCreationTimeProvider(processId);
                        if (liveCreation == 0 || liveCreation != expectedCreation)
                        {
                            lastErrorHr = ErrorNotFoundHr;
                            break;
                        }

                        int hr = _policyConfigBridge.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, role, targetDeviceId);
                        if (hr == 0)
                        {
                            succeededCalls++;
                        }
                        else
                        {
                            lastErrorHr = hr;
                        }
                    }
                }
                else
                {
                    // F3: Hold PROCESS_QUERY_LIMITED_INFORMATION handle across all role writes so the kernel
                    // cannot recycle this PID during the write window.
                    IntPtr processHandle = ProcessInfoResolver.TryOpenProcessQueryHandle(processId);
                    if (processHandle == IntPtr.Zero)
                    {
                        lastErrorHr = ErrorNotFoundHr;
                        continue;
                    }

                    try
                    {
                        foreach (var role in roles)
                        {
                            long liveCreation = ProcessInfoResolver.TryGetProcessCreationTimeFromHandle(processHandle);
                            if (liveCreation == 0 || liveCreation != expectedCreation)
                            {
                                lastErrorHr = ErrorNotFoundHr;
                                break;
                            }

                            int hr = _policyConfigBridge.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, role, targetDeviceId);
                            if (hr == 0)
                            {
                                succeededCalls++;
                            }
                            else
                            {
                                lastErrorHr = hr;
                            }
                        }
                    }
                    finally
                    {
                        ProcessInfoResolver.CloseProcessHandle(processHandle);
                    }
                }
            }

            // Give Windows Audio Policy a brief moment to migrate active sessions
            ScheduleDebouncedRefresh(120);

            if (succeededCalls == totalCalls)
            {
                return AudioCommandResult.Ok();
            }

            if (succeededCalls > 0)
            {
                return AudioCommandResult.Partial(lastErrorHr, $"应用路由仅部分生效 ({succeededCalls}/{totalCalls}, 0x{lastErrorHr:X8})");
            }

            return AudioCommandResult.Fail(lastErrorHr, $"应用路由失败 (0x{lastErrorHr:X8})");
        });
    }

    private long GetCurrentProcessCreationTime(int processId)
    {
        return _processCreationTimeProvider != null
            ? _processCreationTimeProvider(processId)
            : ProcessInfoResolver.TryGetProcessCreationTime(processId);
    }

    internal bool IsPeakTimerRunning
    {
        get
        {
            lock (_timerLock)
            {
                return _peakTimerRunning;
            }
        }
    }

    internal long PeakSampleTickCount => Interlocked.Read(ref _peakSampleTicks);

    public void SetPeakMeterTargets(AudioPeakMeterTargets? targets)
    {
        bool shouldPostClear;
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            bool wasRunning = _peakTimerRunning;
            _peakMeterTargets = targets;
            UpdatePeakTimerStateLocked();
            shouldPostClear = wasRunning && !_peakTimerRunning && _peakMeteringEnabled;
        }

        if (shouldPostClear)
        {
            PostSamplePeaks();
        }
    }

    public void SetPeakMeteringEnabled(bool enabled)
    {
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            _peakMeteringEnabled = enabled;
            if (!enabled)
            {
                // The flyout clears its bars on close, even if the next sample is identical.
                Interlocked.Exchange(ref _resetPeakHistory, 1);
            }

            UpdatePeakTimerStateLocked();
        }
    }

    private void UpdatePeakTimerStateLocked()
    {
        bool shouldRun = _peakMeteringEnabled && !(_peakMeterTargets is { IsEmpty: true });
        if (shouldRun)
        {
            if (!_peakTimerRunning)
            {
                _peakTimer ??= new Timer(_ => PostSamplePeaks(), null, Timeout.Infinite, Timeout.Infinite);
                _peakTimer.Change(0, PeakIntervalMs);
                _peakTimerRunning = true;
            }
        }
        else if (_peakTimerRunning)
        {
            _peakTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _peakTimerRunning = false;
        }
    }

    private void WorkerLoop(TaskCompletionSource readyTcs)
    {
        try
        {
            try
            {
                if (!_shutdownCts.IsCancellationRequested)
                {
                    InitializeComEngine();
                    if (_enumerator != null && !_shutdownCts.IsCancellationRequested)
                    {
                        RebuildAllDevicesAndPublish();
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_shutdownCts.IsCancellationRequested)
                {
                    PublishErrorState($"音频引擎初始化失败: {ex.Message}");
                    ScheduleReconnect();
                }
            }
            finally
            {
                readyTcs.TrySetResult();
            }

            var reader = _workQueue.Reader;
            try
            {
                while (!_shutdownCts.IsCancellationRequested)
                {
                    if (!reader.WaitToReadAsync(_shutdownCts.Token).AsTask().GetAwaiter().GetResult())
                    {
                        break;
                    }

                    while (reader.TryRead(out var item))
                    {
                        if (_shutdownCts.IsCancellationRequested)
                        {
                            item.Cancel?.Invoke();
                            continue;
                        }

                        try
                        {
                            item.Execute();
                        }
                        catch (COMException comEx) when (IsFatalAudioError(comEx.HResult))
                        {
                            TriggerRecovery($"音频服务连接中断 (0x{comEx.HResult:X8})");
                        }
                        catch
                        {
                            // Swallow transient per-item exceptions so the worker thread never dies
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
        }
        finally
        {
            readyTcs.TrySetResult();
            DrainAndCancelWorkQueue();
            TeardownComEngine();
            ReleaseShutdownCtsRef();
            _workerExitedTcs.TrySetResult();
        }
    }

    private void DrainAndCancelWorkQueue()
    {
        var reader = _workQueue.Reader;
        while (reader.TryRead(out var remaining))
        {
            try
            {
                remaining.Cancel?.Invoke();
            }
            catch
            {
                // Ignore
            }
        }
    }

    internal static bool IsExactGroupMatch(AudioSessionSnapshot session, HashSet<string> idSet)
    {
        if (session.GroupedInstanceIds.Count != idSet.Count)
        {
            return false;
        }

        for (int i = 0; i < session.GroupedInstanceIds.Count; i++)
        {
            if (!idSet.Contains(session.GroupedInstanceIds[i]))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool CanFastUpdateSessionGroup(AudioStateSnapshot state, string deviceId, HashSet<string> idSet)
    {
        var device = state.Devices.FirstOrDefault(d =>
            string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device == null)
        {
            return false;
        }

        int exactMatches = 0;
        foreach (var session in device.Sessions)
        {
            bool anyOverlap = idSet.Contains(session.InstanceId) || session.GroupedInstanceIds.Any(idSet.Contains);
            if (!anyOverlap)
            {
                continue;
            }

            if (!IsExactGroupMatch(session, idSet))
            {
                return false;
            }

            exactMatches++;
        }

        return exactMatches == 1;
    }

    private void InitializeComEngine()
    {
        TeardownComEngine();

        if (_enumeratorFactory != null)
        {
            _enumerator = _enumeratorFactory()
                ?? throw new InvalidOperationException("无法创建 MMDeviceEnumerator 实例");
        }
        else
        {
            var enumeratorType = Type.GetTypeFromCLSID(CoreAudioGuids.ClsidMMDeviceEnumerator)
                ?? throw new InvalidOperationException("无法获取 MMDeviceEnumerator CLSID");

            _enumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
                ?? throw new InvalidOperationException("无法创建 MMDeviceEnumerator 实例"));
        }

        TryCreatePolicyConfig();
        _policyConfigBridge = _injectedPolicyConfigBridge ?? new AudioPolicyConfigBridge();

        // F5: Only reset _reconnectAttempt when endpoint notification registration actually succeeds.
        if (TryRegisterEndpointNotifications(out int regHr))
        {
            Interlocked.Exchange(ref _reconnectAttempt, 0);
        }
        else if (IsFatalAudioError(regHr))
        {
            TriggerRecovery($"注册全局音频通知失败 (0x{regHr:X8})");
        }
        else
        {
            // Non-fatal failure: keep existing _enumerator working and retry registration with exponential backoff
            ScheduleReconnect();
        }
    }

    private bool TryRegisterEndpointNotifications(out int hr)
    {
        if (_enumerator == null)
        {
            hr = EFail;
            return false;
        }

        if (_notificationClient != null)
        {
            hr = 0;
            return true;
        }

        var client = new EndpointNotificationClient(this);
        try
        {
            hr = _enumerator.RegisterEndpointNotificationCallback(client);
            if (hr == 0)
            {
                _notificationClient = client;
                return true;
            }
        }
        catch (COMException comEx)
        {
            hr = comEx.HResult;
        }
        catch (Exception ex)
        {
            hr = ex.HResult != 0 ? ex.HResult : EFail;
        }

        _notificationClient = null;
        return false;
    }

    private void TryCreatePolicyConfig()
    {
        try
        {
            var policyType = Type.GetTypeFromCLSID(CoreAudioGuids.ClsidPolicyConfigClient);
            if (policyType != null)
            {
                object? raw = Activator.CreateInstance(policyType);
                if (raw is IPolicyConfig policyConfig)
                {
                    _policyConfig = policyConfig;
                }
                else
                {
                    if (raw != null)
                    {
                        ReleaseComObjectRaw(raw);
                    }
                    _policyConfig = null;
                }
            }
        }
        catch
        {
            _policyConfig = null;
        }
    }

    private void TeardownComEngine()
    {
        foreach (var device in _trackedDevices.Values)
        {
            device.Dispose();
        }
        _trackedDevices.Clear();
        RecalculateMutedGroupCount();
        _confirmedRemovedDeviceIds.Clear();

        if (_enumerator != null && _notificationClient != null)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(_notificationClient);
            }
            catch
            {
                // Ignore if AudioSrv is already down
            }
        }

        _notificationClient = null;
        ReleaseComObject(ref _enumerator);
        ReleaseComObject(ref _policyConfig);

        if (_policyConfigBridge != null && !ReferenceEquals(_policyConfigBridge, _injectedPolicyConfigBridge))
        {
            _policyConfigBridge.Dispose();
        }
        _policyConfigBridge = null;
    }

    internal void MarkDeviceRemovedOrInactive(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            long seq = Interlocked.Increment(ref _deviceEventSeq);
            _confirmedRemovedDeviceIds.AddOrUpdate(deviceId, seq, (_, existing) => Math.Max(existing, seq));
        }
    }

    internal void ClearDeviceRemovedMarker(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            _confirmedRemovedDeviceIds.TryRemove(deviceId, out _);
        }
    }

    private void RebuildAllDevicesAndPublish()
    {
        Interlocked.Exchange(ref _refreshQueued, 0);

        if (_enumerator == null)
        {
            InitializeComEngine();
        }

        if (_enumerator == null)
        {
            return;
        }

        // F7 / N5: Snapshot confirmed-removed IDs and monotonic event sequence numbers recorded prior to this enumeration
        var removedSnapshot = _confirmedRemovedDeviceIds.ToArray();

        string? defaultMultimediaId = GetDefaultDeviceId(ERole.Multimedia);
        string? defaultCommsId = GetDefaultDeviceId(ERole.Communications);

        int hr = _enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceState.Active, out var collection);
        if (hr != 0 || collection == null)
        {
            if (IsFatalAudioError(hr))
            {
                TriggerRecovery($"枚举音频设备失败 (0x{hr:X8})");
            }
            else
            {
                // N5: Consume explicit removal evidence even when EnumAudioEndpoints fails non-fatally
                ConsumeRemovedSnapshotOnEnumFailure(removedSnapshot, defaultMultimediaId, defaultCommsId);
                int retry = Interlocked.Increment(ref _enumerationRetryCount);
                Interlocked.Exchange(ref _hasPendingRetry, 1);
                ScheduleDebouncedRefresh(ComputeRetryDelayMs(retry, 250), preserveEarlier: true);
            }
            return;
        }
        Interlocked.Exchange(ref _enumerationRetryCount, 0);

        var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activePids = new HashSet<int>();
        var deviceSnapshots = new List<AudioDeviceSnapshot>();
        bool completeEnumeration = true;

        try
        {
            int countHr = collection.GetCount(out uint count);
            if (countHr != 0)
            {
                completeEnumeration = false;
                if (IsFatalAudioError(countHr))
                {
                    TriggerRecovery($"获取音频设备数量失败 (0x{countHr:X8})");
                    return;
                }
            }
            else
            {
                for (uint i = 0; i < count; i++)
                {
                    int itemHr = collection.Item(i, out var mmDevice);
                    if (itemHr != 0 || mmDevice == null)
                    {
                        completeEnumeration = false;
                        if (IsFatalAudioError(itemHr))
                        {
                            TriggerRecovery($"读取音频设备失败 (0x{itemHr:X8})");
                            return;
                        }
                        continue;
                    }

                    bool ownsMmDevice = true;
                    try
                    {
                        int idHr = mmDevice.GetId(out string deviceId);
                        if (idHr != 0 || string.IsNullOrWhiteSpace(deviceId))
                        {
                            completeEnumeration = false;
                            continue;
                        }

                        seenDeviceIds.Add(deviceId);

                        if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
                        {
                            long gen = Interlocked.Increment(ref _deviceGenerationCounter);
                            ownsMmDevice = false; // TrackedDevice.Create takes ownership of mmDevice (and disposes it on failure)
                            tracked = TrackedDevice.Create(deviceId, gen, mmDevice, this);
                            _trackedDevices[deviceId] = tracked;
                            if (!tracked.IsHealthy)
                            {
                                ScheduleDeviceRetry(deviceId, 500);
                            }
                        }
                        else if (!tracked.IsHealthy)
                        {
                            // F4: Repair faulted/missing interfaces in-place without destroying healthy Sessions
                            bool isDefault = string.Equals(deviceId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase);
                            if (IsFlyoutVisible || isDefault)
                            {
                                tracked.TryRepairFaultedInterfaces(mmDevice);
                            }
                            if (!tracked.IsHealthy)
                            {
                                ScheduleDeviceRetry(deviceId, 500);
                            }
                            else
                            {
                                ResetDeviceRetry(deviceId);
                            }
                        }
                        else
                        {
                            ResetDeviceRetry(deviceId);
                        }

                        var snapshot = tracked.BuildSnapshot(
                            isDefaultMultimedia: !string.IsNullOrWhiteSpace(defaultMultimediaId) &&
                                string.Equals(deviceId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase),
                            isDefaultCommunications: !string.IsNullOrWhiteSpace(defaultCommsId) &&
                                string.Equals(deviceId, defaultCommsId, StringComparison.OrdinalIgnoreCase),
                            _processResolver,
                            _policyConfigBridge,
                            activePids);

                        if (snapshot != null)
                        {
                            deviceSnapshots.Add(snapshot);
                        }
                    }
                    catch (COMException comEx) when (IsFatalAudioError(comEx.HResult))
                    {
                        TriggerRecovery($"读取音频端点状态中断 (0x{comEx.HResult:X8})");
                        return;
                    }
                    catch
                    {
                        completeEnumeration = false;
                    }
                    finally
                    {
                        if (ownsMmDevice)
                        {
                            ReleaseComObjectRaw(mmDevice);
                        }
                    }
                }
            }
        }
        finally
        {
            ReleaseComObjectRaw(collection);
        }

        // F7 / N5 / M1: Consume explicit device removal / inactive evidence atomically BEFORE evicting,
        // iterating ONLY removedSnapshot captured before enumeration so newer seq2 events wait for the next pass.
        foreach (var kv in removedSnapshot)
        {
            if (!seenDeviceIds.Contains(kv.Key))
            {
                if (_confirmedRemovedDeviceIds.TryRemove(kv))
                {
                    if (_trackedDevices.Remove(kv.Key, out var old))
                    {
                        old.Dispose();
                    }
                }
            }
        }

        RecalculateMutedGroupCount();

        // N5: Clear stale pre-enumeration removal markers for devices observed Active now ONLY if seq matches snapshotSeq
        foreach (var kv in removedSnapshot)
        {
            if (seenDeviceIds.Contains(kv.Key))
            {
                _confirmedRemovedDeviceIds.TryRemove(kv);
            }
        }

        if (!_confirmedRemovedDeviceIds.IsEmpty)
        {
            Interlocked.Exchange(ref _hasPendingRetry, 1);
            ScheduleDebouncedRefresh(DebounceMs, preserveEarlier: true);
        }

        // M02 / R3 / F7: Only prune unseen devices without explicit removal evidence when enumeration was complete.
        // If incomplete, merge last known snapshots for unread tracked devices AND recompute default flags.
        if (completeEnumeration)
        {
            var removedIds = _trackedDevices.Keys.Where(id => !seenDeviceIds.Contains(id)).ToList();
            foreach (var removedId in removedIds)
            {
                if (_trackedDevices.Remove(removedId, out var old))
                {
                    old.Dispose();
                }
            }

            RecalculateMutedGroupCount();

            _processResolver.Prune(activePids);
        }
        else
        {
            int retry = Interlocked.Increment(ref _enumerationRetryCount);
            Interlocked.Exchange(ref _hasPendingRetry, 1);
            ScheduleDebouncedRefresh(ComputeRetryDelayMs(retry, 250), preserveEarlier: true);
            var previousState = Volatile.Read(ref _currentState);
            var capturedIds = new HashSet<string>(deviceSnapshots.Select(d => d.DeviceId), StringComparer.OrdinalIgnoreCase);
            foreach (var prevDevice in previousState.Devices)
            {
                if (_trackedDevices.ContainsKey(prevDevice.DeviceId) && !capturedIds.Contains(prevDevice.DeviceId))
                {
                    // F7: Recompute default flags from this pass's confirmed default IDs to prevent dual defaults
                    var carriedOver = prevDevice with
                    {
                        IsDefaultMultimedia = !string.IsNullOrWhiteSpace(defaultMultimediaId) &&
                            string.Equals(prevDevice.DeviceId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase),
                        IsDefaultCommunications = !string.IsNullOrWhiteSpace(defaultCommsId) &&
                            string.Equals(prevDevice.DeviceId, defaultCommsId, StringComparison.OrdinalIgnoreCase)
                    };
                    deviceSnapshots.Add(carriedOver);
                    capturedIds.Add(prevDevice.DeviceId);
                }
            }

            if (deviceSnapshots.Count == 0 && _trackedDevices.Count > 0)
            {
                return;
            }
        }

        SortDeviceSnapshots(deviceSnapshots);

        var nextState = new AudioStateSnapshot(
            Version: Interlocked.Increment(ref _snapshotVersion),
            Timestamp: DateTimeOffset.UtcNow,
            IsConnected: true,
            ErrorMessage: null,
            DefaultMultimediaDeviceId: defaultMultimediaId,
            DefaultCommunicationsDeviceId: defaultCommsId,
            Devices: deviceSnapshots,
            IsPerAppRoutingSupported: _policyConfigBridge?.IsSupported ?? false,
            PerAppRoutingInitHResult: _policyConfigBridge?.InitHResult ?? ENotImpl);

        PublishState(nextState);
    }

    private void ConsumeRemovedSnapshotOnEnumFailure(
        KeyValuePair<string, long>[] removedSnapshot,
        string? defaultMultimediaId,
        string? defaultCommsId)
    {
        if (removedSnapshot.Length == 0)
        {
            return;
        }

        var evictedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool removedAnyTracked = false;

        foreach (var kv in removedSnapshot)
        {
            // M1 / N5: Atomically consume ONLY the exact (deviceId, seq) captured in removedSnapshot BEFORE evicting.
            // If cleared by concurrent OnDeviceAdded/Active or superseded by a newer removal seq, skip and let
            // the next refresh handle any newer evidence.
            if (!_confirmedRemovedDeviceIds.TryRemove(kv))
            {
                continue;
            }

            evictedIds.Add(kv.Key);
            if (_trackedDevices.Remove(kv.Key, out var old))
            {
                old.Dispose();
                removedAnyTracked = true;
            }
        }

        RecalculateMutedGroupCount();

        if (evictedIds.Count == 0)
        {
            return;
        }

        var previousState = Volatile.Read(ref _currentState);
        string? effectiveDefaultMultimedia =
            !string.IsNullOrWhiteSpace(defaultMultimediaId) && !evictedIds.Contains(defaultMultimediaId)
                ? defaultMultimediaId
                : (!string.IsNullOrWhiteSpace(previousState.DefaultMultimediaDeviceId) &&
                   !evictedIds.Contains(previousState.DefaultMultimediaDeviceId)
                    ? previousState.DefaultMultimediaDeviceId
                    : null);

        string? effectiveDefaultComms =
            !string.IsNullOrWhiteSpace(defaultCommsId) && !evictedIds.Contains(defaultCommsId)
                ? defaultCommsId
                : (!string.IsNullOrWhiteSpace(previousState.DefaultCommunicationsDeviceId) &&
                   !evictedIds.Contains(previousState.DefaultCommunicationsDeviceId)
                    ? previousState.DefaultCommunicationsDeviceId
                    : null);

        var remainingDevices = new List<AudioDeviceSnapshot>(previousState.Devices.Count);
        bool removedAnyFromSnapshot = false;
        foreach (var prevDevice in previousState.Devices)
        {
            if (evictedIds.Contains(prevDevice.DeviceId))
            {
                removedAnyFromSnapshot = true;
                continue;
            }

            remainingDevices.Add(prevDevice with
            {
                IsDefaultMultimedia = !string.IsNullOrWhiteSpace(effectiveDefaultMultimedia) &&
                    string.Equals(prevDevice.DeviceId, effectiveDefaultMultimedia, StringComparison.OrdinalIgnoreCase),
                IsDefaultCommunications = !string.IsNullOrWhiteSpace(effectiveDefaultComms) &&
                    string.Equals(prevDevice.DeviceId, effectiveDefaultComms, StringComparison.OrdinalIgnoreCase)
            });
        }

        if (!removedAnyTracked && !removedAnyFromSnapshot)
        {
            return;
        }

        SortDeviceSnapshots(remainingDevices);

        var nextState = previousState with
        {
            Version = Interlocked.Increment(ref _snapshotVersion),
            Timestamp = DateTimeOffset.UtcNow,
            DefaultMultimediaDeviceId = effectiveDefaultMultimedia,
            DefaultCommunicationsDeviceId = effectiveDefaultComms,
            Devices = remainingDevices
        };

        PublishState(nextState);
    }

    private static void SortDeviceSnapshots(List<AudioDeviceSnapshot> deviceSnapshots)
    {
        // Sort: Default multimedia first, then default comms, then alphabetical
        deviceSnapshots.Sort((a, b) =>
        {
            if (a.IsDefaultMultimedia != b.IsDefaultMultimedia)
            {
                return a.IsDefaultMultimedia ? -1 : 1;
            }
            if (a.IsDefaultCommunications != b.IsDefaultCommunications)
            {
                return a.IsDefaultCommunications ? -1 : 1;
            }
            return string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.CurrentCultureIgnoreCase);
        });
    }

    private bool TryResolveSessionGroupKey(
        IAudioSessionControl2 control2,
        string? knownInstanceId,
        out string groupKey)
    {
        groupKey = string.Empty;

        bool isSystemSounds = control2.IsSystemSoundsSession() == 0;
        int pidHr = control2.GetProcessId(out uint pid);
        if (!isSystemSounds && pidHr < 0)
        {
            return false;
        }

        int processId = pidHr < 0 ? 0 : unchecked((int)pid);
        if (string.IsNullOrWhiteSpace(knownInstanceId) &&
            control2.GetSessionInstanceIdentifier(out string resolvedInstanceId) == 0)
        {
            knownInstanceId = resolvedInstanceId;
        }

        if (string.IsNullOrWhiteSpace(knownInstanceId) || control2.GetGroupingParam(out Guid groupingParam) != 0)
        {
            return false;
        }

        var processInfo = _processResolver.Resolve(processId, null, isSystemSounds);
        groupKey = SessionGroupingHelper.ComputeGroupKey(
            isSystemSounds,
            processInfo.PackageFamilyName,
            processInfo.ExecutablePath,
            processId,
            groupingParam,
            knownInstanceId);
        return true;
    }

    private static void EnsureSessionMutedForGroup(TrackedDevice tracked, TrackedSession session, string groupKey)
    {
        if (!tracked.IsGroupMuted(groupKey) || session.SimpleVolume == null)
        {
            return;
        }

        int muteHr = session.SimpleVolume.GetMute(out bool alreadyMuted);
        if (muteHr == 0 && !alreadyMuted)
        {
            Guid ctx = CoreAudioGuids.EventContext;
            muteHr = session.SimpleVolume.SetMute(true, ref ctx);
        }

        if (muteHr == 0)
        {
            session.IsMuted = true;
        }
    }

    internal void HandleExternalSessionUnmute(string deviceId, string instanceId)
    {
        if (_disposed || Volatile.Read(ref _mutedGroupCount) == 0)
        {
            return;
        }

        var workItem = new WorkItem(
            Execute: () =>
            {
                if (_disposed || !_trackedDevices.TryGetValue(deviceId, out var tracked))
                {
                    return;
                }

                tracked.ClearMutedGroupForSession(instanceId);
                RecalculateMutedGroupCount();
            },
            Cancel: null);

        if (!_workQueue.Writer.TryWrite(workItem))
        {
            return;
        }
    }

    internal void HandleSessionCreatedCallback(string deviceId, long deviceGeneration, IAudioSessionControl newSession)
    {
        if (_disposed)
        {
            ReleaseComObjectRaw(newSession);
            return;
        }

        if (!IsFlyoutVisible && Volatile.Read(ref _mutedGroupCount) == 0)
        {
            MarkHiddenDirty();
            EnqueueComRelease(newSession);
            return;
        }

        if (!IsFlyoutVisible)
        {
            bool writtenWhileHidden = _workQueue.Writer.TryWrite(new WorkItem(
                Execute: () =>
                {
                    try
                    {
                        MarkHiddenDirty();
                        if (!_trackedDevices.TryGetValue(deviceId, out var tracked) ||
                            tracked.Generation != deviceGeneration ||
                            !tracked.HasMutedGroups ||
                            newSession is not IAudioSessionControl2 control2 ||
                            !TryResolveSessionGroupKey(control2, null, out string groupKey) ||
                            !tracked.IsGroupMuted(groupKey) ||
                            newSession is not ISimpleAudioVolume simpleVol)
                        {
                            return;
                        }

                        int hr = simpleVol.GetMute(out bool alreadyMuted);
                        if (hr == 0 && alreadyMuted)
                        {
                            return;
                        }

                        Guid ctx = CoreAudioGuids.EventContext;
                        simpleVol.SetMute(true, ref ctx);
                    }
                    finally
                    {
                        ReleaseComObjectRaw(newSession);
                    }
                },
                Cancel: () => ReleaseComObjectRaw(newSession)));

            if (!writtenWhileHidden)
            {
                ReleaseComObjectRaw(newSession);
            }

            return;
        }

        // H05: Transfer ownership of the COM session reference to the worker thread instead of releasing early
        bool written = _workQueue.Writer.TryWrite(new WorkItem(
            Execute: () =>
            {
                bool consumed = false;
                try
                {
                    if (_trackedDevices.TryGetValue(deviceId, out var tracked) &&
                        tracked.Generation == deviceGeneration &&
                        newSession is IAudioSessionControl2 control2)
                    {
                        if (control2.GetSessionInstanceIdentifier(out string instanceId) == 0 &&
                            !string.IsNullOrWhiteSpace(instanceId))
                        {
                            if (tracked.Sessions.TryGetValue(instanceId, out var existing))
                            {
                                existing.IsNotificationCreated = true;
                                if (TryResolveSessionGroupKey(control2, instanceId, out string existingGroupKey))
                                {
                                    tracked.SetSessionGroupKey(instanceId, existingGroupKey);
                                    EnsureSessionMutedForGroup(tracked, existing, existingGroupKey);
                                }
                            }
                            else
                            {
                                var created = new TrackedSession(
                                    control2,
                                    this,
                                    deviceId,
                                    instanceId,
                                    isNotificationCreated: true);
                                tracked.Sessions[instanceId] = created;
                                if (TryResolveSessionGroupKey(control2, instanceId, out string groupKey))
                                {
                                    tracked.SetSessionGroupKey(instanceId, groupKey);
                                    EnsureSessionMutedForGroup(tracked, created, groupKey);
                                }
                                consumed = true;
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore malformed session
                }
                finally
                {
                    if (!consumed)
                    {
                        ReleaseComObjectRaw(newSession);
                    }
                }

                ScheduleDebouncedRefresh(60);
            },
            Cancel: () => ReleaseComObjectRaw(newSession)));

        if (!written)
        {
            ReleaseComObjectRaw(newSession);
        }
    }

    private void EnqueueComRelease(object comObject)
    {
        var release = new WorkItem(
            Execute: () => ReleaseComObjectRaw(comObject),
            Cancel: () => ReleaseComObjectRaw(comObject));
        if (!_workQueue.Writer.TryWrite(release))
        {
            ReleaseComObjectRaw(comObject);
        }
    }

    private string? GetDefaultDeviceId(ERole role)
    {
        if (_enumerator == null)
        {
            return null;
        }

        int hr = _enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, role, out var device);
        if (hr != 0 || device == null)
        {
            return null;
        }

        try
        {
            return device.GetId(out string id) == 0 ? id : null;
        }
        finally
        {
            ReleaseComObjectRaw(device);
        }
    }

    private void SamplePeaksOnWorker()
    {
        Interlocked.Exchange(ref _peakSampleQueued, 0);
        Interlocked.Increment(ref _peakSampleTicks);

        if (_disposed || !_peakMeteringEnabled)
        {
            return;
        }

        if (Interlocked.Exchange(ref _resetPeakHistory, 0) != 0)
        {
            _lastPeaks = EmptyPeaks;
        }

        var targets = _peakMeterTargets;
        if (targets is { IsEmpty: true } || _trackedDevices.Count == 0)
        {
            if (!ReferenceEquals(_lastPeaks, EmptyPeaks))
            {
                _lastPeaks = EmptyPeaks;
                RaiseEventSafe(PeaksUpdated, EmptyPeaks, nameof(PeaksUpdated));
            }
            return;
        }

        _devicePeaks.Clear();
        _sessionPeaks.Clear();
        if (targets == null)
        {
            foreach (var (deviceId, device) in _trackedDevices)
            {
                SamplePeak(device.MeterInfo, deviceId, _devicePeaks);
                foreach (var (instanceId, session) in device.Sessions)
                {
                    SamplePeak(session.MeterInfo, instanceId, _sessionPeaks);
                }
            }
        }
        else
        {
            foreach (var deviceId in targets.DeviceIds)
            {
                if (_trackedDevices.TryGetValue(deviceId, out var device))
                {
                    SamplePeak(device.MeterInfo, device.DeviceId, _devicePeaks);
                }
            }
            foreach (var (deviceId, instanceIds) in targets.SessionIdsByDevice)
            {
                if (!_trackedDevices.TryGetValue(deviceId, out var device))
                {
                    continue;
                }
                foreach (var instanceId in instanceIds)
                {
                    // A visible group can also contain silent or inactive streams.
                    if (device.Sessions.TryGetValue(instanceId, out var session) && session.IsActive && !session.IsMuted)
                    {
                        SamplePeak(session.MeterInfo, instanceId, _sessionPeaks);
                    }
                }
            }
        }

        if (_disposed || !_peakMeteringEnabled)
        {
            return;
        }

        var devices = CapturePeaks(_devicePeaks, _lastPeaks.DevicePeaks);
        var sessions = CapturePeaks(_sessionPeaks, _lastPeaks.SessionPeaks);
        if (ReferenceEquals(devices, _lastPeaks.DevicePeaks) && ReferenceEquals(sessions, _lastPeaks.SessionPeaks))
        {
            return;
        }

        _lastPeaks = devices.Count == 0 && sessions.Count == 0
            ? EmptyPeaks
            : new AudioPeakSnapshot(devices, sessions);
        RaiseEventSafe(PeaksUpdated, _lastPeaks, nameof(PeaksUpdated));
    }

    private static void SamplePeak(IAudioMeterInformation? meter, string id, Dictionary<string, float> peaks)
    {
        try
        {
            if (meter != null && meter.GetPeakValue(out float value) == 0)
            {
                float peak = SanitizeScalar(value);
                if (peak >= 0.001f)
                {
                    peaks[id] = peak;
                }
            }
        }
        catch
        {
            // A transient meter failure only silences this row.
        }
    }

    private static bool PeakMapsEqual(Dictionary<string, float> current, IReadOnlyDictionary<string, float> previous)
    {
        if (current.Count != previous.Count)
        {
            return false;
        }
        foreach (var (id, peak) in current)
        {
            if (!previous.TryGetValue(id, out float value) || MathF.Abs(value - peak) >= PeakChangeEpsilon)
            {
                return false;
            }
        }
        return true;
    }

    private static IReadOnlyDictionary<string, float> CapturePeaks(
        Dictionary<string, float> peaks, IReadOnlyDictionary<string, float> previous)
    {
        if (PeakMapsEqual(peaks, previous))
        {
            return previous;
        }
        return peaks.Count == 0 ? FrozenDictionary<string, float>.Empty
            : new Dictionary<string, float>(peaks, peaks.Comparer);
    }

    internal void ScheduleDebouncedRefresh(int delayMs = DebounceMs, bool preserveEarlier = false)
    {
        if (_disposed)
        {
            return;
        }

        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            long now = Environment.TickCount64;
            long targetDue = now + delayMs;
            if (preserveEarlier && _debounceDueTick > now && _debounceDueTick <= targetDue)
            {
                return;
            }

            _debounceTimer ??= new Timer(_ =>
            {
                lock (_timerLock)
                {
                    _debounceDueTick = 0;
                }

                if (!_disposed && Interlocked.Exchange(ref _refreshQueued, 1) == 0)
                {
                    if (!_workQueue.Writer.TryWrite(new WorkItem(RebuildAllDevicesAndPublish, () => Interlocked.Exchange(ref _refreshQueued, 0))))
                    {
                        Interlocked.Exchange(ref _refreshQueued, 0);
                    }
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            _debounceDueTick = targetDue;
            _debounceTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    private void PostSamplePeaks()
    {
        if (_disposed || !_peakMeteringEnabled)
        {
            return;
        }

        // M01: At most one peak sampling item in flight in the worker queue
        if (Interlocked.Exchange(ref _peakSampleQueued, 1) != 0)
        {
            return;
        }

        if (!_workQueue.Writer.TryWrite(_samplePeaksWorkItem))
        {
            Interlocked.Exchange(ref _peakSampleQueued, 0);
        }
    }

    private void TriggerRecovery(string reason)
    {
        TeardownComEngine();
        PublishErrorState(reason);
        ScheduleReconnect();
    }

    private static int ComputeReconnectDelayMs(int attempt)
    {
        return ComputeRetryDelayMs(attempt, BaseReconnectDelayMs, MaxReconnectDelayMs);
    }

    private void ScheduleReconnect()
    {
        int delayMs;
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            int attempt = Interlocked.Increment(ref _reconnectAttempt);
            delayMs = ComputeReconnectDelayMs(attempt);

            _reconnectTimer ??= new Timer(_ =>
            {
                if (!_disposed)
                {
                    _workQueue.Writer.TryWrite(new WorkItem(
                        Execute: ExecuteReconnectOrNotificationRetry,
                        Cancel: null));
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            _reconnectTimer.Change(delayMs, Timeout.Infinite);
        }

        _onReconnectScheduled?.Invoke(delayMs);
    }

    private void ExecuteReconnectOrNotificationRetry()
    {
        // F5: Prefer lightweight notification re-registration on existing _enumerator without tearing down devices/sessions
        if (_enumerator != null && _notificationClient == null)
        {
            if (TryRegisterEndpointNotifications(out int regHr))
            {
                Interlocked.Exchange(ref _reconnectAttempt, 0);
                RebuildAllDevicesAndPublish();
                return;
            }

            if (IsFatalAudioError(regHr))
            {
                TriggerRecovery($"全局音频通知注册中断 (0x{regHr:X8})");
            }
            else
            {
                ScheduleReconnect();
            }

            return;
        }

        if (_enumerator != null)
        {
            Interlocked.Exchange(ref _reconnectAttempt, 0);
            return;
        }

        try
        {
            InitializeComEngine();
            if (_enumerator != null)
            {
                RebuildAllDevicesAndPublish();
            }
        }
        catch (Exception ex)
        {
            PublishErrorState($"正在重连音频服务... ({ex.Message})");
            ScheduleReconnect();
        }
    }

    private void PublishErrorState(string message)
    {
        var errorState = new AudioStateSnapshot(
            Version: Interlocked.Increment(ref _snapshotVersion),
            Timestamp: DateTimeOffset.UtcNow,
            IsConnected: false,
            ErrorMessage: message,
            DefaultMultimediaDeviceId: null,
            DefaultCommunicationsDeviceId: null,
            Devices: Array.Empty<AudioDeviceSnapshot>(),
            IsPerAppRoutingSupported: false,
            PerAppRoutingInitHResult: _policyConfigBridge?.InitHResult ?? ENotImpl);

        PublishState(errorState);
    }

    private void UpdateSnapshotFast(Func<AudioStateSnapshot, AudioStateSnapshot> updater)
    {
        var current = Volatile.Read(ref _currentState);
        var updated = updater(current) with
        {
            Version = Interlocked.Increment(ref _snapshotVersion),
            Timestamp = DateTimeOffset.UtcNow
        };
        PublishState(updated);
    }

    private void PublishState(AudioStateSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _currentState, snapshot);
        RaiseEventSafe(StateChanged, snapshot, nameof(StateChanged));
    }

    private void RaiseEventSafe<T>(EventHandler<T>? handler, T payload, string eventName)
    {
        if (handler == null || _disposed)
        {
            return;
        }

        foreach (var subscriber in Delegate.EnumerateInvocationList(handler))
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                subscriber(this, payload);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AudioEngine] {eventName} subscriber threw exception: {ex}");
            }
        }
    }

    internal static float SanitizeScalar(float value)
    {
        return float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
    }

    private Task<AudioCommandResult> EnqueueAsync(Func<AudioCommandResult> action)
    {
        if (_disposed)
        {
            return Task.FromResult(AudioCommandResult.Fail(EFail, "音频引擎已关闭"));
        }

        var tcs = new TaskCompletionSource<AudioCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool written = _workQueue.Writer.TryWrite(new WorkItem(
            Execute: () =>
            {
                try
                {
                    var result = action();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetResult(AudioCommandResult.Fail(ex.HResult != 0 ? ex.HResult : EFail, ex.Message));
                }
            },
            Cancel: () => tcs.TrySetCanceled()));

        if (!written)
        {
            tcs.TrySetCanceled();
        }

        return tcs.Task;
    }

    private static bool IsFatalAudioError(int hr)
    {
        return unchecked((uint)hr) is
            0x88890004 or // AUDCLNT_E_DEVICE_INVALIDATED
            0x88890017 or // AUDCLNT_E_SERVICE_NOT_RUNNING
            0x80010108 or // RPC_E_DISCONNECTED
            0x800706BA or // RPC_S_SERVER_UNAVAILABLE
            0x800706BE;   // RPC_S_CALL_FAILED
    }

    internal static bool IsDefiniteSessionTerminationError(int hr)
    {
        return unchecked((uint)hr) is
            0x88890004 or // AUDCLNT_E_DEVICE_INVALIDATED
            0x88890017 or // AUDCLNT_E_SERVICE_NOT_RUNNING
            0x88890026 or // AUDCLNT_E_RESOURCES_INVALIDATED
            0x80070006 or // E_HANDLE
            0x80010108 or // RPC_E_DISCONNECTED
            0x800706BA or // RPC_S_SERVER_UNAVAILABLE
            0x800706BE or // RPC_S_CALL_FAILED
            0x800401FD or // CO_E_OBJNOTCONNECTED
            0x80070490;   // HRESULT_FROM_WIN32(ERROR_NOT_FOUND)
    }

    private void ReleaseComObject<T>(ref T? obj) where T : class
    {
        if (obj != null)
        {
            ReleaseComObjectRaw(obj);
            obj = null;
        }
    }

    private void ReleaseComObjectRaw(object? obj)
    {
        if (obj == null)
        {
            return;
        }

        try
        {
            Volatile.Read(ref _onReleaseComObject)?.Invoke(obj);
        }
        catch
        {
            // Ignore observer errors
        }

        try
        {
            if (Marshal.IsComObject(obj))
            {
                Marshal.ReleaseComObject(obj);
            }
        }
        catch
        {
            // Ignore
        }
    }

    private void ReleaseShutdownCtsRef()
    {
        if (Interlocked.Decrement(ref _shutdownCtsRefCount) == 0)
        {
            _shutdownCts.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_lifecycleLock)
        {
            if (_disposeTask != null)
            {
                disposeTask = _disposeTask;
            }
            else
            {
                _disposed = true;
                _peakMeteringEnabled = false;
                bool workerWasStarted = _workerStarted;
                _disposeTask = DisposeCoreAsync(workerWasStarted);
                disposeTask = _disposeTask;
            }
        }

        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync(bool workerWasStarted)
    {
        lock (_timerLock)
        {
            _debounceDueTick = 0;
            _debounceTimer?.Dispose();
            _peakTimer?.Dispose();
            _reconnectTimer?.Dispose();
            _debounceTimer = null;
            _peakTimer = null;
            _peakTimerRunning = false;
            _reconnectTimer = null;
        }

        _workQueue.Writer.TryComplete();
        try
        {
            _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Defensive guard; ref-counted ownership ensures CTS stays alive until ReleaseShutdownCtsRef
        }

        if (!workerWasStarted)
        {
            // R6: Commands enqueued before StartAsync must still be settled on DisposeAsync
            DrainAndCancelWorkQueue();
            _workerExitedTcs.TrySetResult();
        }
        else
        {
            await Task.WhenAny(_workerExitedTcs.Task, Task.Delay(TimeSpan.FromSeconds(2.5))).ConfigureAwait(false);
        }

        // F10: Ref-counted unique owner disposal — disposes now if worker exited (or never started),
        // otherwise WorkerLoop's finally block becomes the unique owner and disposes upon exit.
        ReleaseShutdownCtsRef();
    }

    // -------------------------------------------------------------------------
    // Internal COM Callback & Device/Session Trackers
    // -------------------------------------------------------------------------

    private sealed class EndpointNotificationClient(AudioEngine engine) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, DeviceState dwNewState)
        {
            if (dwNewState == DeviceState.Active)
            {
                engine.ClearDeviceRemovedMarker(pwstrDeviceId);
                engine.ResetDeviceRetry(pwstrDeviceId);
            }
            else
            {
                engine.MarkDeviceRemovedOrInactive(pwstrDeviceId);
                engine.ResetDeviceRetry(pwstrDeviceId);
            }

            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            engine.ClearDeviceRemovedMarker(pwstrDeviceId);
            engine.ResetDeviceRetry(pwstrDeviceId);
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            engine.MarkDeviceRemovedOrInactive(pwstrDeviceId);
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            if (flow == EDataFlow.Render)
            {
                engine.ResetRetryCounters();
                engine.ScheduleDebouncedRefresh(30);
            }
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            // L03: Match exact PROPERTYKEY (FmtId + Pid) for tracked device metadata
            if (CoreAudioGuids.IsTrackedDeviceProperty(key))
            {
                engine.ScheduleDebouncedRefresh(120);
            }
            return 0;
        }
    }

    private sealed class EndpointVolumeCallback(AudioEngine engine, string deviceId) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr pNotifyData)
        {
            // M01: First 16 bytes of AUDIO_VOLUME_NOTIFICATION_DATA is guidEventContext.
            // Ignore self-originated volume/mute writes so slider dragging doesn't trigger full re-enumeration.
            if (pNotifyData != IntPtr.Zero)
            {
                try
                {
                    Guid ctx = Marshal.PtrToStructure<Guid>(pNotifyData);
                    if (ctx == CoreAudioGuids.EventContext)
                    {
                        return 0;
                    }
                }
                catch
                {
                    // Fall through to refresh
                }
            }

            if (!engine.IsFlyoutVisible && !engine.IsDefaultMultimediaDevice(deviceId))
            {
                engine.MarkHiddenDirty();
            }
            else
            {
                engine.ScheduleDebouncedRefresh(25);
            }
            return 0;
        }
    }

    private sealed class SessionManagerNotification(AudioEngine engine, string deviceId, long deviceGeneration) : IAudioSessionNotification
    {
        public int OnSessionCreated(IAudioSessionControl newSession)
        {
            if (newSession != null)
            {
                engine.HandleSessionCreatedCallback(deviceId, deviceGeneration, newSession);
            }
            else
            {
                if (!engine.IsFlyoutVisible)
                {
                    engine.MarkHiddenDirty();
                }
                else
                {
                    engine.ScheduleDebouncedRefresh(60);
                }
            }
            return 0;
        }
    }

    private sealed class SessionEventsCallback(
        AudioEngine engine,
        Action? onDisconnected = null,
        Action? onExpired = null,
        Action? onExternalUnmute = null) : IAudioSessionEvents
    {
        private void MarkOrRefresh(int delayMs)
        {
            if (!engine.IsFlyoutVisible)
            {
                engine.MarkHiddenDirty();
            }
            else
            {
                engine.ScheduleDebouncedRefresh(delayMs);
            }
        }

        public int OnDisplayNameChanged(string newDisplayName, IntPtr eventContext)
        {
            MarkOrRefresh(DebounceMs);
            return 0;
        }

        public int OnIconPathChanged(string newIconPath, IntPtr eventContext)
        {
            MarkOrRefresh(DebounceMs);
            return 0;
        }

        public int OnSimpleVolumeChanged(float newVolume, bool newMute, IntPtr eventContext)
        {
            bool isSelfContext = eventContext != IntPtr.Zero &&
                Marshal.PtrToStructure<Guid>(eventContext) == CoreAudioGuids.EventContext;
            if (!isSelfContext)
            {
                if (!newMute)
                {
                    onExternalUnmute?.Invoke();
                }

                MarkOrRefresh(30);
            }
            return 0;
        }

        public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, IntPtr eventContext) => 0;

        public int OnGroupingParamChanged(ref Guid newGroupingParam, IntPtr eventContext)
        {
            MarkOrRefresh(DebounceMs);
            return 0;
        }

        public int OnStateChanged(AudioSessionState newState)
        {
            if (newState == AudioSessionState.Expired)
            {
                onExpired?.Invoke();
            }

            MarkOrRefresh(60);
            return 0;
        }

        public int OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
        {
            onDisconnected?.Invoke();
            MarkOrRefresh(60);
            return 0;
        }
    }

    private sealed class TrackedSession : IDisposable
    {
        private readonly AudioEngine _engine;

        public IAudioSessionControl2 Control { get; }
        public ISimpleAudioVolume? SimpleVolume { get; }
        public IAudioMeterInformation? MeterInfo { get; }
        public bool IsActive { get; set; }
        private volatile bool _isMuted;
        public bool IsMuted
        {
            get => _isMuted;
            set => _isMuted = value;
        }
        public bool IsNotificationCreated { get; set; }
        public bool NeedsStatePolling { get; }
        public volatile bool IsDisconnected;
        public volatile bool IsExpired;
        public volatile bool ExternalUnmuteObserved;
        public int ConsecutiveStateReadFailures { get; set; }
        public bool IsMultiProcessSession { get; set; }

        private long _pinnedProcessCreationTimeUtcTicks;
        public long ProcessCreationTimeUtcTicks => _pinnedProcessCreationTimeUtcTicks;
        public bool IsProcessIdentityCompromised { get; private set; }

        private SessionEventsCallback? _events;

        public TrackedSession(
            IAudioSessionControl2 control,
            AudioEngine engine,
            string deviceId,
            string instanceId,
            bool isNotificationCreated = false)
        {
            _engine = engine;
            Control = control;
            SimpleVolume = control as ISimpleAudioVolume;
            MeterInfo = control as IAudioMeterInformation;
            IsNotificationCreated = isNotificationCreated;
            _events = new SessionEventsCallback(
                engine,
                onDisconnected: () => IsDisconnected = true,
                onExpired: () => IsExpired = true,
                onExternalUnmute: () =>
                {
                    if (!IsMuted)
                    {
                        return;
                    }

                    ExternalUnmuteObserved = true;
                    engine.HandleExternalSessionUnmute(deviceId, instanceId);
                });
            try
            {
                if (control.RegisterAudioSessionNotification(_events) != 0)
                {
                    _events = null;
                    NeedsStatePolling = true;
                }
            }
            catch
            {
                _events = null;
                NeedsStatePolling = true;
            }
        }

        public void RecordObservedProcessCreationTime(long creationTimeTicks)
        {
            if (creationTimeTicks == 0)
            {
                return;
            }

            if (_pinnedProcessCreationTimeUtcTicks == 0)
            {
                // F3: Pin the first reliably observed non-zero creation time
                _pinnedProcessCreationTimeUtcTicks = creationTimeTicks;
            }
            else if (_pinnedProcessCreationTimeUtcTicks != creationTimeTicks)
            {
                // F3: Subsequent refresh saw a different process creation time -> identity compromised
                IsProcessIdentityCompromised = true;
            }
        }

        public void Dispose()
        {
            if (_events != null)
            {
                try
                {
                    Control.UnregisterAudioSessionNotification(_events);
                }
                catch
                {
                    // Ignore
                }
                _events = null;
            }

            _engine.ReleaseComObjectRaw(Control);
        }
    }

    private sealed class TrackedDevice : IDisposable
    {
        public string DeviceId { get; }
        public long Generation { get; }
        public IMMDevice Device { get; }
        public IAudioEndpointVolume? EndpointVolume { get; private set; }
        public IAudioMeterInformation? MeterInfo { get; private set; }
        public IAudioSessionManager2? SessionManager { get; private set; }
        public Dictionary<string, TrackedSession> Sessions { get; } = new(StringComparer.Ordinal);
        private readonly HashSet<string> _mutedGroupKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _sessionGroupKeys = new(StringComparer.Ordinal);

        public bool HasMutedGroups => _mutedGroupKeys.Count > 0;
        public int MutedGroupCount => _mutedGroupKeys.Count;

        public bool IsGroupMuted(string groupKey)
        {
            return _mutedGroupKeys.Contains(groupKey);
        }

        public void MarkGroupMuted(string groupKey)
        {
            if (SessionGroupingHelper.IsReusableGroupKey(groupKey))
            {
                _mutedGroupKeys.Add(groupKey);
            }
        }

        public void ClearGroupMuted(string groupKey)
        {
            _mutedGroupKeys.Remove(groupKey);
        }

        public bool TryGetSessionGroupKey(string instanceId, out string groupKey)
        {
            return _sessionGroupKeys.TryGetValue(instanceId, out groupKey!);
        }

        public void SetSessionGroupKey(string instanceId, string groupKey)
        {
            _sessionGroupKeys[instanceId] = groupKey;
        }

        public void ClearMutedGroupForSession(string instanceId)
        {
            if (_sessionGroupKeys.TryGetValue(instanceId, out string? groupKey))
            {
                ClearGroupMuted(groupKey);
            }
        }

        private readonly AudioEngine _engine;
        private readonly Dictionary<string, AudioSessionSnapshot> _lastKnownRawSessions = new(StringComparer.Ordinal);
        private readonly List<(IAudioEndpointVolume Owner, EndpointVolumeCallback Callback)> _staleVolumeCallbacks = new();
        private readonly List<(IAudioSessionManager2 Owner, SessionManagerNotification Callback)> _staleSessionNotifications = new();
        private EndpointVolumeCallback? _volumeCallback;
        private SessionManagerNotification? _sessionNotification;
        private bool _volumeCallbackRegistered;
        private bool _sessionNotificationRegistered;
        private bool _endpointVolumeFaulted;
        private bool _sessionManagerFaulted;

        public bool IsHealthy =>
            !_endpointVolumeFaulted &&
            !_sessionManagerFaulted &&
            EndpointVolume != null &&
            _volumeCallbackRegistered &&
            _staleVolumeCallbacks.Count == 0 &&
            SessionManager != null &&
            _sessionNotificationRegistered &&
            _staleSessionNotifications.Count == 0;

        private TrackedDevice(string deviceId, long generation, IMMDevice device, AudioEngine engine)
        {
            DeviceId = deviceId;
            Generation = generation;
            Device = device;
            _engine = engine;
        }

        public static TrackedDevice Create(string deviceId, long generation, IMMDevice device, AudioEngine engine)
        {
            var tracked = new TrackedDevice(deviceId, generation, device, engine);
            try
            {
                tracked.ActivateInterfaces();
                return tracked;
            }
            catch
            {
                tracked.Dispose();
                throw;
            }
        }

        private void ActivateInterfaces()
        {
            Guid volIid = CoreAudioGuids.IidIAudioEndpointVolume;
            if (Device.Activate(ref volIid, ClsCtx.All, IntPtr.Zero, out var volObj) == 0 && volObj != null)
            {
                if (volObj is IAudioEndpointVolume vol)
                {
                    EndpointVolume = vol;
                    _volumeCallback = new EndpointVolumeCallback(_engine, DeviceId);
                    try
                    {
                        if (EndpointVolume.RegisterControlChangeNotify(_volumeCallback) == 0)
                        {
                            _volumeCallbackRegistered = true;
                        }
                        else
                        {
                            _volumeCallback = null;
                        }
                    }
                    catch
                    {
                        _volumeCallback = null;
                    }
                }
                else
                {
                    _engine.ReleaseComObjectRaw(volObj);
                }
            }

            Guid meterIid = CoreAudioGuids.IidIAudioMeterInformation;
            if (Device.Activate(ref meterIid, ClsCtx.All, IntPtr.Zero, out var meterObj) == 0 && meterObj != null)
            {
                if (meterObj is IAudioMeterInformation meter)
                {
                    MeterInfo = meter;
                }
                else
                {
                    _engine.ReleaseComObjectRaw(meterObj);
                }
            }

            Guid smIid = CoreAudioGuids.IidIAudioSessionManager2;
            if (Device.Activate(ref smIid, ClsCtx.All, IntPtr.Zero, out var smObj) == 0 && smObj != null)
            {
                if (smObj is IAudioSessionManager2 sm)
                {
                    SessionManager = sm;
                    _sessionNotification = new SessionManagerNotification(_engine, DeviceId, Generation);
                    try
                    {
                        if (SessionManager.RegisterSessionNotification(_sessionNotification) == 0)
                        {
                            _sessionNotificationRegistered = true;
                        }
                        else
                        {
                            _sessionNotification = null;
                        }
                    }
                    catch
                    {
                        _sessionNotification = null;
                    }
                }
                else
                {
                    _engine.ReleaseComObjectRaw(smObj);
                }
            }
        }

        private bool TryActivateInterface(Guid iid, IMMDevice? freshDevice, out object? obj)
        {
            obj = null;
            try
            {
                if (Device.Activate(ref iid, ClsCtx.All, IntPtr.Zero, out obj) == 0 && obj != null)
                {
                    return true;
                }
            }
            catch
            {
                obj = null;
            }

            if (freshDevice != null && !ReferenceEquals(freshDevice, Device))
            {
                try
                {
                    if (freshDevice.Activate(ref iid, ClsCtx.All, IntPtr.Zero, out obj) == 0 && obj != null)
                    {
                        return true;
                    }
                }
                catch
                {
                    obj = null;
                }
            }

            return false;
        }

        private static bool TryUnregisterVolumeCallback(IAudioEndpointVolume vol, EndpointVolumeCallback cb)
        {
            try
            {
                return vol.UnregisterControlChangeNotify(cb) == 0;
            }
            catch
            {
                return false;
            }
        }

        private void TryDrainStaleVolumeCallbacks(bool forceReleaseOnFailure = false)
        {
            for (int i = _staleVolumeCallbacks.Count - 1; i >= 0; i--)
            {
                var (owner, cb) = _staleVolumeCallbacks[i];
                bool unregistered = TryUnregisterVolumeCallback(owner, cb);
                if (unregistered || forceReleaseOnFailure)
                {
                    _staleVolumeCallbacks.RemoveAt(i);
                    _engine.ReleaseComObjectRaw(owner);
                }
            }
        }

        private static bool TryUnregisterSessionNotification(IAudioSessionManager2 sm, SessionManagerNotification notif)
        {
            try
            {
                return sm.UnregisterSessionNotification(notif) == 0;
            }
            catch
            {
                return false;
            }
        }

        private void TryDrainStaleSessionNotifications(bool forceReleaseOnFailure = false)
        {
            for (int i = _staleSessionNotifications.Count - 1; i >= 0; i--)
            {
                var (owner, notif) = _staleSessionNotifications[i];
                bool unregistered = TryUnregisterSessionNotification(owner, notif);
                if (unregistered || forceReleaseOnFailure)
                {
                    _staleSessionNotifications.RemoveAt(i);
                    _engine.ReleaseComObjectRaw(owner);
                }
            }
        }

        /// <summary>
        /// F4: Repair faulted or missing interfaces in-place without destroying healthy Sessions or SessionManager.
        /// </summary>
        public void TryRepairFaultedInterfaces(IMMDevice? freshDevice = null)
        {
            if (_staleVolumeCallbacks.Count > 0)
            {
                TryDrainStaleVolumeCallbacks();
            }
            if (_staleSessionNotifications.Count > 0)
            {
                TryDrainStaleSessionNotifications();
            }
            // 1. Repair IAudioEndpointVolume in-place; probe GetMasterVolumeLevelScalar/GetMute before swapping
            if (_endpointVolumeFaulted || EndpointVolume == null || !_volumeCallbackRegistered)
            {
                bool callbackOnlyRepaired = false;
                if (!_endpointVolumeFaulted && EndpointVolume != null && !_volumeCallbackRegistered)
                {
                    var cb = new EndpointVolumeCallback(_engine, DeviceId);
                    try
                    {
                        if (EndpointVolume.RegisterControlChangeNotify(cb) == 0)
                        {
                            _volumeCallback = cb;
                            _volumeCallbackRegistered = true;
                            callbackOnlyRepaired = true;
                        }
                    }
                    catch
                    {
                        // Fall through to full EndpointVolume re-activation
                    }
                }

                if (!callbackOnlyRepaired)
                {
                    if (TryActivateInterface(CoreAudioGuids.IidIAudioEndpointVolume, freshDevice, out var volObj))
                    {
                        if (volObj is IAudioEndpointVolume newVol)
                        {
                            int probeVolHr;
                            int probeMuteHr;
                            try
                            {
                                probeVolHr = newVol.GetMasterVolumeLevelScalar(out _);
                                probeMuteHr = newVol.GetMute(out _);
                            }
                            catch (COMException comEx)
                            {
                                probeVolHr = comEx.HResult;
                                probeMuteHr = comEx.HResult;
                            }
                            catch
                            {
                                probeVolHr = EFail;
                                probeMuteHr = EFail;
                            }

                            bool fullyRecovered = probeVolHr == 0 && probeMuteHr == 0;
                            bool partiallyUseful = EndpointVolume == null && (probeVolHr == 0 || probeMuteHr == 0);
                            if (fullyRecovered || partiallyUseful)
                            {
                                // N3 / M2: Unregister old callback BEFORE registering new callback; if unregister fails,
                                // retain the credential for retry and avoid registering a duplicate on the same RCW.
                                var oldVol = EndpointVolume;
                                var oldCb = _volumeCallback;
                                bool oldCbUnregistered = true;
                                if (oldVol != null && oldCb != null)
                                {
                                    oldCbUnregistered = TryUnregisterVolumeCallback(oldVol, oldCb);
                                }

                                TryDrainStaleVolumeCallbacks();

                                EndpointVolumeCallback? nextCb;
                                bool nextCbRegistered;
                                bool retainOldVolOwnership = false;
                                if (!oldCbUnregistered && oldCb != null && ReferenceEquals(oldVol, newVol))
                                {
                                    // Same RCW still holds oldCb; keep it active without registering a duplicate
                                    nextCb = oldCb;
                                    nextCbRegistered = true;
                                }
                                else
                                {
                                    if (!oldCbUnregistered && oldVol != null && oldCb != null)
                                    {
                                        // M2: Retain both the original interface ownership and callback so future
                                        // retries and Dispose unregister against the exact interface that registered it.
                                        _staleVolumeCallbacks.Add((oldVol, oldCb));
                                        retainOldVolOwnership = true;
                                    }

                                    var candidateCb = new EndpointVolumeCallback(_engine, DeviceId);
                                    nextCbRegistered = false;
                                    try
                                    {
                                        if (newVol.RegisterControlChangeNotify(candidateCb) == 0)
                                        {
                                            nextCbRegistered = true;
                                        }
                                        else
                                        {
                                            candidateCb = null;
                                        }
                                    }
                                    catch
                                    {
                                        candidateCb = null;
                                    }
                                    nextCb = candidateCb;
                                }

                                if (oldVol != null && !retainOldVolOwnership)
                                {
                                    _engine.ReleaseComObjectRaw(oldVol);
                                }

                                EndpointVolume = newVol;
                                _volumeCallback = nextCb;
                                _volumeCallbackRegistered = nextCbRegistered;
                                _endpointVolumeFaulted = !fullyRecovered;
                            }
                            else
                            {
                                // N3: Always release the failed candidate's acquired COM reference (even on same RCW)
                                _engine.ReleaseComObjectRaw(newVol);
                            }
                        }
                        else if (volObj != null)
                        {
                            _engine.ReleaseComObjectRaw(volObj);
                        }
                    }
                }
            }

            // 2. Repair IAudioMeterInformation in-place if missing
            if (MeterInfo == null &&
                TryActivateInterface(CoreAudioGuids.IidIAudioMeterInformation, freshDevice, out var meterObj))
            {
                if (meterObj is IAudioMeterInformation meter)
                {
                    MeterInfo = meter;
                }
                else
                {
                    _engine.ReleaseComObjectRaw(meterObj);
                }
            }

            // 3. Only repair IAudioSessionManager2 if SessionManager itself is faulted/missing/unregistered;
            // never destroy existing Sessions dictionary!
            if (_sessionManagerFaulted || SessionManager == null || !_sessionNotificationRegistered)
            {
                bool notifOnlyRepaired = false;
                if (!_sessionManagerFaulted && SessionManager != null && !_sessionNotificationRegistered)
                {
                    var notif = new SessionManagerNotification(_engine, DeviceId, Generation);
                    try
                    {
                        if (SessionManager.RegisterSessionNotification(notif) == 0)
                        {
                            _sessionNotification = notif;
                            _sessionNotificationRegistered = true;
                            notifOnlyRepaired = true;
                        }
                    }
                    catch
                    {
                        // Fall through to SessionManager re-activation
                    }
                }

                if (!notifOnlyRepaired &&
                    TryActivateInterface(CoreAudioGuids.IidIAudioSessionManager2, freshDevice, out var smObj))
                {
                    if (smObj is IAudioSessionManager2 newSm)
                    {
                        int probeHr;
                        IAudioSessionEnumerator? probeEnum = null;
                        try
                        {
                            probeHr = newSm.GetSessionEnumerator(out probeEnum);
                        }
                        catch (COMException comEx)
                        {
                            probeHr = comEx.HResult;
                        }
                        catch
                        {
                            probeHr = EFail;
                        }

                        if (probeHr == 0 && probeEnum != null)
                        {
                            _engine.ReleaseComObjectRaw(probeEnum);

                            // N3 / M2: Unregister old notification BEFORE registering new notification; if unregister fails,
                            // retain the credential for retry and avoid registering a duplicate on the same RCW.
                            var oldSm = SessionManager;
                            var oldNotif = _sessionNotification;
                            bool oldNotifUnregistered = true;
                            if (oldSm != null && oldNotif != null)
                            {
                                oldNotifUnregistered = TryUnregisterSessionNotification(oldSm, oldNotif);
                            }

                            TryDrainStaleSessionNotifications();

                            SessionManagerNotification? nextNotif;
                            bool nextNotifRegistered;
                            bool retainOldSmOwnership = false;
                            if (!oldNotifUnregistered && oldNotif != null && ReferenceEquals(oldSm, newSm))
                            {
                                nextNotif = oldNotif;
                                nextNotifRegistered = true;
                            }
                            else
                            {
                                if (!oldNotifUnregistered && oldSm != null && oldNotif != null)
                                {
                                    // M2: Retain both the original SessionManager ownership and callback so future
                                    // retries and Dispose unregister against the exact interface that registered it.
                                    _staleSessionNotifications.Add((oldSm, oldNotif));
                                    retainOldSmOwnership = true;
                                }

                                var candidateNotif = new SessionManagerNotification(_engine, DeviceId, Generation);
                                nextNotifRegistered = false;
                                try
                                {
                                    if (newSm.RegisterSessionNotification(candidateNotif) == 0)
                                    {
                                        nextNotifRegistered = true;
                                    }
                                    else
                                    {
                                        candidateNotif = null;
                                    }
                                }
                                catch
                                {
                                    candidateNotif = null;
                                }
                                nextNotif = candidateNotif;
                            }

                            if (oldSm != null && !retainOldSmOwnership)
                            {
                                _engine.ReleaseComObjectRaw(oldSm);
                            }

                            SessionManager = newSm;
                            _sessionNotification = nextNotif;
                            _sessionNotificationRegistered = nextNotifRegistered;
                            _sessionManagerFaulted = false;
                        }
                        else
                        {
                            if (probeEnum != null)
                            {
                                _engine.ReleaseComObjectRaw(probeEnum);
                            }
                            // N3: Always release the failed candidate's acquired COM reference (even on same RCW)
                            _engine.ReleaseComObjectRaw(newSm);
                        }
                    }
                    else if (smObj != null)
                    {
                        _engine.ReleaseComObjectRaw(smObj);
                    }
                }
            }
        }

        public AudioDeviceSnapshot? BuildSnapshot(
            bool isDefaultMultimedia,
            bool isDefaultCommunications,
            ProcessInfoResolver processResolver,
            IAudioPolicyConfigBridge? policyBridge,
            HashSet<int> activePids)
        {
            string friendlyName = DeviceId;
            string shortName = DeviceId;
            string description = string.Empty;
            string? iconPath = null;

            if (Device.OpenPropertyStore(ClsCtx.StgmRead, out var propStore) == 0 && propStore != null)
            {
                try
                {
                    friendlyName = ReadStringProp(propStore, CoreAudioGuids.PkeyDeviceFriendlyName) ?? friendlyName;
                    shortName = ReadStringProp(propStore, CoreAudioGuids.PkeyDeviceDesc) ?? friendlyName;
                    description = ReadStringProp(propStore, CoreAudioGuids.PkeyDeviceInterfaceFriendlyName) ?? string.Empty;
                    iconPath = ReadStringProp(propStore, CoreAudioGuids.PkeyDeviceClassIconPath);
                }
                finally
                {
                    _engine.ReleaseComObjectRaw(propStore);
                }
            }

            // F8: Track volume and mute availability independently
            float volume = 0f;
            bool isMuted = false;
            bool volumeAvailable = false;
            bool muteAvailable = false;
            if (EndpointVolume != null)
            {
                int volHr = EndpointVolume.GetMasterVolumeLevelScalar(out float readVol);
                int muteHr = EndpointVolume.GetMute(out bool readMute);
                if (volHr == 0)
                {
                    volume = SanitizeScalar(readVol);
                    volumeAvailable = true;
                }

                if (muteHr == 0)
                {
                    isMuted = readMute;
                    muteAvailable = true;
                }

                if (volHr == 0 && muteHr == 0)
                {
                    _endpointVolumeFaulted = false;
                }
                else
                {
                    // F4: Only mark endpoint volume faulted so next refresh repairs EndpointVolume in-place
                    // without destroying healthy Sessions
                    _endpointVolumeFaulted = true;
                    _engine.ScheduleDeviceRetry(DeviceId, 300);
                }
            }

            var sessionSnapshots = RefreshSessions(processResolver, policyBridge, activePids);

            return new AudioDeviceSnapshot(
                DeviceId: DeviceId,
                FriendlyName: friendlyName,
                ShortName: shortName,
                Description: description,
                IconPath: iconPath,
                Volume: volume,
                IsMuted: isMuted,
                IsDefaultMultimedia: isDefaultMultimedia,
                IsDefaultCommunications: isDefaultCommunications,
                IsActive: true,
                Sessions: sessionSnapshots,
                IsVolumeAvailable: volumeAvailable,
                IsMuteAvailable: muteAvailable);
        }

        private enum SessionBuildStatus
        {
            Success,
            TransientIdentityFailure,
            ConfirmedTerminated
        }

        private readonly record struct SessionBuildResult(
            SessionBuildStatus Status,
            AudioSessionSnapshot? Snapshot,
            bool CanStoreAsTrustedBaseline);

        private List<AudioSessionSnapshot> RefreshSessions(
            ProcessInfoResolver processResolver,
            IAudioPolicyConfigBridge? policyBridge,
            HashSet<int> activePids)
        {
            var previousKnownIds = new HashSet<string>(_lastKnownRawSessions.Keys, StringComparer.Ordinal);
            var previousMutedIds = new HashSet<string>(
                _lastKnownRawSessions.Values
                    .Where(s => s.IsMuteAvailable && s.IsMuted)
                    .Select(s => s.InstanceId),
                StringComparer.Ordinal);
            var currentPassRawSnapshots = new Dictionary<string, AudioSessionSnapshot>(StringComparer.Ordinal);
            var seenInstanceIds = new HashSet<string>(StringComparer.Ordinal);
            var confirmedTerminatedIds = new HashSet<string>(StringComparer.Ordinal);
            bool completeEnumeration = false;
            int? transientRetryDelayMs = null;

            if (SessionManager != null)
            {
                int enumHr = SessionManager.GetSessionEnumerator(out var enumerator);
                if (enumHr == 0 && enumerator != null)
                {
                    try
                    {
                        if (enumerator.GetCount(out int count) == 0)
                        {
                            _sessionManagerFaulted = false;
                            completeEnumeration = true;
                            for (int i = 0; i < count; i++)
                            {
                                if (enumerator.GetSession(i, out var rawSession) != 0 || rawSession == null)
                                {
                                    completeEnumeration = false;
                                    continue;
                                }

                                // F1: Non-IAudioSessionControl2 also marks enumeration incomplete so we don't drop rows
                                if (rawSession is not IAudioSessionControl2 control2)
                                {
                                    completeEnumeration = false;
                                    _engine.ReleaseComObjectRaw(rawSession);
                                    continue;
                                }

                                bool ownsControl = true;
                                string? currentInstanceId = null;
                                try
                                {
                                    int stateHr = control2.GetState(out var state);
                                    int instHr = control2.GetSessionInstanceIdentifier(out string instanceId);
                                    bool hasId = instHr == 0 && !string.IsNullOrWhiteSpace(instanceId);
                                    if (hasId)
                                    {
                                        currentInstanceId = instanceId;
                                    }

                                    if (stateHr != 0)
                                    {
                                        if (IsDefiniteSessionTerminationError(stateHr))
                                        {
                                            if (hasId)
                                            {
                                                confirmedTerminatedIds.Add(instanceId);
                                            }
                                            else
                                            {
                                                completeEnumeration = false;
                                            }
                                        }
                                        else
                                        {
                                            // Transient read failure is NOT Expired; keep last known raw snapshot
                                            completeEnumeration = false;
                                        }
                                        continue;
                                    }

                                    if (state == AudioSessionState.Expired)
                                    {
                                        if (hasId)
                                        {
                                            confirmedTerminatedIds.Add(instanceId);
                                        }
                                        continue;
                                    }

                                    if (!hasId)
                                    {
                                        completeEnumeration = false;
                                        continue;
                                    }

                                    if (Sessions.TryGetValue(instanceId, out var trackedSession))
                                    {
                                        if (trackedSession.IsDisconnected || trackedSession.IsExpired)
                                        {
                                            confirmedTerminatedIds.Add(instanceId);
                                            continue;
                                        }

                                        trackedSession.ConsecutiveStateReadFailures = 0;
                                    }
                                    else
                                    {
                                        trackedSession = new TrackedSession(control2, _engine, DeviceId, instanceId);
                                        ownsControl = false;
                                        Sessions[instanceId] = trackedSession;
                                    }

                                    var buildResult = BuildSingleSessionSnapshot(
                                        instanceId,
                                        trackedSession,
                                        state,
                                        processResolver,
                                        policyBridge,
                                        activePids);

                                    if (buildResult.Status == SessionBuildStatus.ConfirmedTerminated)
                                    {
                                        confirmedTerminatedIds.Add(instanceId);
                                        continue;
                                    }

                                    seenInstanceIds.Add(instanceId);

                                    if (buildResult.Snapshot != null)
                                    {
                                        currentPassRawSnapshots[instanceId] = buildResult.Snapshot;
                                        if (buildResult.CanStoreAsTrustedBaseline)
                                        {
                                            _lastKnownRawSessions[instanceId] = buildResult.Snapshot;
                                        }
                                    }

                                    if (buildResult.Status != SessionBuildStatus.Success)
                                    {
                                        // M4: Session instanceId was already enumerated into seenInstanceIds;
                                        // schedule an identity re-probe without marking the whole enumeration incomplete,
                                        // so other disappeared sessions can still be pruned cleanly.
                                        transientRetryDelayMs = MinDelay(
                                            transientRetryDelayMs,
                                            _engine.ComputeDeviceRetryDelay(DeviceId, 250));
                                    }
                                }
                                catch (COMException comEx) when (IsDefiniteSessionTerminationError(comEx.HResult))
                                {
                                    if (!string.IsNullOrWhiteSpace(currentInstanceId))
                                    {
                                        confirmedTerminatedIds.Add(currentInstanceId);
                                    }
                                    else
                                    {
                                        completeEnumeration = false;
                                    }
                                }
                                catch
                                {
                                    completeEnumeration = false;
                                }
                                finally
                                {
                                    if (ownsControl)
                                    {
                                        _engine.ReleaseComObjectRaw(control2);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _engine.ReleaseComObjectRaw(enumerator);
                    }
                }
                else
                {
                    _sessionManagerFaulted = true;
                    _engine.ScheduleDeviceRetry(DeviceId, 300);
                }
            }

            // F1 & F2: Inspect tracked sessions not seen in this pass's enumeration
            var keepNotificationSessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (instId, trackedSession) in Sessions)
            {
                if (seenInstanceIds.Contains(instId) || confirmedTerminatedIds.Contains(instId))
                {
                    continue;
                }

                if (trackedSession.IsDisconnected || trackedSession.IsExpired)
                {
                    // F2 / N2: Confirmed disconnected or expired -> immediately schedule independent cleanup even if incomplete
                    confirmedTerminatedIds.Add(instId);
                    continue;
                }

                if (trackedSession.IsNotificationCreated)
                {
                    // F2 / N2: Probe notification-created session individually
                    try
                    {
                        int stateHr = trackedSession.Control.GetState(out var state);
                        if (stateHr == 0)
                        {
                            if (state == AudioSessionState.Expired)
                            {
                                confirmedTerminatedIds.Add(instId);
                            }
                            else
                            {
                                trackedSession.ConsecutiveStateReadFailures = 0;
                                var buildResult = BuildSingleSessionSnapshot(
                                    instId,
                                    trackedSession,
                                    state,
                                    processResolver,
                                    policyBridge,
                                    activePids);

                                if (buildResult.Status == SessionBuildStatus.ConfirmedTerminated)
                                {
                                    confirmedTerminatedIds.Add(instId);
                                }
                                else
                                {
                                    keepNotificationSessions.Add(instId);
                                    if (buildResult.Snapshot != null)
                                    {
                                        currentPassRawSnapshots[instId] = buildResult.Snapshot;
                                        if (buildResult.CanStoreAsTrustedBaseline)
                                        {
                                            _lastKnownRawSessions[instId] = buildResult.Snapshot;
                                        }
                                    }
                                    else if (_lastKnownRawSessions.TryGetValue(instId, out var prevSnap))
                                    {
                                        currentPassRawSnapshots[instId] = prevSnap;
                                        if (prevSnap.ProcessId > 0)
                                        {
                                            activePids.Add(prevSnap.ProcessId);
                                        }
                                    }

                                    if (buildResult.Status != SessionBuildStatus.Success)
                                    {
                                        transientRetryDelayMs = MinDelay(
                                            transientRetryDelayMs,
                                            _engine.ComputeDeviceRetryDelay(DeviceId, 250));
                                    }
                                }
                            }
                        }
                        else if (IsDefiniteSessionTerminationError(stateHr))
                        {
                            confirmedTerminatedIds.Add(instId);
                        }
                        else
                        {
                            HandleTransientNotificationStateFailure(
                                instId,
                                trackedSession,
                                keepNotificationSessions,
                                currentPassRawSnapshots,
                                activePids,
                                ref transientRetryDelayMs);
                        }
                    }
                    catch (COMException comEx) when (IsDefiniteSessionTerminationError(comEx.HResult))
                    {
                        confirmedTerminatedIds.Add(instId);
                    }
                    catch
                    {
                        HandleTransientNotificationStateFailure(
                            instId,
                            trackedSession,
                            keepNotificationSessions,
                            currentPassRawSnapshots,
                            activePids,
                            ref transientRetryDelayMs);
                    }
                }
                else if (!completeEnumeration)
                {
                    // F1: For unread regular sessions during incomplete enumeration, check for confirmed termination;
                    // otherwise preserve last known raw snapshot so no group loses members.
                    try
                    {
                        int stateHr = trackedSession.Control.GetState(out var state);
                        if (stateHr == 0 && state == AudioSessionState.Expired)
                        {
                            confirmedTerminatedIds.Add(instId);
                        }
                        else if (stateHr != 0 && IsDefiniteSessionTerminationError(stateHr))
                        {
                            confirmedTerminatedIds.Add(instId);
                        }
                        else if (_lastKnownRawSessions.TryGetValue(instId, out var prevSnap))
                        {
                            var mergedSnap = stateHr == 0
                                ? prevSnap with { State = (AudioSessionVisualState)state }
                                : prevSnap;
                            currentPassRawSnapshots[instId] = mergedSnap;
                            if (mergedSnap.ProcessId > 0)
                            {
                                activePids.Add(mergedSnap.ProcessId);
                            }
                        }
                    }
                    catch (COMException comEx) when (IsDefiniteSessionTerminationError(comEx.HResult))
                    {
                        confirmedTerminatedIds.Add(instId);
                    }
                    catch
                    {
                        if (_lastKnownRawSessions.TryGetValue(instId, out var prevSnap))
                        {
                            currentPassRawSnapshots[instId] = prevSnap;
                            if (prevSnap.ProcessId > 0)
                            {
                                activePids.Add(prevSnap.ProcessId);
                            }
                        }
                    }
                }
            }

            // F1 & F2: Always immediately clean up confirmed terminated sessions (even if completeEnumeration == false)
            foreach (var terminatedId in confirmedTerminatedIds)
            {
                _lastKnownRawSessions.Remove(terminatedId);
                currentPassRawSnapshots.Remove(terminatedId);
                if (Sessions.Remove(terminatedId, out var deadSession))
                {
                    deadSession.Dispose();
                }
            }

            // Prune missing sessions when enumeration completed cleanly; otherwise merge remaining raw snapshots
            if (completeEnumeration)
            {
                var staleIds = Sessions.Keys
                    .Where(id => !seenInstanceIds.Contains(id) && !keepNotificationSessions.Contains(id))
                    .ToList();
                foreach (var staleId in staleIds)
                {
                    _lastKnownRawSessions.Remove(staleId);
                    if (Sessions.Remove(staleId, out var old))
                    {
                        old.Dispose();
                    }
                }

                var orphanRawIds = _lastKnownRawSessions.Keys
                    .Where(id => !Sessions.ContainsKey(id))
                    .ToList();
                foreach (var orphanId in orphanRawIds)
                {
                    _lastKnownRawSessions.Remove(orphanId);
                }
            }
            else
            {
                // F1: Preserve unread raw snapshots from _lastKnownRawSessions for merging before GroupAndSort
                foreach (var (instId, prevSnap) in _lastKnownRawSessions)
                {
                    if (!currentPassRawSnapshots.ContainsKey(instId) &&
                        !confirmedTerminatedIds.Contains(instId) &&
                        Sessions.ContainsKey(instId))
                    {
                        currentPassRawSnapshots[instId] = prevSnap;
                        if (prevSnap.ProcessId > 0)
                        {
                            activePids.Add(prevSnap.ProcessId);
                        }
                    }
                }

                transientRetryDelayMs = MinDelay(
                    transientRetryDelayMs,
                    _engine.ComputeDeviceRetryDelay(DeviceId, 250));
            }

            var externallyUnmutedGroups = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (instId, snapshot) in currentPassRawSnapshots)
            {
                if (!Sessions.TryGetValue(instId, out var trackedSession))
                {
                    continue;
                }

                bool wasPreviouslyMuted = previousMutedIds.Contains(instId);
                if (wasPreviouslyMuted && snapshot.IsMuteAvailable && !snapshot.IsMuted &&
                    SessionGroupingHelper.ComputeGroupKey(snapshot) is string groupKey)
                {
                    externallyUnmutedGroups.Add(groupKey);
                    ClearGroupMuted(groupKey);
                }
                else if (trackedSession.ExternalUnmuteObserved &&
                         SessionGroupingHelper.ComputeGroupKey(snapshot) is string observedGroupKey)
                {
                    externallyUnmutedGroups.Add(observedGroupKey);
                    ClearGroupMuted(observedGroupKey);
                }
            }

            foreach (var trackedSession in Sessions.Values)
            {
                trackedSession.ExternalUnmuteObserved = false;
            }

            foreach (var (instId, snapshot) in currentPassRawSnapshots.ToList())
            {
                if (previousKnownIds.Contains(instId) || snapshot.IsMuted ||
                    !Sessions.TryGetValue(instId, out var trackedSession) ||
                    trackedSession.SimpleVolume == null)
                {
                    continue;
                }

                string groupKey = SessionGroupingHelper.ComputeGroupKey(snapshot);
                if (externallyUnmutedGroups.Contains(groupKey) || !IsGroupMuted(groupKey))
                {
                    continue;
                }

                Guid ctx = CoreAudioGuids.EventContext;
                int muteHr = trackedSession.SimpleVolume.SetMute(true, ref ctx);
                if (muteHr == 0)
                {
                    var mutedSnapshot = snapshot with
                    {
                        IsMuted = true,
                        IsMuteAvailable = true
                    };
                    currentPassRawSnapshots[instId] = mutedSnapshot;
                    if (_lastKnownRawSessions.ContainsKey(instId))
                    {
                        _lastKnownRawSessions[instId] = mutedSnapshot;
                    }

                    trackedSession.IsMuted = true;
                }
            }

            if (transientRetryDelayMs.HasValue)
            {
                _engine.ScheduleRetryOrMarkHidden(DeviceId, transientRetryDelayMs.Value);
            }

            // F2: If any active session failed RegisterAudioSessionNotification, schedule low-frequency GetState poll
            if (Sessions.Values.Any(s => s.NeedsStatePolling))
            {
                if (_engine.IsFlyoutVisible || _engine.IsDefaultMultimediaDevice(DeviceId))
                {
                    _engine.ScheduleDeviceRetry(DeviceId, UnregisteredSessionPollMs);
                }
                else
                {
                    _engine.MarkHiddenDirty();
                }
            }

            foreach (var (id, snapshot) in currentPassRawSnapshots)
            {
                if (Sessions.TryGetValue(id, out var session))
                {
                    session.IsActive = snapshot.State == AudioSessionVisualState.Active;
                    session.IsMuted = snapshot.IsMuteAvailable && snapshot.IsMuted;
                }
            }

            _sessionGroupKeys.Clear();
            foreach (var (instId, snapshot) in currentPassRawSnapshots)
            {
                SetSessionGroupKey(instId, SessionGroupingHelper.ComputeGroupKey(snapshot));
            }

            var groupedSessions = SessionGroupingHelper.GroupAndSort(currentPassRawSnapshots.Values);
            foreach (var group in groupedSessions)
            {
                if (externallyUnmutedGroups.Contains(group.GroupKey))
                {
                    ClearGroupMuted(group.GroupKey);
                }
                else if (group.IsMuteAvailable && group.IsMuted && !group.HasMixedMute)
                {
                    MarkGroupMuted(group.GroupKey);
                }
                else if (group.IsMuteAvailable && !group.IsMuted && !group.HasMixedMute)
                {
                    ClearGroupMuted(group.GroupKey);
                }
            }

            _engine.RecalculateMutedGroupCount();
            return groupedSessions;
        }

        private void HandleTransientNotificationStateFailure(
            string instId,
            TrackedSession trackedSession,
            HashSet<string> keepNotificationSessions,
            Dictionary<string, AudioSessionSnapshot> currentPassRawSnapshots,
            HashSet<int> activePids,
            ref int? transientRetryDelayMs)
        {
            // N2: Never permanently delete a notification-created session on ordinary transient failures (e.g. E_FAIL).
            // Retain the session and its last trusted snapshot, and re-probe with bounded exponential backoff.
            if (trackedSession.ConsecutiveStateReadFailures < 30)
            {
                trackedSession.ConsecutiveStateReadFailures++;
            }

            keepNotificationSessions.Add(instId);
            if (_lastKnownRawSessions.TryGetValue(instId, out var prevSnap))
            {
                currentPassRawSnapshots[instId] = prevSnap;
                if (prevSnap.ProcessId > 0)
                {
                    activePids.Add(prevSnap.ProcessId);
                }
            }

            int backoffMs = _engine.ComputeDeviceRetryDelay(DeviceId, 300, 5_000);
            transientRetryDelayMs = MinDelay(transientRetryDelayMs, backoffMs);
        }

        private static int MinDelay(int? current, int candidate) =>
            current.HasValue ? Math.Min(current.Value, candidate) : candidate;

        private static void ReadSessionVolumeAndMute(
            TrackedSession trackedSession,
            out float volume,
            out bool isMuted,
            out bool volumeAvailable,
            out bool muteAvailable)
        {
            volume = 1f;
            isMuted = false;
            volumeAvailable = false;
            muteAvailable = false;
            if (trackedSession.SimpleVolume != null)
            {
                int volHr = trackedSession.SimpleVolume.GetMasterVolume(out float readVol);
                int muteHr = trackedSession.SimpleVolume.GetMute(out bool readMute);
                if (volHr == 0)
                {
                    volume = SanitizeScalar(readVol);
                    volumeAvailable = true;
                }

                if (muteHr == 0)
                {
                    isMuted = readMute;
                    muteAvailable = true;
                }
            }
        }

        private SessionBuildResult BuildSingleSessionSnapshot(
            string instanceId,
            TrackedSession trackedSession,
            AudioSessionState state,
            ProcessInfoResolver processResolver,
            IAudioPolicyConfigBridge? policyBridge,
            HashSet<int> activePids)
        {
            var ctrl = trackedSession.Control;
            int pidHr = ctrl.GetProcessId(out uint pid);
            if (pidHr < 0)
            {
                if (IsDefiniteSessionTerminationError(pidHr))
                {
                    return new SessionBuildResult(
                        SessionBuildStatus.ConfirmedTerminated,
                        null,
                        CanStoreAsTrustedBaseline: false);
                }

                // N1: Non-terminal transient GetProcessId failure.
                // Never overwrite an existing trusted raw snapshot with a PID-0 / unknown-EXE degraded snapshot.
                ReadSessionVolumeAndMute(
                    trackedSession,
                    out float fallbackVolume,
                    out bool fallbackMuted,
                    out bool fallbackVolAvailable,
                    out bool fallbackMuteAvailable);

                if (_lastKnownRawSessions.TryGetValue(instanceId, out var prevTrusted))
                {
                    if (prevTrusted.ProcessId > 0)
                    {
                        activePids.Add(prevTrusted.ProcessId);
                    }

                    var preservedSnap = prevTrusted with
                    {
                        State = (AudioSessionVisualState)state,
                        Volume = fallbackVolAvailable ? fallbackVolume : prevTrusted.Volume,
                        IsVolumeAvailable = fallbackVolAvailable,
                        IsMuted = fallbackMuteAvailable ? fallbackMuted : prevTrusted.IsMuted,
                        IsMuteAvailable = fallbackMuteAvailable
                    };

                    return new SessionBuildResult(
                        SessionBuildStatus.TransientIdentityFailure,
                        preservedSnap,
                        CanStoreAsTrustedBaseline: false);
                }

                // First observation with no historical trusted baseline: show transiently as PID 0 unknown app
                // without persisting it into _lastKnownRawSessions as a trusted baseline.
                ctrl.GetSessionIdentifier(out string fallbackSessionId);
                ctrl.GetDisplayName(out string fallbackDisplayName);
                ctrl.GetIconPath(out string fallbackIconPath);
                ctrl.GetGroupingParam(out Guid fallbackGroupingParam);
                bool fallbackIsSystemSounds = ctrl.IsSystemSoundsSession() == 0;
                var fallbackProcInfo = processResolver.Resolve(0, fallbackDisplayName, fallbackIsSystemSounds);

                var unknownSnap = new AudioSessionSnapshot(
                    SessionId: fallbackSessionId ?? instanceId,
                    InstanceId: instanceId,
                    DeviceId: DeviceId,
                    ProcessId: 0,
                    DisplayName: fallbackProcInfo.DisplayName,
                    ProcessName: fallbackProcInfo.ProcessName,
                    ExecutablePath: fallbackProcInfo.ExecutablePath,
                    IconPath: string.IsNullOrWhiteSpace(fallbackIconPath) ? null : fallbackIconPath,
                    IsSystemSounds: fallbackIsSystemSounds,
                    Volume: fallbackVolume,
                    IsMuted: fallbackMuted,
                    State: (AudioSessionVisualState)state,
                    PersistedDeviceId: null,
                    GroupingParam: fallbackGroupingParam,
                    GroupedInstanceIds: new[] { instanceId },
                    GroupedProcessIds: Array.Empty<int>(),
                    GroupKey: string.Empty,
                    RouteState: PersistedRouteState.Unknown,
                    HasMixedVolume: false,
                    HasMixedMute: false,
                    PackageFamilyName: fallbackProcInfo.PackageFamilyName,
                    IsMultiProcessSession: trackedSession.IsMultiProcessSession,
                    IsVolumeAvailable: fallbackVolAvailable,
                    IsMuteAvailable: fallbackMuteAvailable);

                return new SessionBuildResult(
                    SessionBuildStatus.TransientIdentityFailure,
                    unknownSnap,
                    CanStoreAsTrustedBaseline: false);
            }

            ctrl.GetSessionIdentifier(out string sessionId);
            ctrl.GetDisplayName(out string rawDisplayName);
            ctrl.GetIconPath(out string rawIconPath);
            ctrl.GetGroupingParam(out Guid groupingParam);
            bool isSystemSounds = ctrl.IsSystemSoundsSession() == 0;

            // R9 / F6: AUDCLNT_S_NO_SINGLE_PROCESS (0x0889000D) is a positive success code with initial PID.
            bool isMultiProcess = pidHr == AudclntSNoSingleProcess;
            trackedSession.IsMultiProcessSession = isMultiProcess;

            int processId = unchecked((int)pid);
            if (processId > 0)
            {
                activePids.Add(processId);
            }

            var procInfo = processResolver.Resolve(processId, rawDisplayName, isSystemSounds);
            // F3: Pin first reliably observed creation time; never overwrite on later refresh
            trackedSession.RecordObservedProcessCreationTime(procInfo.CreationTimeUtcTicks);

            // F8: Track volume and mute availability independently
            ReadSessionVolumeAndMute(
                trackedSession,
                out float sVolume,
                out bool sMuted,
                out bool sVolAvailable,
                out bool sMuteAvailable);

            PersistedRouteState routeState = PersistedRouteState.Unknown;
            string? persistedDeviceId = null;
            if (!isSystemSounds && !isMultiProcess && processId > 0 && policyBridge != null)
            {
                var query = policyBridge.GetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Multimedia);
                routeState = query.State;
                persistedDeviceId = query.DeviceId;
            }

            var snap = new AudioSessionSnapshot(
                SessionId: sessionId ?? instanceId,
                InstanceId: instanceId,
                DeviceId: DeviceId,
                ProcessId: processId,
                DisplayName: procInfo.DisplayName,
                ProcessName: procInfo.ProcessName,
                ExecutablePath: procInfo.ExecutablePath,
                IconPath: string.IsNullOrWhiteSpace(rawIconPath) ? null : rawIconPath,
                IsSystemSounds: isSystemSounds,
                Volume: sVolume,
                IsMuted: sMuted,
                State: (AudioSessionVisualState)state,
                PersistedDeviceId: persistedDeviceId,
                GroupingParam: groupingParam,
                GroupedInstanceIds: new[] { instanceId },
                GroupedProcessIds: (!isSystemSounds && !isMultiProcess && processId > 0) ? new[] { processId } : Array.Empty<int>(),
                GroupKey: string.Empty,
                RouteState: routeState,
                HasMixedVolume: false,
                HasMixedMute: false,
                PackageFamilyName: procInfo.PackageFamilyName,
                IsMultiProcessSession: isMultiProcess,
                IsVolumeAvailable: sVolAvailable,
                IsMuteAvailable: sMuteAvailable);

            return new SessionBuildResult(SessionBuildStatus.Success, snap, CanStoreAsTrustedBaseline: true);
        }

        private static string? ReadStringProp(IPropertyStore store, PropertyKey key)
        {
            if (store.GetValue(ref key, out var pv) != 0)
            {
                return null;
            }

            using (pv)
            {
                return pv.GetString();
            }
        }

        public void Dispose()
        {
            foreach (var session in Sessions.Values)
            {
                session.Dispose();
            }
            Sessions.Clear();
            _lastKnownRawSessions.Clear();
            _mutedGroupKeys.Clear();
            _sessionGroupKeys.Clear();

            TryDrainStaleVolumeCallbacks(forceReleaseOnFailure: true);
            if (EndpointVolume != null && _volumeCallback != null)
            {
                TryUnregisterVolumeCallback(EndpointVolume, _volumeCallback);
                _volumeCallback = null;
                _volumeCallbackRegistered = false;
            }

            TryDrainStaleSessionNotifications(forceReleaseOnFailure: true);
            if (SessionManager != null && _sessionNotification != null)
            {
                TryUnregisterSessionNotification(SessionManager, _sessionNotification);
                _sessionNotification = null;
                _sessionNotificationRegistered = false;
            }

            if (EndpointVolume != null)
            {
                _engine.ReleaseComObjectRaw(EndpointVolume);
                EndpointVolume = null;
            }

            if (MeterInfo != null)
            {
                _engine.ReleaseComObjectRaw(MeterInfo);
                MeterInfo = null;
            }

            if (SessionManager != null)
            {
                _engine.ReleaseComObjectRaw(SessionManager);
                SessionManager = null;
            }

            _engine.ReleaseComObjectRaw(Device);
        }
    }
}
