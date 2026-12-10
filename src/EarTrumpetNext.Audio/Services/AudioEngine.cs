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
    private const int EFail = unchecked((int)0x80004005);
    private const int ENotImpl = unchecked((int)0x80004001);
    private const int EInvalidArg = unchecked((int)0x80070057);
    private const int ErrorNotFoundHr = unchecked((int)0x80070490);
    private const int AudclntSNoSingleProcess = 0x0889000D;

    private readonly record struct WorkItem(Action Execute, Action? Cancel);

    private readonly Channel<WorkItem> _workQueue = Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly ProcessInfoResolver _processResolver = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TaskCompletionSource _workerExitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _timerLock = new();

    private Thread? _workerThread;
    private Timer? _debounceTimer;
    private Timer? _peakTimer;
    private Timer? _reconnectTimer;

    private volatile bool _peakMeteringEnabled;
    private volatile bool _started;
    private volatile bool _disposed;
    private long _snapshotVersion;
    private long _deviceGenerationCounter;
    private int _reconnectAttempt;
    private int _peakSampleQueued;
    private int _refreshQueued;

    // COM state — ONLY touched on _workerThread
    private IMMDeviceEnumerator? _enumerator;
    private EndpointNotificationClient? _notificationClient;
    private IPolicyConfig? _policyConfig;
    private AudioPolicyConfigBridge? _policyConfigBridge;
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

    public AudioStateSnapshot CurrentState => Volatile.Read(ref _currentState);

    public event EventHandler<AudioStateSnapshot>? StateChanged;
    public event EventHandler<AudioPeakSnapshot>? PeaksUpdated;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started || _disposed)
        {
            return Task.CompletedTask;
        }

        _started = true;
        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _workerThread = new Thread(() => WorkerLoop(readyTcs))
        {
            Name = "EarTrumpetNext.AudioWorker",
            IsBackground = true
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();

        return readyTcs.Task.WaitAsync(cancellationToken);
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
        float clamped = Math.Clamp(volume, 0f, 1f);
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
                        ? d with { IsMuted = isMuted, IsVolumeAvailable = true }
                        : d).ToList();
                return state with { Devices = updated };
            });

            return AudioCommandResult.Ok();
        });
    }

    public Task<AudioCommandResult> SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true)
    {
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
                }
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
        if (sessionInstanceIds.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定音频会话"));
        }

        float clamped = Math.Clamp(volume, 0f, 1f);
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
                                ? s with { Volume = clamped, HasMixedVolume = false }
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
        if (sessionInstanceIds.Count == 0)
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
                                ? s with { IsMuted = isMuted, HasMixedMute = false }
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
        var validPids = processIds.Where(p => p > 0).Distinct().ToList();
        if (validPids.Count == 0)
        {
            return Task.FromResult(AudioCommandResult.Fail(EInvalidArg, "未指定有效的目标进程"));
        }

        var expectedSet = expectedInstanceIds is { Count: > 0 }
            ? new HashSet<string>(expectedInstanceIds, StringComparer.Ordinal)
            : null;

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

            // R4: Guard against stale menus / PID reuse by checking live session instance + process creation time.
            // Also count ALL originally requested PIDs in totalCalls so filtered/stale PIDs report Partial/Fail instead of Ok.
            List<int> verifiedPids;
            if (expectedSet != null)
            {
                var livePidCreationTimes = new Dictionary<int, long>();
                foreach (var device in _trackedDevices.Values)
                {
                    foreach (var (instId, session) in device.Sessions)
                    {
                        if (!expectedSet.Contains(instId))
                        {
                            continue;
                        }

                        int pidHr = session.Control.GetProcessId(out uint livePid);
                        if (pidHr >= 0 && livePid > 0)
                        {
                            int pidInt = unchecked((int)livePid);
                            livePidCreationTimes[pidInt] = session.ProcessCreationTimeUtcTicks;
                        }
                    }
                }

                verifiedPids = new List<int>(validPids.Count);
                foreach (int pid in validPids)
                {
                    if (!livePidCreationTimes.TryGetValue(pid, out long expectedCreation))
                    {
                        continue;
                    }

                    if (expectedCreation != 0)
                    {
                        long currentCreation = ProcessInfoResolver.TryGetProcessCreationTime(pid);
                        if (currentCreation != 0 && currentCreation != expectedCreation)
                        {
                            // PID was recycled by a different process
                            continue;
                        }
                    }

                    verifiedPids.Add(pid);
                }

                if (verifiedPids.Count == 0)
                {
                    ScheduleDebouncedRefresh(50);
                    return AudioCommandResult.Fail(ErrorNotFoundHr, "目标应用会话已退出或进程已变更，未执行路由");
                }
            }
            else
            {
                verifiedPids = validPids;
            }

            var roles = includeCommunications
                ? new[] { ERole.Console, ERole.Multimedia, ERole.Communications }
                : new[] { ERole.Console, ERole.Multimedia };

            int totalCalls = validPids.Count * roles.Length;
            int succeededCalls = 0;
            int lastErrorHr = verifiedPids.Count < validPids.Count ? ErrorNotFoundHr : 0;

            foreach (int processId in verifiedPids)
            {
                uint pid = (uint)processId;
                foreach (var role in roles)
                {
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
            InitializeComEngine();
            RebuildAllDevicesAndPublish();
        }
        catch (Exception ex)
        {
            PublishErrorState($"音频引擎初始化失败: {ex.Message}");
            ScheduleReconnect();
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
        finally
        {
            DrainAndCancelWorkQueue();
            TeardownComEngine();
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

        var enumeratorType = Type.GetTypeFromCLSID(CoreAudioGuids.ClsidMMDeviceEnumerator)
            ?? throw new InvalidOperationException("无法获取 MMDeviceEnumerator CLSID");

        _enumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
            ?? throw new InvalidOperationException("无法创建 MMDeviceEnumerator 实例"));

        _notificationClient = new EndpointNotificationClient(this);
        int regHr = _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
        if (regHr != 0)
        {
            _notificationClient = null;
            // R5: Autonomously schedule retry if global endpoint notification registration fails
            ScheduleReconnect();
        }

        TryCreatePolicyConfig();
        _policyConfigBridge = new AudioPolicyConfigBridge();
        _reconnectAttempt = 0;
    }

    private void TryCreatePolicyConfig()
    {
        try
        {
            var policyType = Type.GetTypeFromCLSID(CoreAudioGuids.ClsidPolicyConfigClient);
            if (policyType != null)
            {
                _policyConfig = Activator.CreateInstance(policyType) as IPolicyConfig;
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

        _policyConfigBridge?.Dispose();
        _policyConfigBridge = null;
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
                ScheduleDebouncedRefresh(250);
            }
            return;
        }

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
                            tracked = TrackedDevice.Create(deviceId, gen, mmDevice, this);
                            ownsMmDevice = false; // TrackedDevice now owns mmDevice
                            _trackedDevices[deviceId] = tracked;
                        }
                        else if (!tracked.IsHealthy)
                        {
                            // R5 / H06: Previous partial activation or runtime fault occurred.
                            // Only replace if replacement strictly improves health, OR old device had a runtime fault
                            // and replacement is at least as capable (prevents churning sessions on equal-score partial states).
                            long gen = Interlocked.Increment(ref _deviceGenerationCounter);
                            var replacement = TrackedDevice.Create(deviceId, gen, mmDevice, this);
                            ownsMmDevice = false;

                            bool shouldReplace = replacement.HealthScore > tracked.HealthScore ||
                                (tracked.IsRuntimeFaulted && replacement.HealthScore >= tracked.HealthScore);

                            if (shouldReplace)
                            {
                                _trackedDevices[deviceId] = replacement;
                                tracked.Dispose();
                                tracked = replacement;
                            }
                            else
                            {
                                replacement.Dispose();
                            }

                            if (!tracked.IsHealthy)
                            {
                                ScheduleDebouncedRefresh(500);
                            }
                        }

                        var snapshot = tracked.BuildSnapshot(
                            isDefaultMultimedia: string.Equals(deviceId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase),
                            isDefaultCommunications: string.Equals(deviceId, defaultCommsId, StringComparison.OrdinalIgnoreCase),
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
                            try { Marshal.ReleaseComObject(mmDevice); } catch { }
                        }
                    }
                }
            }
        }
        finally
        {
            try { Marshal.ReleaseComObject(collection); } catch { }
        }

        // M02 / R3: Only prune missing devices when enumeration was complete.
        // If incomplete, merge last known snapshots for unread tracked devices so UI rows never vanish.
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
            ScheduleDebouncedRefresh(250);
            var previousState = Volatile.Read(ref _currentState);
            var capturedIds = new HashSet<string>(deviceSnapshots.Select(d => d.DeviceId), StringComparer.OrdinalIgnoreCase);
            foreach (var prevDevice in previousState.Devices)
            {
                if (_trackedDevices.ContainsKey(prevDevice.DeviceId) && !capturedIds.Contains(prevDevice.DeviceId))
                {
                    deviceSnapshots.Add(prevDevice);
                    capturedIds.Add(prevDevice.DeviceId);
                }
            }

            if (deviceSnapshots.Count == 0 && _trackedDevices.Count > 0)
            {
                return;
            }
        }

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
                try
                {
                    if (_trackedDevices.TryGetValue(deviceId, out var tracked) &&
                        tracked.Generation == deviceGeneration &&
                        newSession is IAudioSessionControl2 control2)
                    {
                        if (control2.GetSessionInstanceIdentifier(out string instanceId) == 0 &&
                            !string.IsNullOrWhiteSpace(instanceId))
                        {
                            if (!tracked.Sessions.ContainsKey(instanceId))
                            {
                                tracked.Sessions[instanceId] = new TrackedSession(
                                    control2,
                                    this,
                                    isNotificationCreated: true);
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
            Marshal.ReleaseComObject(device);
        }
    }

    private void SamplePeaksOnWorker()
    {
        Interlocked.Exchange(ref _peakSampleQueued, 0);

        if (!_peakMeteringEnabled || _trackedDevices.Count == 0)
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
                        devicePeaks[deviceId] = Math.Clamp(dPeak, 0f, 1f);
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
                        sessionPeaks[instanceId] = Math.Clamp(sPeak, 0f, 1f);
                    }
                }
                catch
                {
                    // Ignore transient peak failure
                }
            }
        }

        PeaksUpdated?.Invoke(this, new AudioPeakSnapshot(devicePeaks, sessionPeaks));
    }

    internal void ScheduleDebouncedRefresh(int delayMs = DebounceMs)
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

            _debounceTimer ??= new Timer(_ =>
            {
                if (!_disposed && Interlocked.Exchange(ref _refreshQueued, 1) == 0)
                {
                    if (!_workQueue.Writer.TryWrite(new WorkItem(RebuildAllDevicesAndPublish, () => Interlocked.Exchange(ref _refreshQueued, 0))))
                    {
                        Interlocked.Exchange(ref _refreshQueued, 0);
                    }
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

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

    private void ScheduleReconnect()
    {
        int attempt = Interlocked.Increment(ref _reconnectAttempt);
        int delayMs = Math.Min(3000, 400 * attempt);

        lock (_timerLock)
        {
            if (_disposed)
            {
                return;
            }

            _reconnectTimer ??= new Timer(_ =>
            {
                if (!_disposed)
                {
                    _workQueue.Writer.TryWrite(new WorkItem(
                        Execute: () =>
                        {
                            try
                            {
                                InitializeComEngine();
                                RebuildAllDevicesAndPublish();
                            }
                            catch (Exception ex)
                            {
                                PublishErrorState($"正在重连音频服务... ({ex.Message})");
                                ScheduleReconnect();
                            }
                        },
                        Cancel: null));
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            _reconnectTimer.Change(delayMs, Timeout.Infinite);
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
        Volatile.Write(ref _currentState, snapshot);
        StateChanged?.Invoke(this, snapshot);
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

    private static void ReleaseComObject<T>(ref T? obj) where T : class
    {
        if (obj != null)
        {
            ReleaseComObjectRaw(obj);
            obj = null;
        }
    }

    private static void ReleaseComObjectRaw(object? obj)
    {
        if (obj == null)
        {
            return;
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _peakMeteringEnabled = false;

        lock (_timerLock)
        {
            _debounceTimer?.Dispose();
            _peakTimer?.Dispose();
            _reconnectTimer?.Dispose();
            _debounceTimer = null;
            _peakTimer = null;
            _reconnectTimer = null;
        }

        _workQueue.Writer.TryComplete();
        _shutdownCts.Cancel();

        bool workerExited = true;
        if (_workerThread == null)
        {
            // R6: Commands enqueued before StartAsync must still be settled on DisposeAsync
            DrainAndCancelWorkQueue();
            _workerExitedTcs.TrySetResult();
        }
        else if (_workerThread.IsAlive)
        {
            var completed = await Task.WhenAny(_workerExitedTcs.Task, Task.Delay(TimeSpan.FromSeconds(2.5))).ConfigureAwait(false);
            workerExited = completed == _workerExitedTcs.Task;
        }

        // Only dispose CTS if worker has exited; otherwise a slow COM call may still read IsCancellationRequested
        if (workerExited)
        {
            _shutdownCts.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Internal COM Callback & Device/Session Trackers
    // -------------------------------------------------------------------------

    private sealed class EndpointNotificationClient(AudioEngine engine) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, DeviceState dwNewState)
        {
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDeviceAdded(string pwstrDeviceId)
        {
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDeviceRemoved(string pwstrDeviceId)
        {
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
        {
            if (flow == EDataFlow.Render)
            {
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

    private sealed class EndpointVolumeCallback(AudioEngine engine) : IAudioEndpointVolumeCallback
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

            engine.ScheduleDebouncedRefresh(25);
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

    private sealed class SessionEventsCallback(AudioEngine engine, Action? onDisconnected = null) : IAudioSessionEvents
    {
        public int OnDisplayNameChanged(string newDisplayName, ref Guid eventContext)
        {
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnIconPathChanged(string newIconPath, ref Guid eventContext)
        {
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnSimpleVolumeChanged(float newVolume, bool newMute, ref Guid eventContext)
        {
            if (eventContext != CoreAudioGuids.EventContext)
            {
                engine.ScheduleDebouncedRefresh(30);
            }
            return 0;
        }

        public int OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, ref Guid eventContext) => 0;

        public int OnGroupingParamChanged(ref Guid newGroupingParam, ref Guid eventContext)
        {
            engine.ScheduleDebouncedRefresh();
            return 0;
        }

        public int OnStateChanged(AudioSessionState newState)
        {
            engine.ScheduleDebouncedRefresh(60);
            return 0;
        }

        public int OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
        {
            onDisconnected?.Invoke();
            engine.ScheduleDebouncedRefresh(60);
            return 0;
        }
    }

    private sealed class TrackedSession : IDisposable
    {
        public IAudioSessionControl2 Control { get; }
        public ISimpleAudioVolume? SimpleVolume { get; }
        public IAudioMeterInformation? MeterInfo { get; }
        public bool IsNotificationCreated { get; }
        public volatile bool IsDisconnected;
        public long ProcessCreationTimeUtcTicks { get; set; }
        private SessionEventsCallback? _events;

        public TrackedSession(IAudioSessionControl2 control, AudioEngine engine, bool isNotificationCreated = false)
        {
            Control = control;
            SimpleVolume = control as ISimpleAudioVolume;
            MeterInfo = control as IAudioMeterInformation;
            IsNotificationCreated = isNotificationCreated;
            _events = new SessionEventsCallback(engine, () => IsDisconnected = true);
            try
            {
                if (control.RegisterAudioSessionNotification(_events) != 0)
                {
                    _events = null;
                }
            }
            catch
            {
                _events = null;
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

            ReleaseComObjectRaw(Control);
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
        private EndpointVolumeCallback? _volumeCallback;
        private SessionManagerNotification? _sessionNotification;
        private bool _volumeCallbackRegistered;
        private bool _sessionNotificationRegistered;
        private bool _runtimeFaulted;
        private List<AudioSessionSnapshot> _lastKnownSessions = new();

        public bool IsRuntimeFaulted => _runtimeFaulted;

        public bool IsHealthy =>
            !_runtimeFaulted &&
            EndpointVolume != null &&
            _volumeCallbackRegistered &&
            SessionManager != null &&
            _sessionNotificationRegistered;

        public int HealthScore =>
            (EndpointVolume != null ? 2 : 0) +
            (_volumeCallbackRegistered ? 1 : 0) +
            (SessionManager != null ? 2 : 0) +
            (_sessionNotificationRegistered ? 1 : 0) +
            (MeterInfo != null ? 1 : 0);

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
            tracked.ActivateInterfaces();
            return tracked;
        }

        private void ActivateInterfaces()
        {
            Guid volIid = CoreAudioGuids.IidIAudioEndpointVolume;
            if (Device.Activate(ref volIid, ClsCtx.All, IntPtr.Zero, out var volObj) == 0 && volObj is IAudioEndpointVolume vol)
            {
                EndpointVolume = vol;
                _volumeCallback = new EndpointVolumeCallback(_engine);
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

            Guid meterIid = CoreAudioGuids.IidIAudioMeterInformation;
            if (Device.Activate(ref meterIid, ClsCtx.All, IntPtr.Zero, out var meterObj) == 0 && meterObj is IAudioMeterInformation meter)
            {
                MeterInfo = meter;
            }

            Guid smIid = CoreAudioGuids.IidIAudioSessionManager2;
            if (Device.Activate(ref smIid, ClsCtx.All, IntPtr.Zero, out var smObj) == 0 && smObj is IAudioSessionManager2 sm)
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
        }

        public AudioDeviceSnapshot? BuildSnapshot(
            bool isDefaultMultimedia,
            bool isDefaultCommunications,
            ProcessInfoResolver processResolver,
            AudioPolicyConfigBridge? policyBridge,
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
                    ReleaseComObjectRaw(propStore);
                }
            }

            float volume = 0f;
            bool isMuted = false;
            bool volumeAvailable = false;
            if (EndpointVolume != null)
            {
                int volHr = EndpointVolume.GetMasterVolumeLevelScalar(out float readVol);
                int muteHr = EndpointVolume.GetMute(out bool readMute);
                if (volHr == 0 && muteHr == 0)
                {
                    volume = Math.Clamp(readVol, 0f, 1f);
                    isMuted = readMute;
                    volumeAvailable = true;
                }
                else
                {
                    // R5: Mark runtime fault so next refresh can rebuild the endpoint interfaces
                    _runtimeFaulted = true;
                    _engine.ScheduleDebouncedRefresh(300);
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
                IsVolumeAvailable: volumeAvailable);
        }

        private List<AudioSessionSnapshot> RefreshSessions(
            ProcessInfoResolver processResolver,
            AudioPolicyConfigBridge? policyBridge,
            HashSet<int> activePids)
        {
            var rawSnapshots = new List<AudioSessionSnapshot>();
            var seenInstanceIds = new HashSet<string>(StringComparer.Ordinal);
            bool completeEnumeration = false;

            if (SessionManager != null)
            {
                int enumHr = SessionManager.GetSessionEnumerator(out var enumerator);
                if (enumHr == 0 && enumerator != null)
                {
                    try
                    {
                        if (enumerator.GetCount(out int count) == 0)
                        {
                            completeEnumeration = true;
                            for (int i = 0; i < count; i++)
                            {
                                if (enumerator.GetSession(i, out var rawSession) != 0 || rawSession == null)
                                {
                                    completeEnumeration = false;
                                    continue;
                                }

                                if (rawSession is not IAudioSessionControl2 control2)
                                {
                                    ReleaseComObjectRaw(rawSession);
                                    continue;
                                }

                                bool ownsControl = true;
                                try
                                {
                                    int stateHr = control2.GetState(out var state);
                                    if (stateHr != 0)
                                    {
                                        // R3: Read failure is NOT Expired; mark incomplete so healthy trackers aren't pruned
                                        completeEnumeration = false;
                                        continue;
                                    }

                                    if (state == AudioSessionState.Expired)
                                    {
                                        continue;
                                    }

                                    int instHr = control2.GetSessionInstanceIdentifier(out string instanceId);
                                    if (instHr != 0 || string.IsNullOrWhiteSpace(instanceId))
                                    {
                                        completeEnumeration = false;
                                        continue;
                                    }

                                    seenInstanceIds.Add(instanceId);

                                    if (!Sessions.TryGetValue(instanceId, out var trackedSession))
                                    {
                                        trackedSession = new TrackedSession(control2, _engine);
                                        ownsControl = false;
                                        Sessions[instanceId] = trackedSession;
                                    }

                                    var snap = BuildSingleSessionSnapshot(
                                        instanceId,
                                        trackedSession,
                                        state,
                                        processResolver,
                                        policyBridge,
                                        activePids);
                                    if (snap != null)
                                    {
                                        rawSnapshots.Add(snap);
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
                                        ReleaseComObjectRaw(control2);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        ReleaseComObjectRaw(enumerator);
                    }
                }
                else
                {
                    _runtimeFaulted = true;
                    _engine.ScheduleDebouncedRefresh(300);
                }
            }

            // R2 / H05: Keep notification-created sessions alive for as long as their COM control reports
            // non-Expired and non-Disconnected (no arbitrary 600ms cutoff).
            var keepNotificationSessions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (instId, trackedSession) in Sessions)
            {
                if (seenInstanceIds.Contains(instId))
                {
                    continue;
                }

                if (trackedSession.IsNotificationCreated && !trackedSession.IsDisconnected)
                {
                    try
                    {
                        if (trackedSession.Control.GetState(out var state) == 0 && state != AudioSessionState.Expired)
                        {
                            keepNotificationSessions.Add(instId);
                            var snap = BuildSingleSessionSnapshot(
                                instId,
                                trackedSession,
                                state,
                                processResolver,
                                policyBridge,
                                activePids);
                            if (snap != null)
                            {
                                rawSnapshots.Add(snap);
                            }
                        }
                    }
                    catch
                    {
                        // Control is dead; allow stale cleanup to dispose it
                    }
                }
            }

            // R3 / M02: Only prune missing sessions when enumeration completed cleanly
            if (completeEnumeration)
            {
                var staleIds = Sessions.Keys
                    .Where(id => !seenInstanceIds.Contains(id) && !keepNotificationSessions.Contains(id))
                    .ToList();
                foreach (var staleId in staleIds)
                {
                    if (Sessions.Remove(staleId, out var old))
                    {
                        old.Dispose();
                    }
                }

                var grouped = SessionGroupingHelper.GroupAndSort(rawSnapshots);
                _lastKnownSessions = grouped;
                return grouped;
            }

            // Incomplete enumeration: if nothing could be read, preserve last known session list
            if (rawSnapshots.Count == 0 && _lastKnownSessions.Count > 0)
            {
                return _lastKnownSessions;
            }

            var partialGrouped = SessionGroupingHelper.GroupAndSort(rawSnapshots);
            _lastKnownSessions = partialGrouped;
            return partialGrouped;
        }

        private AudioSessionSnapshot? BuildSingleSessionSnapshot(
            string instanceId,
            TrackedSession trackedSession,
            AudioSessionState state,
            ProcessInfoResolver processResolver,
            AudioPolicyConfigBridge? policyBridge,
            HashSet<int> activePids)
        {
            var ctrl = trackedSession.Control;
            ctrl.GetSessionIdentifier(out string sessionId);
            int pidHr = ctrl.GetProcessId(out uint pid);
            ctrl.GetDisplayName(out string rawDisplayName);
            ctrl.GetIconPath(out string rawIconPath);
            ctrl.GetGroupingParam(out Guid groupingParam);
            bool isSystemSounds = ctrl.IsSystemSoundsSession() == 0;

            // R9: AUDCLNT_S_NO_SINGLE_PROCESS (0x0889000D) is a positive success code with initial PID.
            bool isMultiProcess = pidHr == AudclntSNoSingleProcess;
            int processId = pidHr >= 0 ? unchecked((int)pid) : 0;
            if (processId > 0)
            {
                activePids.Add(processId);
            }

            var procInfo = processResolver.Resolve(processId, rawDisplayName, isSystemSounds);
            if (procInfo.CreationTimeUtcTicks != 0)
            {
                trackedSession.ProcessCreationTimeUtcTicks = procInfo.CreationTimeUtcTicks;
            }

            float sVolume = 1f;
            bool sMuted = false;
            bool sVolAvailable = false;
            if (trackedSession.SimpleVolume != null)
            {
                int volHr = trackedSession.SimpleVolume.GetMasterVolume(out float readVol);
                int muteHr = trackedSession.SimpleVolume.GetMute(out bool readMute);
                if (volHr == 0 && muteHr == 0)
                {
                    sVolume = Math.Clamp(readVol, 0f, 1f);
                    sMuted = readMute;
                    sVolAvailable = true;
                }
            }

            PersistedRouteState routeState = PersistedRouteState.Unknown;
            string? persistedDeviceId = null;
            if (!isSystemSounds && !isMultiProcess && processId > 0 && policyBridge != null)
            {
                var query = policyBridge.GetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Multimedia);
                routeState = query.State;
                persistedDeviceId = query.DeviceId;
            }

            return new AudioSessionSnapshot(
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
                GroupedProcessIds: (processId > 0 && !isMultiProcess) ? new[] { processId } : Array.Empty<int>(),
                GroupKey: string.Empty,
                RouteState: routeState,
                HasMixedVolume: false,
                HasMixedMute: false,
                PackageFamilyName: procInfo.PackageFamilyName,
                IsMultiProcessSession: isMultiProcess,
                IsVolumeAvailable: sVolAvailable);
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

            if (EndpointVolume != null && _volumeCallback != null)
            {
                try
                {
                    EndpointVolume.UnregisterControlChangeNotify(_volumeCallback);
                }
                catch
                {
                    // Ignore
                }
                _volumeCallback = null;
                _volumeCallbackRegistered = false;
            }

            if (SessionManager != null && _sessionNotification != null)
            {
                try
                {
                    SessionManager.UnregisterSessionNotification(_sessionNotification);
                }
                catch
                {
                    // Ignore
                }
                _sessionNotification = null;
                _sessionNotificationRegistered = false;
            }

            if (EndpointVolume != null)
            {
                ReleaseComObjectRaw(EndpointVolume);
                EndpointVolume = null;
            }

            if (MeterInfo != null)
            {
                ReleaseComObjectRaw(MeterInfo);
                MeterInfo = null;
            }

            if (SessionManager != null)
            {
                ReleaseComObjectRaw(SessionManager);
                SessionManager = null;
            }

            ReleaseComObjectRaw(Device);
        }
    }
}
