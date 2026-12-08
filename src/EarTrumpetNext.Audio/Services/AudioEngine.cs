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

    private readonly Channel<Action> _workQueue = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    private readonly ProcessInfoResolver _processResolver = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _timerLock = new();

    private Thread? _workerThread;
    private Timer? _debounceTimer;
    private Timer? _peakTimer;
    private Timer? _reconnectTimer;

    private volatile bool _peakMeteringEnabled;
    private volatile bool _started;
    private volatile bool _disposed;
    private long _snapshotVersion;
    private int _reconnectAttempt;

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
        Devices: Array.Empty<AudioDeviceSnapshot>());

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
        return EnqueueAsync(() => RebuildAllDevicesAndPublish());
    }

    public Task SetDeviceVolumeAsync(string deviceId, float volume)
    {
        float clamped = Math.Clamp(volume, 0f, 1f);
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked) || tracked.EndpointVolume == null)
            {
                return;
            }

            Guid ctx = CoreAudioGuids.EventContext;
            int hr = tracked.EndpointVolume.SetMasterVolumeLevelScalar(clamped, ref ctx);
            if (IsFatalAudioError(hr))
            {
                TriggerRecovery($"设置设备音量失败 (0x{hr:X8})");
                return;
            }

            // Fast-path snapshot update so UI stays instant without full re-enumeration
            UpdateSnapshotFast(state =>
            {
                var updated = state.Devices.Select(d =>
                    string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                        ? d with { Volume = clamped }
                        : d).ToList();
                return state with { Devices = updated };
            });
        });
    }

    public Task SetDeviceMuteAsync(string deviceId, bool isMuted)
    {
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked) || tracked.EndpointVolume == null)
            {
                return;
            }

            Guid ctx = CoreAudioGuids.EventContext;
            int hr = tracked.EndpointVolume.SetMute(isMuted, ref ctx);
            if (IsFatalAudioError(hr))
            {
                TriggerRecovery($"设置设备静音失败 (0x{hr:X8})");
                return;
            }

            UpdateSnapshotFast(state =>
            {
                var updated = state.Devices.Select(d =>
                    string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                        ? d with { IsMuted = isMuted }
                        : d).ToList();
                return state with { Devices = updated };
            });
        });
    }

    public Task SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true)
    {
        return EnqueueAsync(() =>
        {
            if (_policyConfig == null)
            {
                TryCreatePolicyConfig();
            }

            if (_policyConfig == null)
            {
                return;
            }

            _policyConfig.SetDefaultEndpoint(deviceId, ERole.Console);
            _policyConfig.SetDefaultEndpoint(deviceId, ERole.Multimedia);
            if (includeCommunications)
            {
                _policyConfig.SetDefaultEndpoint(deviceId, ERole.Communications);
            }

            ScheduleDebouncedRefresh(30);
        });
    }

    public Task SetSessionVolumeAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, float volume)
    {
        if (sessionInstanceIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        float clamped = Math.Clamp(volume, 0f, 1f);
        var idSet = new HashSet<string>(sessionInstanceIds, StringComparer.Ordinal);
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
            {
                return;
            }

            Guid ctx = CoreAudioGuids.EventContext;
            bool needRefresh = false;
            foreach (var instanceId in idSet)
            {
                if (tracked.Sessions.TryGetValue(instanceId, out var session) && session.SimpleVolume != null)
                {
                    int hr = session.SimpleVolume.SetMasterVolume(clamped, ref ctx);
                    if (IsFatalAudioError(hr))
                    {
                        needRefresh = true;
                    }
                }
            }

            if (needRefresh)
            {
                ScheduleDebouncedRefresh(50);
                return;
            }

            UpdateSnapshotFast(state =>
            {
                var updatedDevices = state.Devices.Select(d =>
                {
                    if (!string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        return d;
                    }

                    var updatedSessions = d.Sessions.Select(s =>
                        idSet.Contains(s.InstanceId) || s.GroupedInstanceIds.Any(idSet.Contains)
                            ? s with { Volume = clamped }
                            : s).ToList();

                    return d with { Sessions = updatedSessions };
                }).ToList();

                return state with { Devices = updatedDevices };
            });
        });
    }

    public Task SetSessionMuteAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, bool isMuted)
    {
        if (sessionInstanceIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        var idSet = new HashSet<string>(sessionInstanceIds, StringComparer.Ordinal);
        return EnqueueAsync(() =>
        {
            if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
            {
                return;
            }

            Guid ctx = CoreAudioGuids.EventContext;
            bool needRefresh = false;
            foreach (var instanceId in idSet)
            {
                if (tracked.Sessions.TryGetValue(instanceId, out var session) && session.SimpleVolume != null)
                {
                    int hr = session.SimpleVolume.SetMute(isMuted, ref ctx);
                    if (IsFatalAudioError(hr))
                    {
                        needRefresh = true;
                    }
                }
            }

            if (needRefresh)
            {
                ScheduleDebouncedRefresh(50);
                return;
            }

            UpdateSnapshotFast(state =>
            {
                var updatedDevices = state.Devices.Select(d =>
                {
                    if (!string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        return d;
                    }

                    var updatedSessions = d.Sessions.Select(s =>
                        idSet.Contains(s.InstanceId) || s.GroupedInstanceIds.Any(idSet.Contains)
                            ? s with { IsMuted = isMuted }
                            : s).ToList();

                    return d with { Sessions = updatedSessions };
                }).ToList();

                return state with { Devices = updatedDevices };
            });
        });
    }

    public Task RouteProcessesToDeviceAsync(IReadOnlyList<int> processIds, string? targetDeviceId, bool includeCommunications = true)
    {
        var validPids = processIds.Where(p => p > 0).Distinct().ToList();
        if (validPids.Count == 0)
        {
            return Task.CompletedTask;
        }

        return EnqueueAsync(() =>
        {
            if (_policyConfigBridge == null || !_policyConfigBridge.IsSupported)
            {
                return;
            }

            foreach (int processId in validPids)
            {
                uint pid = (uint)processId;
                _policyConfigBridge.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Console, targetDeviceId);
                _policyConfigBridge.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Multimedia, targetDeviceId);
                if (includeCommunications)
                {
                    _policyConfigBridge.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Communications, targetDeviceId);
                }
            }

            // Give Windows Audio Policy a brief moment to migrate active sessions
            ScheduleDebouncedRefresh(120);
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

                while (reader.TryRead(out var action))
                {
                    try
                    {
                        action();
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
            TeardownComEngine();
        }
    }

    private void InitializeComEngine()
    {
        TeardownComEngine();

        var enumeratorType = Type.GetTypeFromCLSID(CoreAudioGuids.ClsidMMDeviceEnumerator)
            ?? throw new InvalidOperationException("无法获取 MMDeviceEnumerator CLSID");

        _enumerator = (IMMDeviceEnumerator)(Activator.CreateInstance(enumeratorType)
            ?? throw new InvalidOperationException("无法创建 MMDeviceEnumerator 实例"));

        _notificationClient = new EndpointNotificationClient(this);
        _enumerator.RegisterEndpointNotificationCallback(_notificationClient);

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
            return;
        }

        var seenDeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var activePids = new HashSet<int>();
        var deviceSnapshots = new List<AudioDeviceSnapshot>();

        try
        {
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var mmDevice) != 0 || mmDevice == null)
                {
                    continue;
                }

                try
                {
                    if (mmDevice.GetId(out string deviceId) != 0 || string.IsNullOrWhiteSpace(deviceId))
                    {
                        Marshal.ReleaseComObject(mmDevice);
                        continue;
                    }

                    seenDeviceIds.Add(deviceId);

                    if (!_trackedDevices.TryGetValue(deviceId, out var tracked))
                    {
                        tracked = TrackedDevice.Create(deviceId, mmDevice, this);
                        _trackedDevices[deviceId] = tracked;
                    }
                    else
                    {
                        // Refresh metadata & sessions using existing tracked device
                        Marshal.ReleaseComObject(mmDevice);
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
                catch
                {
                    // Skip broken individual endpoint without crashing other devices
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }

        // Remove stale / unplugged devices immediately (fixes Bluetooth ghost devices!)
        var removedIds = _trackedDevices.Keys.Where(id => !seenDeviceIds.Contains(id)).ToList();
        foreach (var removedId in removedIds)
        {
            if (_trackedDevices.Remove(removedId, out var old))
            {
                old.Dispose();
            }
        }

        _processResolver.Prune(activePids);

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
            Devices: deviceSnapshots);

        PublishState(nextState);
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
                if (!_disposed)
                {
                    _workQueue.Writer.TryWrite(() => RebuildAllDevicesAndPublish());
                }
            }, null, Timeout.Infinite, Timeout.Infinite);

            _debounceTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    private void PostSamplePeaks()
    {
        if (!_disposed && _peakMeteringEnabled)
        {
            _workQueue.Writer.TryWrite(SamplePeaksOnWorker);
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
                    _workQueue.Writer.TryWrite(() =>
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
                    });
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
            Devices: Array.Empty<AudioDeviceSnapshot>());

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

    private Task EnqueueAsync(Action action)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool written = _workQueue.Writer.TryWrite(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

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
            try
            {
                Marshal.ReleaseComObject(obj);
            }
            catch
            {
                // Ignore
            }
            obj = null;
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

        if (_workerThread != null && _workerThread.IsAlive)
        {
            await Task.Run(() => _workerThread.Join(TimeSpan.FromSeconds(2)));
        }

        _shutdownCts.Dispose();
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
            if (key.FmtId == CoreAudioGuids.PkeyDeviceFriendlyName.FmtId)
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
            engine.ScheduleDebouncedRefresh(25);
            return 0;
        }
    }

    private sealed class SessionManagerNotification(AudioEngine engine) : IAudioSessionNotification
    {
        public int OnSessionCreated(IAudioSessionControl newSession)
        {
            try
            {
                Marshal.ReleaseComObject(newSession);
            }
            catch
            {
                // Ignore
            }

            engine.ScheduleDebouncedRefresh(60);
            return 0;
        }
    }

    private sealed class SessionEventsCallback(AudioEngine engine) : IAudioSessionEvents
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
            engine.ScheduleDebouncedRefresh(60);
            return 0;
        }
    }

    private sealed class TrackedSession : IDisposable
    {
        public IAudioSessionControl2 Control { get; }
        public ISimpleAudioVolume? SimpleVolume { get; }
        public IAudioMeterInformation? MeterInfo { get; }
        private SessionEventsCallback? _events;

        public TrackedSession(IAudioSessionControl2 control, AudioEngine engine)
        {
            Control = control;
            SimpleVolume = control as ISimpleAudioVolume;
            MeterInfo = control as IAudioMeterInformation;
            _events = new SessionEventsCallback(engine);
            try
            {
                control.RegisterAudioSessionNotification(_events);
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

            try
            {
                Marshal.ReleaseComObject(Control);
            }
            catch
            {
                // Ignore
            }
        }
    }

    private sealed class TrackedDevice : IDisposable
    {
        public string DeviceId { get; }
        public IMMDevice Device { get; }
        public IAudioEndpointVolume? EndpointVolume { get; private set; }
        public IAudioMeterInformation? MeterInfo { get; private set; }
        public IAudioSessionManager2? SessionManager { get; private set; }
        public Dictionary<string, TrackedSession> Sessions { get; } = new(StringComparer.Ordinal);

        private readonly AudioEngine _engine;
        private EndpointVolumeCallback? _volumeCallback;
        private SessionManagerNotification? _sessionNotification;

        private TrackedDevice(string deviceId, IMMDevice device, AudioEngine engine)
        {
            DeviceId = deviceId;
            Device = device;
            _engine = engine;
        }

        public static TrackedDevice Create(string deviceId, IMMDevice device, AudioEngine engine)
        {
            var tracked = new TrackedDevice(deviceId, device, engine);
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
                    EndpointVolume.RegisterControlChangeNotify(_volumeCallback);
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
                _sessionNotification = new SessionManagerNotification(_engine);
                try
                {
                    SessionManager.RegisterSessionNotification(_sessionNotification);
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
                    Marshal.ReleaseComObject(propStore);
                }
            }

            float volume = 1f;
            bool isMuted = false;
            if (EndpointVolume != null)
            {
                EndpointVolume.GetMasterVolumeLevelScalar(out volume);
                EndpointVolume.GetMute(out isMuted);
            }

            var sessionSnapshots = RefreshSessions(processResolver, policyBridge, activePids);

            return new AudioDeviceSnapshot(
                DeviceId: DeviceId,
                FriendlyName: friendlyName,
                ShortName: shortName,
                Description: description,
                IconPath: iconPath,
                Volume: Math.Clamp(volume, 0f, 1f),
                IsMuted: isMuted,
                IsDefaultMultimedia: isDefaultMultimedia,
                IsDefaultCommunications: isDefaultCommunications,
                IsActive: true,
                Sessions: sessionSnapshots);
        }

        private List<AudioSessionSnapshot> RefreshSessions(
            ProcessInfoResolver processResolver,
            AudioPolicyConfigBridge? policyBridge,
            HashSet<int> activePids)
        {
            var result = new List<AudioSessionSnapshot>();
            if (SessionManager == null)
            {
                return result;
            }

            if (SessionManager.GetSessionEnumerator(out var enumerator) != 0 || enumerator == null)
            {
                return result;
            }

            var seenInstanceIds = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                enumerator.GetCount(out int count);
                for (int i = 0; i < count; i++)
                {
                    if (enumerator.GetSession(i, out var rawSession) != 0 || rawSession == null)
                    {
                        continue;
                    }

                    if (rawSession is not IAudioSessionControl2 control2)
                    {
                        Marshal.ReleaseComObject(rawSession);
                        continue;
                    }

                    try
                    {
                        control2.GetState(out var state);
                        if (state == AudioSessionState.Expired)
                        {
                            Marshal.ReleaseComObject(control2);
                            continue;
                        }

                        control2.GetSessionInstanceIdentifier(out string instanceId);
                        if (string.IsNullOrWhiteSpace(instanceId))
                        {
                            Marshal.ReleaseComObject(control2);
                            continue;
                        }

                        seenInstanceIds.Add(instanceId);

                        if (!Sessions.TryGetValue(instanceId, out var trackedSession))
                        {
                            trackedSession = new TrackedSession(control2, _engine);
                            Sessions[instanceId] = trackedSession;
                        }
                        else
                        {
                            Marshal.ReleaseComObject(control2);
                        }

                        var ctrl = trackedSession.Control;
                        ctrl.GetSessionIdentifier(out string sessionId);
                        ctrl.GetProcessId(out uint pid);
                        ctrl.GetDisplayName(out string rawDisplayName);
                        ctrl.GetIconPath(out string rawIconPath);
                        ctrl.GetGroupingParam(out Guid groupingParam);
                        bool isSystemSounds = ctrl.IsSystemSoundsSession() == 0;

                        int processId = unchecked((int)pid);
                        if (processId > 0)
                        {
                            activePids.Add(processId);
                        }

                        var procInfo = processResolver.Resolve(processId, rawDisplayName, isSystemSounds);

                        float sVolume = 1f;
                        bool sMuted = false;
                        if (trackedSession.SimpleVolume != null)
                        {
                            trackedSession.SimpleVolume.GetMasterVolume(out sVolume);
                            trackedSession.SimpleVolume.GetMute(out sMuted);
                        }

                        string? persistedDeviceId = (!isSystemSounds && processId > 0 && policyBridge != null)
                            ? policyBridge.GetPersistedDefaultAudioEndpoint(pid, EDataFlow.Render, ERole.Multimedia)
                            : null;

                        result.Add(new AudioSessionSnapshot(
                            SessionId: sessionId ?? instanceId,
                            InstanceId: instanceId,
                            DeviceId: DeviceId,
                            ProcessId: processId,
                            DisplayName: procInfo.DisplayName,
                            ProcessName: procInfo.ProcessName,
                            ExecutablePath: procInfo.ExecutablePath,
                            IconPath: string.IsNullOrWhiteSpace(rawIconPath) ? null : rawIconPath,
                            IsSystemSounds: isSystemSounds,
                            Volume: Math.Clamp(sVolume, 0f, 1f),
                            IsMuted: sMuted,
                            State: (AudioSessionVisualState)state,
                            PersistedDeviceId: persistedDeviceId,
                            GroupingParam: groupingParam,
                            GroupedInstanceIds: new[] { instanceId },
                            GroupedProcessIds: processId > 0 ? new[] { processId } : Array.Empty<int>()));
                    }
                    catch
                    {
                        // Ignore broken session
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }

            // Cleanup expired / removed sessions
            var staleIds = Sessions.Keys.Where(id => !seenInstanceIds.Contains(id)).ToList();
            foreach (var staleId in staleIds)
            {
                if (Sessions.Remove(staleId, out var old))
                {
                    old.Dispose();
                }
            }

            // Group duplicate sessions from the same app (e.g. Discord/Chrome multi-process streams)
            var grouped = new List<AudioSessionSnapshot>(result.Count);
            foreach (var group in result.GroupBy(s =>
                s.IsSystemSounds
                    ? "__SYSTEM_SOUNDS__"
                    : !string.IsNullOrWhiteSpace(s.ExecutablePath)
                        ? s.ExecutablePath.ToLowerInvariant()
                        : $"{s.ProcessName.ToLowerInvariant()}|{s.GroupingParam}"))
            {
                var items = group.ToList();
                var primary = items.FirstOrDefault(x => x.State == AudioSessionVisualState.Active) ?? items[0];
                if (items.Count == 1)
                {
                    grouped.Add(primary);
                }
                else
                {
                    var allInstanceIds = items.Select(x => x.InstanceId).Distinct(StringComparer.Ordinal).ToList();
                    var allPids = items.Select(x => x.ProcessId).Where(p => p > 0).Distinct().ToList();
                    bool anyActive = items.Any(x => x.State == AudioSessionVisualState.Active);
                    bool allMuted = items.All(x => x.IsMuted);
                    string? persisted = items.Select(x => x.PersistedDeviceId).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

                    grouped.Add(primary with
                    {
                        State = anyActive ? AudioSessionVisualState.Active : primary.State,
                        IsMuted = allMuted,
                        PersistedDeviceId = persisted,
                        GroupedInstanceIds = allInstanceIds,
                        GroupedProcessIds = allPids
                    });
                }
            }

            // Sort: Active sessions first, System Sounds last, otherwise alphabetical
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
            }

            if (EndpointVolume != null)
            {
                try { Marshal.ReleaseComObject(EndpointVolume); } catch { }
                EndpointVolume = null;
            }

            if (MeterInfo != null)
            {
                try { Marshal.ReleaseComObject(MeterInfo); } catch { }
                MeterInfo = null;
            }

            if (SessionManager != null)
            {
                try { Marshal.ReleaseComObject(SessionManager); } catch { }
                SessionManager = null;
            }

            try { Marshal.ReleaseComObject(Device); } catch { }
        }
    }
}
