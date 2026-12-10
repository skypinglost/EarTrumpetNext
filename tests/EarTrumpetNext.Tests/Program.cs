using System.IO;
using System.Runtime.InteropServices;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.App.ViewModels;
using EarTrumpetNext.Audio;
using EarTrumpetNext.Audio.Interop;
using EarTrumpetNext.Audio.Models;
using EarTrumpetNext.Audio.Services;

namespace EarTrumpetNext.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main()
    {
        Run("H01: NOTIFYICONDATAW size matches full Windows SDK ABI", TestNotifyIconDataAbi);
        Run("H02: BITMAPV5HEADER size is 124 bytes and bV5Endpoints offset is 60", TestBitmapV5HeaderAbi);
        Run("L03: Device property callback matches exact PROPERTYKEY (FmtId + Pid)", TestPropertyKeyMatching);
        Run("M03/M04: Session grouping respects package, EXE, shared hosts, and unknown paths", TestSessionGroupingIdentity);
        Run("M04: Session group aggregation preserves unmuted truth and mixed route states", TestSessionGroupAggregation);
        Run("H04: Route targets distinguish Unknown, SystemDefault, CustomDevice, and Mixed", TestRouteTargetChecking);
        Run("H04: CanRoute is false when engine reports per-app routing unsupported", TestRoutingCapabilityGating);
        Run("H03: Failed mute/volume command surfaces error in FlyoutViewModel", TestCommandFailureSurfacing);
        Run("M04: Device session reconciliation keeps row identity across representative changes", TestStableGroupKeyReconciliation);
        Run("M09: SettingsService atomic save creates backup and recovers from corrupted JSON", TestSettingsAtomicBackupRecovery);
        Run("R11: SettingsService preserves good .bak across corrupt -> recover -> save -> corrupt cycle", TestSettingsPreservesBackupAcrossDoubleCorruption);
        Run("H04: AudioPolicyConfigBridge ExtractMmDeviceId parses WinRT device strings", TestExtractMmDeviceId);
        Run("R1: Fast-path session update rejected when group gained a new member", TestFastUpdateRejectsStaleGroupSubset);
        Run("R6: AudioEngine settles pre-StartAsync enqueued commands on DisposeAsync", TestDisposeBeforeStartCancelsQueuedCommands);
        Run("R7: Slider rapid volume drags coalesce to latest value", TestSliderVolumeCoalescing);
        Run("R8: Partial Unknown route state never promotes to SystemDefault or CustomDevice", TestPartialUnknownRouteAggregation);
        Run("R9: Non-system-sounds PID 0 never labeled System Sounds", TestNonSystemSoundsZeroPidNotMisnamed);
        Run("R13: Tray tooltip shows unavailable instead of 0% when IsVolumeAvailable is false", TestTrayTooltipUnavailableVolume);

        Console.WriteLine();
        Console.WriteLine($"Tests finished: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}");
            Console.WriteLine($"       {ex.Message}");
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message ?? "Assertion failed"}: expected <{expected}>, actual <{actual}>.");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void TestNotifyIconDataAbi()
    {
        int size = Marshal.SizeOf<TrayIconService.NotifyIconData>();
        int expected = IntPtr.Size == 8 ? 976 : 956;
        AssertEqual(expected, size, "NOTIFYICONDATAW struct size");
    }

    private static void TestBitmapV5HeaderAbi()
    {
        int size = Marshal.SizeOf<TrayIconService.BitmapV5Header>();
        int endpointsOffset = Marshal.OffsetOf<TrayIconService.BitmapV5Header>(nameof(TrayIconService.BitmapV5Header.BEndpoints)).ToInt32();
        AssertEqual(124, size, "BITMAPV5HEADER struct size");
        AssertEqual(60, endpointsOffset, "BITMAPV5HEADER.bV5Endpoints offset");
    }

    private static void TestPropertyKeyMatching()
    {
        AssertTrue(CoreAudioGuids.IsTrackedDeviceProperty(CoreAudioGuids.PkeyDeviceFriendlyName), "FriendlyName should match");
        AssertTrue(CoreAudioGuids.IsTrackedDeviceProperty(CoreAudioGuids.PkeyDeviceDesc), "DeviceDesc should match");
        AssertTrue(CoreAudioGuids.IsTrackedDeviceProperty(CoreAudioGuids.PkeyDeviceInterfaceFriendlyName), "InterfaceFriendlyName should match");
        AssertTrue(CoreAudioGuids.IsTrackedDeviceProperty(CoreAudioGuids.PkeyDeviceClassIconPath), "IconPath should match");

        // Same FmtId as FriendlyName, unrelated Pid -> must NOT match
        var unrelated = new PropertyKey(CoreAudioGuids.PkeyDeviceFriendlyName.FmtId, 999);
        AssertTrue(!CoreAudioGuids.IsTrackedDeviceProperty(unrelated), "Unrelated PID in same property set must not match");
    }

    private static void TestSessionGroupingIdentity()
    {
        var g1 = Guid.NewGuid();
        var sChrome1 = MakeSession("inst-1", 100, "Chrome", @"C:\Program Files\Chrome\chrome.exe", g1);
        var sChrome2 = MakeSession("inst-2", 101, "Chrome", @"C:\Program Files\Chrome\chrome.exe", Guid.NewGuid());
        AssertEqual(SessionGroupingHelper.ComputeGroupKey(sChrome1), SessionGroupingHelper.ComputeGroupKey(sChrome2), "Same EXE should merge");

        var sHost1 = MakeSession("inst-h1", 200, "Host1", @"C:\Windows\System32\svchost.exe", g1);
        var sHost2 = MakeSession("inst-h2", 201, "Host2", @"C:\Windows\System32\svchost.exe", g1);
        AssertTrue(SessionGroupingHelper.ComputeGroupKey(sHost1) != SessionGroupingHelper.ComputeGroupKey(sHost2), "Shared host svchost must not merge across PIDs");

        var sNoPath1 = MakeSession("inst-u1", 300, "Restricted", null, g1);
        var sNoPath2 = MakeSession("inst-u2", 301, "Restricted", null, g1);
        AssertTrue(SessionGroupingHelper.ComputeGroupKey(sNoPath1) != SessionGroupingHelper.ComputeGroupKey(sNoPath2), "Unknown path processes must not merge across PIDs");

        var sPkg1 = MakeSession("inst-p1", 400, "AppA", @"C:\Windows\System32\ApplicationFrameHost.exe", g1, packageFamilyName: "Vendor.AppA_123");
        var sPkg2 = MakeSession("inst-p2", 401, "AppA", @"C:\Windows\System32\ApplicationFrameHost.exe", Guid.NewGuid(), packageFamilyName: "Vendor.AppA_123");
        AssertEqual(SessionGroupingHelper.ComputeGroupKey(sPkg1), SessionGroupingHelper.ComputeGroupKey(sPkg2), "Same PackageFamilyName should merge");
    }

    private static void TestSessionGroupAggregation()
    {
        var s1 = MakeSession("inst-a", 10, "Browser", @"C:\Apps\browser.exe", Guid.Empty,
            volume: 0.2f, isMuted: true, state: AudioSessionVisualState.Active,
            routeState: PersistedRouteState.CustomDevice, persistedDeviceId: "dev-2");
        var s2 = MakeSession("inst-b", 11, "Browser", @"C:\Apps\browser.exe", Guid.Empty,
            volume: 0.8f, isMuted: false, state: AudioSessionVisualState.Active,
            routeState: PersistedRouteState.SystemDefault, persistedDeviceId: null);

        var grouped = SessionGroupingHelper.GroupAndSort(new[] { s1, s2 });
        AssertEqual(1, grouped.Count, "Expected single grouped row");

        var row = grouped[0];
        AssertTrue(!row.IsMuted, "Group must NOT be marked muted when a member is still unmuted");
        AssertTrue(row.HasMixedMute, "Group should flag HasMixedMute");
        AssertTrue(row.HasMixedVolume, "Group should flag HasMixedVolume");
        AssertEqual(0.8f, row.Volume, "Group volume should prefer active unmuted stream");
        AssertEqual(PersistedRouteState.Mixed, row.RouteState, "Mixed custom + default should report Mixed route state");
    }

    private static void TestRouteTargetChecking()
    {
        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true,
            MakeSession("inst-unknown", 50, "UnknownRoute", @"C:\a.exe", Guid.Empty, routeState: PersistedRouteState.Unknown),
            MakeSession("inst-default", 51, "DefaultRoute", @"C:\b.exe", Guid.Empty, routeState: PersistedRouteState.SystemDefault),
            MakeSession("inst-custom", 52, "CustomRoute", @"C:\c.exe", Guid.Empty, routeState: PersistedRouteState.CustomDevice, persistedDeviceId: "dev-1")));

        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var dev = vm.AllDevices[0];

            var unknownVm = dev.Sessions.Single(s => s.DisplayName == "UnknownRoute");
            var unknownTargets = vm.BuildRouteTargets(unknownVm);
            AssertTrue(!unknownTargets[0].IsCurrent, "Unknown route state must NOT check SystemDefault");

            var defaultVm = dev.Sessions.Single(s => s.DisplayName == "DefaultRoute");
            var defaultTargets = vm.BuildRouteTargets(defaultVm);
            AssertTrue(defaultTargets[0].IsCurrent, "SystemDefault route state should check SystemDefault");

            var customVm = dev.Sessions.Single(s => s.DisplayName == "CustomRoute");
            var customTargets = vm.BuildRouteTargets(customVm);
            AssertTrue(!customTargets[0].IsCurrent, "CustomDevice should not check SystemDefault");
            AssertTrue(customTargets[1].IsCurrent, "CustomDevice should check matching device");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestRoutingCapabilityGating()
    {
        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: false,
            MakeSession("inst-1", 60, "Music", @"C:\music.exe", Guid.Empty)));
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var session = vm.AllDevices[0].Sessions[0];
            AssertTrue(!session.CanRoute, "CanRoute must be false when per-app routing factory is unsupported");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestCommandFailureSurfacing()
    {
        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true,
            MakeSession("inst-1", 70, "Player", @"C:\player.exe", Guid.Empty)))
        {
            NextCommandResult = AudioCommandResult.Partial(unchecked((int)0x80070005), "应用组内仅 1/2 个音频流静音生效")
        };

        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var session = vm.AllDevices[0].Sessions[0];
            session.IsMuted = true;
            // FakeAudioEngine returns completed task synchronously, so StatusMessage updates immediately
            AssertTrue(vm.HasStatusMessage, "Partial mute failure should surface status banner");
            AssertTrue(vm.StatusMessage!.Contains("1/2"), "Status message should include partial failure detail");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestStableGroupKeyReconciliation()
    {
        var s1Active = MakeSession("inst-1", 80, "App", @"C:\app.exe", Guid.Empty, state: AudioSessionVisualState.Active);
        var s2Inactive = MakeSession("inst-2", 81, "App", @"C:\app.exe", Guid.Empty, state: AudioSessionVisualState.Inactive);
        var grouped1 = SessionGroupingHelper.GroupAndSort(new[] { s1Active, s2Inactive });

        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true, grouped1.ToArray()));
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var originalRow = vm.AllDevices[0].Sessions[0];

            // Representative flips from inst-1 to inst-2
            var s1Inactive = s1Active with { State = AudioSessionVisualState.Inactive };
            var s2Active = s2Inactive with { State = AudioSessionVisualState.Active };
            var grouped2 = SessionGroupingHelper.GroupAndSort(new[] { s1Inactive, s2Active });

            vm.AllDevices[0].UpdateFrom(MakeState(isRoutingSupported: true, grouped2.ToArray()).Devices[0], true);
            var updatedRow = vm.AllDevices[0].Sessions[0];

            AssertTrue(ReferenceEquals(originalRow, updatedRow), "Session row VM must be reused via stable GroupKey");
            AssertEqual("inst-2", updatedRow.InstanceId, "Representative InstanceId should update in place");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestSettingsAtomicBackupRecovery()
    {
        var settings = CreateTempSettings(out var tempDir, out var settingsPath);
        try
        {
            settings.Current.ShowPeakMeters = false;
            settings.Current.HiddenDeviceIds.Add("dev-hidden-1");
            settings.Save();

            // Second save creates .bak with the previous valid state
            settings.Current.ShowInactiveSessions = false;
            settings.Save();

            // Corrupt main settings.json
            File.WriteAllText(settingsPath, "{ corrupted json !!!");

            var reloaded = new SettingsService(settingsPath, enableRegistrySync: false);
            AssertTrue(!reloaded.Current.ShowPeakMeters, "Should recover ShowPeakMeters=false from .bak");
            AssertTrue(reloaded.IsDeviceHidden("dev-hidden-1"), "Should recover hidden device from .bak");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestExtractMmDeviceId()
    {
        string raw = @"\\?\SWD#MMDEVAPI#{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        AssertEqual("{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}", AudioPolicyConfigBridge.ExtractMmDeviceId(raw));
    }

    private static void TestSettingsPreservesBackupAcrossDoubleCorruption()
    {
        var settings = CreateTempSettings(out var tempDir, out var settingsPath);
        try
        {
            // Save v1
            settings.Current.ShowPeakMeters = false;
            settings.Current.HiddenDeviceIds.Add("dev-v1");
            AssertTrue(settings.Save(), "v1 save should succeed");

            // Save v2 -> rotates v1 into .bak
            settings.Current.ShowInactiveSessions = false;
            AssertTrue(settings.Save(), "v2 save should succeed");

            // Corrupt main file
            File.WriteAllText(settingsPath, "{ broken-1");

            // Reload recovers v1 from .bak
            var recovered = new SettingsService(settingsPath, enableRegistrySync: false);
            AssertTrue(!recovered.Current.ShowPeakMeters, "Should recover v1 from .bak");

            // Save v3: must NOT overwrite .bak with broken-1
            recovered.Current.SyncCommunicationsDevice = false;
            AssertTrue(recovered.Save(), "v3 save should succeed");

            // Corrupt main file a second time
            File.WriteAllText(settingsPath, "{ broken-2");

            // Reload must still recover valid backup (v1) instead of broken-1
            var recoveredAgain = new SettingsService(settingsPath, enableRegistrySync: false);
            AssertTrue(!recoveredAgain.Current.ShowPeakMeters, "Backup must remain valid after recovery save");
            AssertTrue(recoveredAgain.IsDeviceHidden("dev-v1"), "Backup hidden device must survive double corruption");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestFastUpdateRejectsStaleGroupSubset()
    {
        var sA = MakeSession("inst-A", 100, "Browser", @"C:\browser.exe", Guid.Empty);
        var sB = MakeSession("inst-B", 101, "Browser", @"C:\browser.exe", Guid.Empty);
        var grouped = SessionGroupingHelper.GroupAndSort(new[] { sA, sB });
        var state = MakeState(isRoutingSupported: true, grouped.ToArray());

        // Stale UI request only targeting {A} while group is now {A, B} -> must reject fast update
        var staleSubset = new HashSet<string>(new[] { "inst-A" }, StringComparer.Ordinal);
        AssertTrue(!AudioEngine.CanFastUpdateSessionGroup(state, "dev-1", staleSubset),
            "Fast update must be rejected when request is only a subset of the current group");

        // Exact full group {A, B} -> fast update allowed
        var fullSet = new HashSet<string>(new[] { "inst-A", "inst-B" }, StringComparer.Ordinal);
        AssertTrue(AudioEngine.CanFastUpdateSessionGroup(state, "dev-1", fullSet),
            "Fast update should be allowed when request exactly matches current group");
    }

    private static void TestDisposeBeforeStartCancelsQueuedCommands()
    {
        var engine = new AudioEngine();
        var refreshTask = engine.RefreshAsync();
        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();

        AssertTrue(refreshTask.IsCompleted, "Pre-StartAsync command must settle on DisposeAsync");
        AssertTrue(refreshTask.IsCanceled, "Pre-StartAsync command should be canceled when worker never started");
    }

    private static void TestSliderVolumeCoalescing()
    {
        var gate = new TaskCompletionSource<AudioCommandResult>();
        var recordedVolumes = new List<float>();
        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true,
            MakeSession("inst-1", 90, "App", @"C:\app.exe", Guid.Empty)))
        {
            OnSetSessionVolume = v =>
            {
                recordedVolumes.Add(v);
                return recordedVolumes.Count == 1 ? gate.Task : Task.FromResult(AudioCommandResult.Ok());
            }
        };

        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var session = vm.AllDevices[0].Sessions[0];

            // Rapidly drag across 4 values while first call is in flight
            session.VolumePercent = 20;
            session.VolumePercent = 40;
            session.VolumePercent = 60;
            session.VolumePercent = 80;

            AssertEqual(1, recordedVolumes.Count, "Only first write should be in flight during drag");
            gate.SetResult(AudioCommandResult.Ok());

            // Drain continuation synchronously (RunContinuationsAsynchronously=false on default TCS)
            AssertEqual(2, recordedVolumes.Count, "Intermediate values 40 and 60 should be coalesced");
            AssertEqual(0.2f, recordedVolumes[0], "First value");
            AssertEqual(0.8f, recordedVolumes[1], "Final value must be delivered");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestPartialUnknownRouteAggregation()
    {
        var sUnknown = MakeSession("inst-1", 10, "App", @"C:\app.exe", Guid.Empty, routeState: PersistedRouteState.Unknown);
        var sDefault = MakeSession("inst-2", 11, "App", @"C:\app.exe", Guid.Empty, routeState: PersistedRouteState.SystemDefault);
        var grouped1 = SessionGroupingHelper.GroupAndSort(new[] { sUnknown, sDefault });
        AssertEqual(PersistedRouteState.Mixed, grouped1[0].RouteState, "{Unknown, SystemDefault} must aggregate to Mixed");

        var sCustom = MakeSession("inst-3", 12, "App", @"C:\app.exe", Guid.Empty, routeState: PersistedRouteState.CustomDevice, persistedDeviceId: "dev-1");
        var grouped2 = SessionGroupingHelper.GroupAndSort(new[] { sUnknown, sCustom });
        AssertEqual(PersistedRouteState.Mixed, grouped2[0].RouteState, "{Unknown, Custom} must aggregate to Mixed");
    }

    private static void TestNonSystemSoundsZeroPidNotMisnamed()
    {
        var resolver = new ProcessInfoResolver();
        var named = resolver.Resolve(0, "MultiProcessStream", isSystemSounds: false);
        AssertEqual("MultiProcessStream", named.DisplayName, "Non-system-sounds PID 0 should preserve session name");

        var unnamed = resolver.Resolve(0, null, isSystemSounds: false);
        AssertEqual("未知应用", unnamed.DisplayName, "Unnamed non-system-sounds PID 0 must not be named 系统声音");

        var sys = resolver.Resolve(0, null, isSystemSounds: true);
        AssertEqual("系统声音", sys.DisplayName, "True system sounds session should still be named 系统声音");
    }

    private static void TestTrayTooltipUnavailableVolume()
    {
        var dev = new AudioDeviceSnapshot(
            DeviceId: "dev-1",
            FriendlyName: "Bluetooth Headset",
            ShortName: "BT",
            Description: "",
            IconPath: null,
            Volume: 0f,
            IsMuted: false,
            IsDefaultMultimedia: true,
            IsDefaultCommunications: false,
            IsActive: true,
            Sessions: Array.Empty<AudioSessionSnapshot>(),
            IsVolumeAvailable: false);

        string tip = EarTrumpetNext.App.App.FormatTrayTooltip(dev);
        AssertEqual("Bluetooth Headset: 音量不可用", tip, "Unavailable volume must not display 0%");
    }

    private static SettingsService CreateTempSettings(out string tempDir) => CreateTempSettings(out tempDir, out _);

    private static SettingsService CreateTempSettings(out string tempDir, out string settingsPath)
    {
        tempDir = Path.Combine(Path.GetTempPath(), "EarTrumpetNextTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        settingsPath = Path.Combine(tempDir, "settings.json");
        return new SettingsService(settingsPath, enableRegistrySync: false);
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static AudioSessionSnapshot MakeSession(
        string instanceId,
        int pid,
        string displayName,
        string? exePath,
        Guid groupingParam,
        float volume = 0.5f,
        bool isMuted = false,
        AudioSessionVisualState state = AudioSessionVisualState.Active,
        PersistedRouteState routeState = PersistedRouteState.SystemDefault,
        string? persistedDeviceId = null,
        string? packageFamilyName = null)
    {
        var snap = new AudioSessionSnapshot(
            SessionId: instanceId,
            InstanceId: instanceId,
            DeviceId: "dev-1",
            ProcessId: pid,
            DisplayName: displayName,
            ProcessName: displayName,
            ExecutablePath: exePath,
            IconPath: null,
            IsSystemSounds: false,
            Volume: volume,
            IsMuted: isMuted,
            State: state,
            PersistedDeviceId: persistedDeviceId,
            GroupingParam: groupingParam,
            GroupedInstanceIds: new[] { instanceId },
            GroupedProcessIds: pid > 0 ? new[] { pid } : Array.Empty<int>(),
            GroupKey: string.Empty,
            RouteState: routeState,
            HasMixedVolume: false,
            HasMixedMute: false,
            PackageFamilyName: packageFamilyName);

        return snap with { GroupKey = SessionGroupingHelper.ComputeGroupKey(snap) };
    }

    private static AudioStateSnapshot MakeState(bool isRoutingSupported, params AudioSessionSnapshot[] sessions)
    {
        var dev = new AudioDeviceSnapshot(
            DeviceId: "dev-1",
            FriendlyName: "Speakers (Test)",
            ShortName: "Speakers",
            Description: "Test Device",
            IconPath: null,
            Volume: 0.75f,
            IsMuted: false,
            IsDefaultMultimedia: true,
            IsDefaultCommunications: true,
            IsActive: true,
            Sessions: sessions,
            IsVolumeAvailable: true);

        return new AudioStateSnapshot(
            Version: 1,
            Timestamp: DateTimeOffset.UtcNow,
            IsConnected: true,
            ErrorMessage: null,
            DefaultMultimediaDeviceId: "dev-1",
            DefaultCommunicationsDeviceId: "dev-1",
            Devices: new[] { dev },
            IsPerAppRoutingSupported: isRoutingSupported,
            PerAppRoutingInitHResult: isRoutingSupported ? 0 : unchecked((int)0x80004001));
    }

    private sealed class FakeAudioEngine(AudioStateSnapshot initial) : IAudioEngine
    {
        public AudioStateSnapshot CurrentState { get; private set; } = initial;
        public AudioCommandResult NextCommandResult { get; set; } = AudioCommandResult.Ok();
        public Func<float, Task<AudioCommandResult>>? OnSetSessionVolume { get; set; }

        public event EventHandler<AudioStateSnapshot>? StateChanged { add { } remove { } }
        public event EventHandler<AudioPeakSnapshot>? PeaksUpdated { add { } remove { } }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task<AudioCommandResult> SetDeviceVolumeAsync(string deviceId, float volume) => Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetDeviceMuteAsync(string deviceId, bool isMuted) => Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true) => Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetSessionVolumeAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, float volume)
            => OnSetSessionVolume != null ? OnSetSessionVolume(volume) : Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetSessionMuteAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, bool isMuted) => Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> RouteProcessesToDeviceAsync(IReadOnlyList<int> processIds, string? targetDeviceId, bool includeCommunications = true, IReadOnlyList<string>? expectedInstanceIds = null) => Task.FromResult(NextCommandResult);
        public void SetPeakMeteringEnabled(bool enabled) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
