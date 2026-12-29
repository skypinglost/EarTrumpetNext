using System.Collections.Concurrent;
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
    private const int UnregisteredSessionPollMs = 1500;
    private const int BaseReconnectDelayMs = 400;
    private const int MaxReconnectDelayMs = 10000;
    private const int EFail = unchecked((int)0x80004005);
    private const int ENotImpl = unchecked((int)0x80004001);
    private const int EInvalidArg = unchecked((int)0x80070057);
    private const int ErrorNotFoundHr = unchecked((int)0x80070490);
    private const int AudclntSNoSingleProcess = 0x0889000D;

    private readonly record struct WorkItem(Action Execute, Action? Cancel);

    private sealed class RefreshPassContext
    {
        public Dictionary<int, ResolvedProcessInfo> ProcessInfoCache { get; } = new();
        public Dictionary<uint, PersistedRouteQueryResult> PersistedRouteCache { get; } = new();
    }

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
    private Timer? _reconnectTimer;

    private volatile bool _peakMeteringEnabled;
    private volatile bool _disposed;
    private long _snapshotVersion;
    private long _deviceGenerationCounter;
    private long _deviceEventSeq;
    private int _reconnectAttempt;
    private int _peakSampleQueued;
    private int _refreshQueued;

    // COM state — ONLY touched on _workerThread
    private IMMDeviceEnumerator? _enumerator;
    private EndpointNotificationClient? _notificationClient;
    private IPolicyConfig? _policyConfig;
    private IAudioPolicyConfigBridge? _policyConfigBridge;
    private readonly Dictionary<string, TrackedDevice> _trackedDevices = new(StringComparer.OrdinalIgnoreCase);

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
    }

    internal Action<object>? OnReleaseComObject
    {
        get => Volatile.Read(ref _onReleaseComObject);
        set => Volatile.Write(ref _onReleaseComObject, value);
    }

    internal int ProcessResolveCallCount => _processResolver.ResolveCallCount;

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
            RebuildAllDevicesAndPublish();
            return AudioCommandResult.Ok();
        });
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
                tracked.UpdateLastKnownRawSessionsVolume(idSet, clamped);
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

                int hr = session.SimpleVolume.SetMute(isMuted, ref ctx);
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
                TriggerRecovery($"设置应用静音失败 (0x{lastErrorHr:X8})");
                return AudioCommandResult.Fail(lastErrorHr, $"设置应用静音失败 (0x{lastErrorHr:X8})");
            }

            // R1: Require exact group membership match before fast-updating mute state
            if (failed == 0 && missing == 0 && succeeded == idSet.Count &&
                CanFastUpdateSessionGroup(Volatile.Read(ref _currentState), deviceId, idSet))
            {
                tracked.UpdateLastKnownRawSessionsMute(idSet, isMuted);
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

            if (failed == 0 && missing == 0 && succeeded == idSet.Count)
            {
                return AudioCommandResult.Partial(0, "应用组成员已变化，已同步各流真实静音状态");
            }

            if (succeeded > 0)
            {
                return AudioCommandResult.Partial(lastErrorHr, $"应用组内仅 {succeeded}/{idSet.Count} 个音频流静音生效");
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

    public void SetPeakMeteringEnabled(bool enabled)
    {
        _peakMeteringEnabled = enabled;
        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            if (enabled)
            {
                _peakTimer ??= new Timer(_ => PostSamplePeaks(), null, Timeout.Infinite, Timeout.Infinite);
                _peakTimer.Change(0, PeakIntervalMs);
            }
            else
            {
                _peakTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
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
                ScheduleDebouncedRefresh(250, preserveEarlier: true);
            }
            return;
        }

        var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activePids = new HashSet<int>();
        var deviceSnapshots = new List<AudioDeviceSnapshot>();
        var passContext = new RefreshPassContext();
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
                                // N7: Schedule autonomous repair if initial activation or callback registration failed
                                ScheduleDebouncedRefresh(500, preserveEarlier: true);
                            }
                        }
                        else if (!tracked.IsHealthy)
                        {
                            // F4: Repair faulted/missing interfaces in-place without destroying healthy Sessions
                            tracked.TryRepairFaultedInterfaces(mmDevice);
                            if (!tracked.IsHealthy)
                            {
                                ScheduleDebouncedRefresh(500, preserveEarlier: true);
                            }
                        }

                        var snapshot = tracked.BuildSnapshot(
                            isDefaultMultimedia: !string.IsNullOrWhiteSpace(defaultMultimediaId) &&
                                string.Equals(deviceId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase),
                            isDefaultCommunications: !string.IsNullOrWhiteSpace(defaultCommsId) &&
                                string.Equals(deviceId, defaultCommsId, StringComparison.OrdinalIgnoreCase),
                            _processResolver,
                            _policyConfigBridge,
                            activePids,
                            passContext);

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

            _processResolver.Prune(activePids);
        }
        else
        {
            ScheduleDebouncedRefresh(250, preserveEarlier: true);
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

    internal void HandleSessionCreatedCallback(string deviceId, long deviceGeneration, IAudioSessionControl newSession)
    {
        if (_disposed)
        {
            ReleaseComObjectRaw(newSession);
            return;
        }

        // H05: Transfer ownership of the COM session reference to the worker thread instead of releasing early
        bool written = _workQueue.Writer.TryWrite(new WorkItem(
            Execute: () =>
            {
                bool consumed = false;
                TrackedDevice? targetDevice = null;
                TrackedSession? targetSession = null;
                string? targetInstanceId = null;
                bool staleGeneration = false;
                try
                {
                    if (_trackedDevices.TryGetValue(deviceId, out var tracked))
                    {
                        if (tracked.Generation != deviceGeneration)
                        {
                            staleGeneration = true;
                        }
                        else if (newSession is IAudioSessionControl2 control2)
                        {
                            if (control2.GetSessionInstanceIdentifier(out string instanceId) == 0 &&
                                !string.IsNullOrWhiteSpace(instanceId))
                            {
                                targetDevice = tracked;
                                targetInstanceId = instanceId;
                                if (tracked.Sessions.TryGetValue(instanceId, out var existing))
                                {
                                    existing.IsNotificationCreated = true;
                                    targetSession = existing;
                                }
                                else
                                {
                                    targetSession = new TrackedSession(
                                        deviceId,
                                        deviceGeneration,
                                        instanceId,
                                        control2,
                                        this,
                                        isNotificationCreated: true);
                                    tracked.Sessions[instanceId] = targetSession;
                                    consumed = true;
                                }
                            }
                        }
                    }
                }
                catch (COMException comEx) when (IsFatalAudioError(comEx.HResult))
                {
                    TriggerRecovery($"新音频会话初始化失败 (0x{comEx.HResult:X8})");
                    return;
                }
                catch
                {
                    // Fall through to full refresh fallback
                }
                finally
                {
                    if (!consumed)
                    {
                        ReleaseComObjectRaw(newSession);
                    }
                }

                if (staleGeneration)
                {
                    return;
                }

                if (targetDevice != null && targetSession != null && !string.IsNullOrWhiteSpace(targetInstanceId))
                {
                    ApplyScopedSessionCreated(targetDevice, targetInstanceId, targetSession);
                }
                else
                {
                    ScheduleDebouncedRefresh(60);
                }
            },
            Cancel: () => ReleaseComObjectRaw(newSession)));

        if (!written)
        {
            ReleaseComObjectRaw(newSession);
        }
    }

    private void EnqueueWorkerAction(Action action)
    {
        if (_disposed)
        {
            return;
        }

        _workQueue.Writer.TryWrite(new WorkItem(action, null));
    }

    internal void EnqueueScopedDefaultDeviceChanged(ERole role, string? newDefaultDeviceId)
    {
        EnqueueWorkerAction(() => ApplyScopedDefaultDeviceChanged(role, newDefaultDeviceId));
    }

    internal void EnqueueScopedDevicePropertyRefresh(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        EnqueueWorkerAction(() => ApplyScopedDevicePropertyRefresh(deviceId));
    }

    internal void EnqueueScopedDeviceVolumeUpdate(string deviceId, long deviceGeneration)
    {
        EnqueueWorkerAction(() => ApplyScopedDeviceVolumeUpdate(deviceId, deviceGeneration));
    }

    internal void EnqueueScopedSessionVolumeUpdate(string deviceId, long deviceGeneration, string instanceId, float newVolume, bool newMute)
    {
        EnqueueWorkerAction(() => ApplyScopedSessionVolumeUpdate(deviceId, deviceGeneration, instanceId, newVolume, newMute));
    }

    internal void EnqueueScopedSessionDisplayNameUpdate(string deviceId, long deviceGeneration, string instanceId, string? newDisplayName)
    {
        EnqueueWorkerAction(() => ApplyScopedSessionDisplayNameUpdate(deviceId, deviceGeneration, instanceId, newDisplayName));
    }

    internal void EnqueueScopedSessionIconPathUpdate(string deviceId, long deviceGeneration, string instanceId, string? newIconPath)
    {
        EnqueueWorkerAction(() => ApplyScopedSessionIconPathUpdate(deviceId, deviceGeneration, instanceId, newIconPath));
    }

    internal void EnqueueScopedSessionGroupingParamUpdate(string deviceId, long deviceGeneration, string instanceId, Guid newGroupingParam)
    {
        EnqueueWorkerAction(() => ApplyScopedSessionGroupingParamUpdate(deviceId, deviceGeneration, instanceId, newGroupingParam));
    }

    internal void EnqueueScopedSessionStateUpdate(string deviceId, long deviceGeneration, string instanceId, AudioSessionState newState)
    {
        EnqueueWorkerAction(() => ApplyScopedSessionStateUpdate(deviceId, deviceGeneration, instanceId, newState));
    }

    internal void EnqueueScopedSessionRemoved(string deviceId, long deviceGeneration, string instanceId)
    {
        EnqueueWorkerAction(() => ApplyScopedSessionRemoved(deviceId, deviceGeneration, instanceId));
    }

    private void ApplyScopedDefaultDeviceChanged(ERole role, string? newDefaultDeviceId)
    {
        if (_disposed || _enumerator == null)
        {
            return;
        }

        string? normalizedId = string.IsNullOrWhiteSpace(newDefaultDeviceId) ? null : newDefaultDeviceId;
        var current = Volatile.Read(ref _currentState);
        if (!current.IsConnected)
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        if (normalizedId != null &&
            (!_trackedDevices.ContainsKey(normalizedId) ||
             !current.Devices.Any(d => string.Equals(d.DeviceId, normalizedId, StringComparison.OrdinalIgnoreCase))))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        string? nextMultimediaId = role == ERole.Multimedia ? normalizedId : current.DefaultMultimediaDeviceId;
        string? nextCommsId = role == ERole.Communications ? normalizedId : current.DefaultCommunicationsDeviceId;

        var updatedDevices = new List<AudioDeviceSnapshot>(current.Devices.Count);
        foreach (var d in current.Devices)
        {
            updatedDevices.Add(d with
            {
                IsDefaultMultimedia = !string.IsNullOrWhiteSpace(nextMultimediaId) &&
                    string.Equals(d.DeviceId, nextMultimediaId, StringComparison.OrdinalIgnoreCase),
                IsDefaultCommunications = !string.IsNullOrWhiteSpace(nextCommsId) &&
                    string.Equals(d.DeviceId, nextCommsId, StringComparison.OrdinalIgnoreCase)
            });
        }

        SortDeviceSnapshots(updatedDevices);

        UpdateSnapshotFast(state => state with
        {
            DefaultMultimediaDeviceId = nextMultimediaId,
            DefaultCommunicationsDeviceId = nextCommsId,
            Devices = updatedDevices
        });
    }

    private void ApplyScopedDevicePropertyRefresh(string deviceId)
    {
        if (_disposed || _enumerator == null)
        {
            return;
        }

        if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
        {
            if (!_confirmedRemovedDeviceIds.ContainsKey(deviceId))
            {
                RebuildAllDevicesAndPublish();
            }
            return;
        }

        tracked.MarkPropertiesDirty();
        int propHr = tracked.RefreshPropertiesIfNeeded();
        if (IsFatalAudioError(propHr))
        {
            TriggerRecovery($"读取音频设备属性失败 (0x{propHr:X8})");
            return;
        }

        if (propHr != 0)
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        var current = Volatile.Read(ref _currentState);
        if (!current.IsConnected)
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        var updatedDevices = new List<AudioDeviceSnapshot>(current.Devices.Count);
        bool found = false;
        foreach (var d in current.Devices)
        {
            if (string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                found = true;
                updatedDevices.Add(d with
                {
                    FriendlyName = tracked.FriendlyName,
                    ShortName = tracked.ShortName,
                    Description = tracked.Description,
                    IconPath = tracked.IconPath
                });
            }
            else
            {
                updatedDevices.Add(d);
            }
        }

        if (!found)
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        SortDeviceSnapshots(updatedDevices);
        UpdateSnapshotFast(state => state with { Devices = updatedDevices });
    }

    private void ApplyScopedDeviceVolumeUpdate(string deviceId, long deviceGeneration)
    {
        if (_disposed || _enumerator == null)
        {
            return;
        }

        if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
        {
            if (!_confirmedRemovedDeviceIds.ContainsKey(deviceId))
            {
                RebuildAllDevicesAndPublish();
            }
            return;
        }

        if (tracked.Generation != deviceGeneration)
        {
            return;
        }

        if (tracked.EndpointVolume == null)
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        int volHr = tracked.EndpointVolume.GetMasterVolumeLevelScalar(out float readVol);
        int muteHr = tracked.EndpointVolume.GetMute(out bool readMute);
        if (IsFatalAudioError(volHr))
        {
            TriggerRecovery($"读取设备音量失败 (0x{volHr:X8})");
            return;
        }

        if (IsFatalAudioError(muteHr))
        {
            TriggerRecovery($"读取设备静音失败 (0x{muteHr:X8})");
            return;
        }

        if (volHr != 0 || muteHr != 0)
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        float sanitizedVol = SanitizeScalar(readVol);
        var current = Volatile.Read(ref _currentState);
        if (!current.IsConnected ||
            !current.Devices.Any(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        UpdateSnapshotFast(state =>
        {
            var updated = state.Devices.Select(d =>
                string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                    ? d with
                    {
                        Volume = sanitizedVol,
                        IsMuted = readMute,
                        IsVolumeAvailable = true,
                        IsMuteAvailable = true
                    }
                    : d).ToList();
            return state with { Devices = updated };
        });
    }

    private bool TryResolveTrackedDeviceForScopedSession(
        string deviceId,
        long deviceGeneration,
        out TrackedDevice? tracked)
    {
        if (_disposed || _enumerator == null)
        {
            tracked = null;
            return false;
        }

        if (!_trackedDevices.TryGetValue(deviceId, out tracked))
        {
            if (!_confirmedRemovedDeviceIds.ContainsKey(deviceId))
            {
                RebuildAllDevicesAndPublish();
            }
            return false;
        }

        if (tracked.Generation != deviceGeneration)
        {
            tracked = null;
            return false;
        }

        return true;
    }

    private bool TryPublishDeviceSessionsScoped(TrackedDevice tracked)
    {
        var current = Volatile.Read(ref _currentState);
        if (!current.IsConnected || tracked.HasUntrustedSessions)
        {
            return false;
        }

        if (!current.Devices.Any(d => string.Equals(d.DeviceId, tracked.DeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var groupedSessions = SessionGroupingHelper.GroupAndSort(tracked.GetLastKnownRawSessions());
        UpdateSnapshotFast(state =>
        {
            var updatedDevices = state.Devices.Select(d =>
                string.Equals(d.DeviceId, tracked.DeviceId, StringComparison.OrdinalIgnoreCase)
                    ? d with { Sessions = groupedSessions }
                    : d).ToList();
            return state with { Devices = updatedDevices };
        });

        return true;
    }

    private void ApplyScopedSessionVolumeUpdate(string deviceId, long deviceGeneration, string instanceId, float newVolume, bool newMute)
    {
        if (!TryResolveTrackedDeviceForScopedSession(deviceId, deviceGeneration, out var tracked) || tracked == null)
        {
            return;
        }

        if (!tracked.Sessions.ContainsKey(instanceId) ||
            !tracked.TryGetLastKnownRawSession(instanceId, out var rawSnap))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        tracked.SetLastKnownRawSession(instanceId, rawSnap with
        {
            Volume = SanitizeScalar(newVolume),
            IsMuted = newMute,
            IsVolumeAvailable = true,
            IsMuteAvailable = true
        });

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
        }
    }

    private void ApplyScopedSessionDisplayNameUpdate(string deviceId, long deviceGeneration, string instanceId, string? newDisplayName)
    {
        if (!TryResolveTrackedDeviceForScopedSession(deviceId, deviceGeneration, out var tracked) || tracked == null)
        {
            return;
        }

        if (!tracked.Sessions.ContainsKey(instanceId) ||
            !tracked.TryGetLastKnownRawSession(instanceId, out var rawSnap))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        var procInfo = _processResolver.Resolve(rawSnap.ProcessId, newDisplayName, rawSnap.IsSystemSounds);
        tracked.SetLastKnownRawSession(instanceId, rawSnap with { DisplayName = procInfo.DisplayName });

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
        }
    }

    private void ApplyScopedSessionIconPathUpdate(string deviceId, long deviceGeneration, string instanceId, string? newIconPath)
    {
        if (!TryResolveTrackedDeviceForScopedSession(deviceId, deviceGeneration, out var tracked) || tracked == null)
        {
            return;
        }

        if (!tracked.Sessions.ContainsKey(instanceId) ||
            !tracked.TryGetLastKnownRawSession(instanceId, out var rawSnap))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        string? normalizedIcon = string.IsNullOrWhiteSpace(newIconPath) ? null : newIconPath;
        tracked.SetLastKnownRawSession(instanceId, rawSnap with { IconPath = normalizedIcon });

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
        }
    }

    private void ApplyScopedSessionGroupingParamUpdate(string deviceId, long deviceGeneration, string instanceId, Guid newGroupingParam)
    {
        if (!TryResolveTrackedDeviceForScopedSession(deviceId, deviceGeneration, out var tracked) || tracked == null)
        {
            return;
        }

        if (!tracked.Sessions.ContainsKey(instanceId) ||
            !tracked.TryGetLastKnownRawSession(instanceId, out var rawSnap))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        tracked.SetLastKnownRawSession(instanceId, rawSnap with { GroupingParam = newGroupingParam });

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
        }
    }

    private void ApplyScopedSessionStateUpdate(string deviceId, long deviceGeneration, string instanceId, AudioSessionState newState)
    {
        if (!TryResolveTrackedDeviceForScopedSession(deviceId, deviceGeneration, out var tracked) || tracked == null)
        {
            return;
        }

        if (!tracked.Sessions.TryGetValue(instanceId, out var session) ||
            !tracked.TryGetLastKnownRawSession(instanceId, out var rawSnap))
        {
            RebuildAllDevicesAndPublish();
            return;
        }

        session.ConsecutiveStateReadFailures = 0;
        tracked.SetLastKnownRawSession(instanceId, rawSnap with { State = (AudioSessionVisualState)newState });

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
        }
    }

    private void ApplyScopedSessionRemoved(string deviceId, long deviceGeneration, string instanceId)
    {
        if (!TryResolveTrackedDeviceForScopedSession(deviceId, deviceGeneration, out var tracked) || tracked == null)
        {
            return;
        }

        bool removed = tracked.RemoveSessionAndRawSnapshot(instanceId);
        if (!removed)
        {
            return;
        }

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
        }
    }

    private void ApplyScopedSessionCreated(TrackedDevice tracked, string instanceId, TrackedSession trackedSession)
    {
        var passContext = new RefreshPassContext();
        bool built = tracked.TryBuildCreatedSessionScoped(
            instanceId,
            trackedSession,
            _processResolver,
            _policyConfigBridge,
            passContext,
            out bool removedAsExpired,
            out bool isFatalError,
            out int fatalHr);

        if (isFatalError)
        {
            TriggerRecovery($"读取新音频会话状态中断 (0x{fatalHr:X8})");
            return;
        }

        if (!built)
        {
            ScheduleDebouncedRefresh(60);
            return;
        }

        if (removedAsExpired)
        {
            tracked.RemoveSessionAndRawSnapshot(instanceId);
        }

        if (!TryPublishDeviceSessionsScoped(tracked))
        {
            RebuildAllDevicesAndPublish();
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

        if (_disposed || !_peakMeteringEnabled || _trackedDevices.Count == 0)
        {
            return;
        }

        var devicePeaks = new Dictionary<string, float>(_trackedDevices.Count, StringComparer.OrdinalIgnoreCase);
        var sessionPeaks = new Dictionary<string, float>(StringComparer.Ordinal);

        foreach (var (deviceId, tracked) in _trackedDevices)
        {
            if (tracked.MeterInfo != null)
            {
                try
                {
                    if (tracked.MeterInfo.GetPeakValue(out float dPeak) == 0)
                    {
                        devicePeaks[deviceId] = SanitizeScalar(dPeak);
                    }
                }
                catch
                {
                    // Ignore transient peak failure
                }
            }

            foreach (var (instanceId, session) in tracked.Sessions)
            {
                if (session.MeterInfo == null)
                {
                    continue;
                }

                try
                {
                    if (session.MeterInfo.GetPeakValue(out float sPeak) == 0)
                    {
                        sessionPeaks[instanceId] = SanitizeScalar(sPeak);
                    }
                }
                catch
                {
                    // Ignore transient peak failure
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        RaiseEventSafe(PeaksUpdated, new AudioPeakSnapshot(devicePeaks, sessionPeaks), nameof(PeaksUpdated));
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

        if (!_workQueue.Writer.TryWrite(new WorkItem(SamplePeaksOnWorker, () => Interlocked.Exchange(ref _peakSampleQueued, 0))))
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
        int shift = Math.Clamp(attempt - 1, 0, 10);
        long delay = (long)BaseReconnectDelayMs << shift;
        return (int)Math.Min(MaxReconnectDelayMs, delay);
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

        foreach (Delegate subscriber in handler.GetInvocationList())
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                ((EventHandler<T>)subscriber).Invoke(this, payload);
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
            }
            else
            {
                engine.MarkDeviceRemovedOrInactive(pwstrDeviceId);
            }

            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            engine.ClearDeviceRemovedMarker(pwstrDeviceId);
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
            if (flow == EDataFlow.Render && (role == ERole.Multimedia || role == ERole.Communications))
            {
                engine.EnqueueScopedDefaultDeviceChanged(role, pwstrDefaultDeviceId);
            }
            return 0;
        }

        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            // L03: Match exact PROPERTYKEY (FmtId + Pid) for tracked device metadata
            if (CoreAudioGuids.IsTrackedDeviceProperty(key))
            {
                engine.EnqueueScopedDevicePropertyRefresh(pwstrDeviceId);
            }
            return 0;
        }
    }

    private sealed class EndpointVolumeCallback(AudioEngine engine, string deviceId, long deviceGeneration) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr pNotifyData)
        {
            // M01: First 16 bytes of AUDIO_VOLUME_NOTIFICATION_DATA is guidEventContext.
            // Ignore self-originated volume/mute writes so slider dragging doesn't trigger redundant updates.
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
                    // Fall through to scoped update
                }
            }

            engine.EnqueueScopedDeviceVolumeUpdate(deviceId, deviceGeneration);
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
                engine.ScheduleDebouncedRefresh(60);
            }
            return 0;
        }
    }

    private sealed class SessionEventsCallback(
        AudioEngine engine,
        string deviceId,
        long deviceGeneration,
        string instanceId,
        Action? onDisconnected = null,
        Action? onExpired = null) : IAudioSessionEvents
    {
        public int OnDisplayNameChanged(string newDisplayName, IntPtr eventContext)
        {
            engine.EnqueueScopedSessionDisplayNameUpdate(deviceId, deviceGeneration, instanceId, newDisplayName);
            return 0;
        }

        public int OnIconPathChanged(string newIconPath, IntPtr eventContext)
        {
            engine.EnqueueScopedSessionIconPathUpdate(deviceId, deviceGeneration, instanceId, newIconPath);
            return 0;
        }

        public int OnSimpleVolumeChanged(float newVolume, bool newMute, IntPtr eventContext)
        {
            bool isSelfContext = eventContext != IntPtr.Zero &&
                Marshal.PtrToStructure<Guid>(eventContext) == CoreAudioGuids.EventContext;
            if (!isSelfContext)
            {
                engine.EnqueueScopedSessionVolumeUpdate(deviceId, deviceGeneration, instanceId, newVolume, newMute);
            }
            return 0;
        }

        public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, IntPtr eventContext) => 0;

        public int OnGroupingParamChanged(ref Guid newGroupingParam, IntPtr eventContext)
        {
            Guid updatedParam = newGroupingParam;
            engine.EnqueueScopedSessionGroupingParamUpdate(deviceId, deviceGeneration, instanceId, updatedParam);
            return 0;
        }

        public int OnStateChanged(AudioSessionState newState)
        {
            if (newState == AudioSessionState.Expired)
            {
                onExpired?.Invoke();
                engine.EnqueueScopedSessionRemoved(deviceId, deviceGeneration, instanceId);
            }
            else
            {
                engine.EnqueueScopedSessionStateUpdate(deviceId, deviceGeneration, instanceId, newState);
            }

            return 0;
        }

        public int OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
        {
            onDisconnected?.Invoke();
            engine.EnqueueScopedSessionRemoved(deviceId, deviceGeneration, instanceId);
            return 0;
        }
    }

    private sealed class TrackedSession : IDisposable
    {
        private readonly AudioEngine _engine;

        public IAudioSessionControl2 Control { get; }
        public ISimpleAudioVolume? SimpleVolume { get; }
        public IAudioMeterInformation? MeterInfo { get; }
        public bool IsNotificationCreated { get; set; }
        public bool NeedsStatePolling { get; }
        public volatile bool IsDisconnected;
        public volatile bool IsExpired;
        public int ConsecutiveStateReadFailures { get; set; }
        public bool IsMultiProcessSession { get; set; }

        private long _pinnedProcessCreationTimeUtcTicks;
        public long ProcessCreationTimeUtcTicks => _pinnedProcessCreationTimeUtcTicks;
        public bool IsProcessIdentityCompromised { get; private set; }

        private SessionEventsCallback? _events;

        public TrackedSession(
            string deviceId,
            long deviceGeneration,
            string instanceId,
            IAudioSessionControl2 control,
            AudioEngine engine,
            bool isNotificationCreated = false)
        {
            _engine = engine;
            Control = control;
            SimpleVolume = control as ISimpleAudioVolume;
            MeterInfo = control as IAudioMeterInformation;
            IsNotificationCreated = isNotificationCreated;
            _events = new SessionEventsCallback(
                engine,
                deviceId,
                deviceGeneration,
                instanceId,
                onDisconnected: () => IsDisconnected = true,
                onExpired: () => IsExpired = true);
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
        private bool _propertiesLoaded;
        private bool _propertiesDirty = true;
        private string _cachedFriendlyName;
        private string _cachedShortName;
        private string _cachedDescription = string.Empty;
        private string? _cachedIconPath;

        public string FriendlyName => _cachedFriendlyName;
        public string ShortName => _cachedShortName;
        public string Description => _cachedDescription;
        public string? IconPath => _cachedIconPath;
        public bool HasUntrustedSessions => Sessions.Count != _lastKnownRawSessions.Count;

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
            _cachedFriendlyName = deviceId;
            _cachedShortName = deviceId;
        }

        public void MarkPropertiesDirty() => _propertiesDirty = true;

        public int RefreshPropertiesIfNeeded()
        {
            if (_propertiesLoaded && !_propertiesDirty)
            {
                return 0;
            }

            string friendlyName = DeviceId;
            string shortName = DeviceId;
            string description = string.Empty;
            string? iconPath = null;

            int hr = Device.OpenPropertyStore(ClsCtx.StgmRead, out var propStore);
            if (hr == 0 && propStore != null)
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

                _cachedFriendlyName = friendlyName;
                _cachedShortName = shortName;
                _cachedDescription = description;
                _cachedIconPath = iconPath;
                _propertiesLoaded = true;
                _propertiesDirty = false;
                return 0;
            }

            if (propStore != null)
            {
                _engine.ReleaseComObjectRaw(propStore);
            }

            if (!IsFatalAudioError(hr))
            {
                _propertiesLoaded = true;
                _propertiesDirty = false;
            }

            return hr != 0 ? hr : EFail;
        }

        public bool TryGetLastKnownRawSession(string instanceId, out AudioSessionSnapshot snapshot) =>
            _lastKnownRawSessions.TryGetValue(instanceId, out snapshot!);

        public void SetLastKnownRawSession(string instanceId, AudioSessionSnapshot snapshot)
        {
            _lastKnownRawSessions[instanceId] = snapshot;
        }

        public bool RemoveSessionAndRawSnapshot(string instanceId)
        {
            bool removedRaw = _lastKnownRawSessions.Remove(instanceId);
            bool removedSession = Sessions.Remove(instanceId, out var deadSession);
            if (removedSession)
            {
                deadSession!.Dispose();
            }

            return removedRaw || removedSession;
        }

        public void UpdateLastKnownRawSessionsVolume(HashSet<string> idSet, float volume)
        {
            foreach (var instanceId in idSet)
            {
                if (_lastKnownRawSessions.TryGetValue(instanceId, out var raw))
                {
                    _lastKnownRawSessions[instanceId] = raw with { Volume = volume, IsVolumeAvailable = true };
                }
            }
        }

        public void UpdateLastKnownRawSessionsMute(HashSet<string> idSet, bool isMuted)
        {
            foreach (var instanceId in idSet)
            {
                if (_lastKnownRawSessions.TryGetValue(instanceId, out var raw))
                {
                    _lastKnownRawSessions[instanceId] = raw with { IsMuted = isMuted, IsMuteAvailable = true };
                }
            }
        }

        public IEnumerable<AudioSessionSnapshot> GetLastKnownRawSessions() => _lastKnownRawSessions.Values;

        public bool TryBuildCreatedSessionScoped(
            string instanceId,
            TrackedSession trackedSession,
            ProcessInfoResolver processResolver,
            IAudioPolicyConfigBridge? policyBridge,
            RefreshPassContext passContext,
            out bool removedAsExpired,
            out bool isFatalError,
            out int fatalHr)
        {
            removedAsExpired = false;
            isFatalError = false;
            fatalHr = 0;

            try
            {
                int stateHr = trackedSession.Control.GetState(out var state);
                if (stateHr != 0)
                {
                    if (IsFatalAudioError(stateHr))
                    {
                        isFatalError = true;
                        fatalHr = stateHr;
                        return false;
                    }

                    if (IsDefiniteSessionTerminationError(stateHr))
                    {
                        removedAsExpired = true;
                        return true;
                    }

                    return false;
                }

                if (state == AudioSessionState.Expired)
                {
                    removedAsExpired = true;
                    return true;
                }

                trackedSession.ConsecutiveStateReadFailures = 0;
                var activePids = new HashSet<int>();
                var buildResult = BuildSingleSessionSnapshot(
                    instanceId,
                    trackedSession,
                    state,
                    processResolver,
                    policyBridge,
                    activePids,
                    passContext);

                if (buildResult.Status == SessionBuildStatus.ConfirmedTerminated)
                {
                    removedAsExpired = true;
                    return true;
                }

                if (buildResult.Status == SessionBuildStatus.Success &&
                    buildResult.Snapshot != null &&
                    buildResult.CanStoreAsTrustedBaseline)
                {
                    _lastKnownRawSessions[instanceId] = buildResult.Snapshot;
                    return true;
                }

                return false;
            }
            catch (COMException comEx) when (IsFatalAudioError(comEx.HResult))
            {
                isFatalError = true;
                fatalHr = comEx.HResult;
                return false;
            }
            catch (COMException comEx) when (IsDefiniteSessionTerminationError(comEx.HResult))
            {
                removedAsExpired = true;
                return true;
            }
            catch
            {
                return false;
            }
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
                    _volumeCallback = new EndpointVolumeCallback(_engine, DeviceId, Generation);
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
                    var cb = new EndpointVolumeCallback(_engine, DeviceId, Generation);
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

                                    var candidateCb = new EndpointVolumeCallback(_engine, DeviceId, Generation);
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
            HashSet<int> activePids,
            RefreshPassContext passContext)
        {
            RefreshPropertiesIfNeeded();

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
                    _engine.ScheduleDebouncedRefresh(300, preserveEarlier: true);
                }
            }

            var sessionSnapshots = RefreshSessions(processResolver, policyBridge, activePids, passContext);

            return new AudioDeviceSnapshot(
                DeviceId: DeviceId,
                FriendlyName: _cachedFriendlyName,
                ShortName: _cachedShortName,
                Description: _cachedDescription,
                IconPath: _cachedIconPath,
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
            HashSet<int> activePids,
            RefreshPassContext passContext)
        {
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
                                        trackedSession = new TrackedSession(DeviceId, Generation, instanceId, control2, _engine);
                                        ownsControl = false;
                                        Sessions[instanceId] = trackedSession;
                                    }

                                    var buildResult = BuildSingleSessionSnapshot(
                                        instanceId,
                                        trackedSession,
                                        state,
                                        processResolver,
                                        policyBridge,
                                        activePids,
                                        passContext);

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
                                        transientRetryDelayMs = MinDelay(transientRetryDelayMs, 250);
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
                    _engine.ScheduleDebouncedRefresh(300, preserveEarlier: true);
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
                                    activePids,
                                    passContext);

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
                                        transientRetryDelayMs = MinDelay(transientRetryDelayMs, 250);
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

                transientRetryDelayMs = MinDelay(transientRetryDelayMs, 250);
            }

            if (transientRetryDelayMs.HasValue)
            {
                _engine.ScheduleDebouncedRefresh(transientRetryDelayMs.Value, preserveEarlier: true);
            }

            // F2: If any active session failed RegisterAudioSessionNotification, schedule low-frequency GetState poll
            if (Sessions.Values.Any(s => s.NeedsStatePolling))
            {
                _engine.ScheduleDebouncedRefresh(UnregisteredSessionPollMs, preserveEarlier: true);
            }

            return SessionGroupingHelper.GroupAndSort(currentPassRawSnapshots.Values);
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

            int shift = Math.Clamp(trackedSession.ConsecutiveStateReadFailures - 1, 0, 10);
            int backoffMs = (int)Math.Min(5000L, 300L << shift);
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
            HashSet<int> activePids,
            RefreshPassContext passContext)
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

            ResolvedProcessInfo procInfo;
            if (isSystemSounds || processId <= 0)
            {
                procInfo = processResolver.Resolve(processId, rawDisplayName, isSystemSounds);
            }
            else
            {
                if (!passContext.ProcessInfoCache.TryGetValue(processId, out var baseProcInfo))
                {
                    baseProcInfo = processResolver.Resolve(processId, null, isSystemSounds: false);
                    passContext.ProcessInfoCache[processId] = baseProcInfo;
                }

                procInfo = ProcessInfoResolver.ApplySessionDisplayName(baseProcInfo, rawDisplayName);
            }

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
                if (!passContext.PersistedRouteCache.TryGetValue(pid, out var query))
                {
                    query = policyBridge.GetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Multimedia);
                    passContext.PersistedRouteCache[pid] = query;
                }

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
