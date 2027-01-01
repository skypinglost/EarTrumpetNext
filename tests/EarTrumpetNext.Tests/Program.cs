using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using EarTrumpetNext.App.Services;
using EarTrumpetNext.App.ViewModels;
using EarTrumpetNext.App.Views;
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
        Run("F1/F2: Incomplete session enumeration preserves full group and notification session lifecycle", TestF1F2IncompleteEnumerationAndNotificationSessionLifecycle);
        Run("F5: Repeated global notification registration failures back off without tearing down active devices/sessions", TestF5NotificationBackoffWithoutTeardown);
        Run("F4: Endpoint volume failure repairs in-place without destroying healthy sessions", TestF4EndpointVolumeFailurePreservesHealthySessions);
        Run("F3/F6: PID reuse and multi-process sessions are blocked from routing and invalid PID 0 counts in denominator", TestF3F6PidReuseMultiProcessAndInvalidPidRouting);
        Run("F7: Incomplete device enumeration recomputes default flags and prevents dual defaults", TestF7IncompleteDeviceEnumerationNoDualDefaults);
        Run("F8: Unavailable session volume displays '--' and partial mute group never reports muted", TestF8UnavailableVolumeAndPartialMuteGroup);
        Run("F9: Slider drag resists stale snapshot rollback and preserves captured group IDs during drain", TestF9SliderStaleReceiptAndCapturedGroupDrain);
        Run("F10: Concurrent AudioEngine.DisposeAsync calls all complete cleanly without exceptions", TestF10ConcurrentDisposeAsync);
        Run("F11: SettingsService.Save returns false when startup registry write succeeds but read-back fails", TestF11SettingsSaveReadBackFailureReturnsFalse);
        Run("F12: Shared EXE empty-icon rows adopt cached or asynchronously loaded icon", TestF12SharedExeIconCacheAdoption);
        Run("AppIconCache: Failures back off, stop after three retries and reset on success", TestIconRetryBackoff);
        Run("AppIconCache: Negative hits do not refresh LRU position", TestNegativeIconEviction);
        Run("ShellFallbackStaWorker: STA reuse, failure isolation and idle restart", TestShellFallbackStaWorker);
        Run("F13: FlyoutPositioner.ComputeLayoutBounds clamps dimensions for tiny work areas", TestF13FlyoutPositionerSmallScreenBounds);
        Run("N1: Transient GetProcessId failure preserves trusted raw session baseline and group", TestN1TransientGetProcessIdPreservesBaseline);
        Run("N2: Notification session survives 4+ transient E_FAILs and cleans up on OnStateChanged(Expired)", TestN2NotificationSessionTransientSurvivalAndExpiredCallback);
        Run("N3: Same-RCW in-place repair balances COM release calls on both failure and replacement", TestN3SameRcwRepairBalancesComReleases);
        Run("N4: Routing skips session when GetState returns ordinary E_FAIL", TestN4RoutingSkipsUnverifiedSessionState);
        Run("N5: Explicit device removal is consumed even when EnumAudioEndpoints fails", TestN5ExplicitRemovalConsumedOnFullEnumFailure);
        Run("N6: Saving unrelated setting after initial startup registry read failure never writes registry", TestN6UnrelatedSaveAfterRegistryReadFailureDoesNotWriteStartup);
        Run("N7: New device with initial endpoint activation failure schedules repair and recovers", TestN7InitialActivationFailureSchedulesRepair);
        Run("M1: Re-activated device is not evicted by stale removal marker during EnumAudioEndpoints failure", TestM1ReactivatedDeviceNotEvictedOnEnumFailure);
        Run("M2: Failed callback unregister avoids duplicate subscription and retains credential for retry", TestM2FailedUnregisterAvoidsDuplicatesAndRetries);
        Run("M3: Transient GetProcessId + GetMute failure reports IsMuteAvailable=false instead of stale true", TestM3TransientPidAndMuteFailureDoesNotReportAvailable);
        Run("M4: Single session GetProcessId failure does not block pruning of other disappeared sessions", TestM4SinglePidFailureDoesNotBlockUnrelatedPruning);
        Run("R14: StateChanged subscriber exception does not kill worker, poison writes, or dispatch after dispose", TestR14StateChangedExceptionIsolationAndDisposeGuard);
        Run("R15: IAudioSessionEvents with IntPtr.Zero EventContext does not throw NRE and triggers refresh", TestR15SessionEventsNullContextTriggersRefresh);
        Run("R16: SanitizeScalar and AudioEngine reject NaN/Infinity and null collections safely", TestR16SanitizeScalarNonFiniteAndNullCollectionGuards);
        Run("R17: SetDefaultDeviceAsync rejects null/empty/whitespace deviceId with EInvalidArg", TestR17SetDefaultDeviceRejectsBlankDeviceId);
        Run("R18: ProcessInfoResolver skips zero-tick cache and isolates session DisplayName per session", TestR18ProcessInfoResolverCacheAndDisplayNameIsolation);
        Run("R19: Device/Session mute failure rolls back UI IsMuted to snapshot and reports error", TestR19MuteFailureRollsBackUiAndReportsError);
        Run("R20: FlyoutViewModel/AudioDeviceViewModel tolerate duplicate keys and guard post-Dispose callbacks", TestR20DuplicateKeysAndDisposeCallbackGuards);
        Run("R21: SettingsService disk write failure rolls back Current and suppresses SettingsChanged", TestR21SettingsSaveFailureRollsBackAndSuppressesEvent);
        Run("ThemeService: Coalesces preference dispatches, allows mid-reload follow-up, and guards Dispose", TestThemeServiceCoalescing);
        Run("ThemeService: ShouldReloadTheme forces initial apply, suppresses no-ops, and detects single-field changes", TestThemeServiceChangeDetection);
        Run("ThemeService: Theme XAML dictionaries declare po:Freeze on all SolidColorBrush resources", TestThemeDictionariesFreezeBrushesInXaml);
        Run("ThemeService: FreezeFreezableResources freezes mutable brushes and preserves frozen/non-Freezable entries", TestThemeServiceFreezeFreezableResources);
        Run("FlyoutWindow: Defers hidden backdrop updates until ShowFlyout and clears dirty flag on SourceInitialized", TestFlyoutWindowDeferredBackdropStateTransitions);
        Run("AudioEngine: Retry delay doubles and caps without integer overflow", TestRetryDelayBackoff);
        Run("AudioEngine: Hidden session callbacks release on the worker and wake on open", TestHiddenSessionCallbackGate);
        Run("AudioEngine: Visible muted groups inherit mute during enumeration", TestMutedGroupInheritanceDuringRefresh);
        Run("AudioEngine: Hidden muted groups mute notification sessions without rebuilding", TestHiddenMutedGroupSessionCallback);
        Run("AudioEngine: External unmute clears the group lock in visible and hidden states", TestExternalUnmuteClearsMutedGroup);
        Run("AudioEngine: Startup muted baseline protects later sessions", TestStartupMutedBaselineInheritance);
        Run("AudioEngine: Explicit group unmute permits later sessions", TestExplicitGroupUnmuteInheritance);
        Run("AudioEngine: Muting a stale group subset covers all live members", TestMutedGroupSubsetCoversLiveMembers);
        Run("FlyoutViewModel: Hidden state changes apply only when opened", TestHiddenFlyoutDeferredRefresh);
        Run("AudioEngine: Peak reads are scoped by device and instance", TestPeakScopes);
        Run("AudioEngine: Empty targets, unrestricted sampling and silent frames", TestPeakFrames);
        Run("AudioEngine: Peak deadband suppresses jitter and emits immutable plain Dictionary snapshots", TestPeakDeadbandAndPlainSnapshots);
        Run("AudioEngine: Peak timer pauses on empty targets and resumes without redundant clear work", TestPeakTimerPauseAndResumeOnEmptyTargets);
        Run("PeakLevel: Quantized changes and exact zero", TestPeakQuantization);
        Run("FlyoutViewModel: Meter targets follow visible, active rows", TestFlyoutPeakTargets);
        Run("FlyoutViewModel: Steady-state volume ticks suppress redundant notifications and target rebuilds", TestSteadyStateVolumeSnapshotsSuppressRedundantNotificationsAndPeakTargetRebuilds);
        Run("FlyoutViewModel: Membership, visibility, and lifecycle changes update targets and empty state", TestMembershipVisibilityAndFlyoutLifecycleUpdateTargetsAndEmptyState);
        Run("AudioDeviceViewModel: ReferenceEquals short-circuit preserves pending icon retry and volume push resync", TestReferenceEqualsShortCircuitPreservesPendingIconRetryAndVolumeSync);
        Run("AudioDeviceViewModel: Collapsed devices defer ExpandedSessions and release ItemsControl items on collapse", TestDeferredExpandedSessionsAndItemsControlBinding);
        Run("FlyoutPositioner: ApplyLayoutBounds skips no-op updates and clamps Window bounds safely", TestFlyoutPositionerApplyLayoutBounds);
        Run("FlyoutWindow: ShowFlyout suppresses in-flight SizeChanged and skips no-op deferred reposition", TestFlyoutWindowOpenLayoutCoalescing);
        Run("TrayIconService: IconHandleCache reuses 8 state handles, retries zero handles, and disposes idempotently", TestTrayIconHandleCache);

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

    private static void TestTrayIconHandleCache()
    {
        var createdKeys = new List<(int Bucket, bool IsLight)>();
        var destroyedHandles = new List<IntPtr>();
        var expectedHandles = new Dictionary<(int Bucket, bool IsLight), IntPtr>();
        int nextHandle = 100;
        bool failNextBucket2Light = true;

        var cache = new TrayIconService.IconHandleCache(
            createIcon: (bucket, isLight) =>
            {
                createdKeys.Add((bucket, isLight));
                if (bucket == 2 && isLight && failNextBucket2Light)
                {
                    failNextBucket2Light = false;
                    return IntPtr.Zero;
                }

                return new IntPtr(nextHandle++);
            },
            destroyIcon: handle => destroyedHandles.Add(handle));

        // Failed creation must return IntPtr.Zero and not be cached
        AssertEqual(IntPtr.Zero, cache.GetOrCreate(2, isLightTaskbar: true), "Initial failed creation should return IntPtr.Zero");
        AssertEqual(1, createdKeys.Count, "Failed creation should invoke creator once");

        // All 8 (bucket, isLightTaskbar) combinations should map to unique slots and handles
        var seenIndices = new HashSet<int>();
        foreach (bool isLight in new[] { false, true })
        {
            for (int bucket = 0; bucket < 4; bucket++)
            {
                int slot = TrayIconService.IconHandleCache.GetSlotIndex(bucket, isLight);
                AssertTrue(seenIndices.Add(slot), $"Slot index {slot} should be unique");

                IntPtr handle = cache.GetOrCreate(bucket, isLight);
                AssertTrue(handle != IntPtr.Zero, $"Handle for bucket {bucket} (light={isLight}) should be non-zero");
                expectedHandles[(bucket, isLight)] = handle;
            }
        }

        AssertEqual(8, seenIndices.Count, "All 8 slots should be covered");
        AssertEqual(8, expectedHandles.Values.Distinct().Count(), "All 8 keys should produce distinct handles");
        AssertEqual(9, createdKeys.Count, "1 initial failure + 8 successful creations");

        // Cache hits should reuse existing handles without invoking creator again
        foreach (var ((bucket, isLight), expectedHandle) in expectedHandles)
        {
            AssertEqual(expectedHandle, cache.GetOrCreate(bucket, isLight), $"Cache hit for bucket {bucket} (light={isLight})");
        }
        AssertEqual(9, createdKeys.Count, "Cache hits must not invoke creator");
        AssertEqual(0, destroyedHandles.Count, "Switching handles must not destroy cached icons before Dispose");

        // Out-of-range buckets should throw ArgumentOutOfRangeException
        foreach (int invalidBucket in new[] { -1, 4 })
        {
            bool threw = false;
            try
            {
                cache.GetOrCreate(invalidBucket, isLightTaskbar: false);
            }
            catch (ArgumentOutOfRangeException)
            {
                threw = true;
            }
            AssertTrue(threw, $"Bucket {invalidBucket} should throw ArgumentOutOfRangeException");
        }

        // First Dispose destroys each cached handle once; second Dispose is idempotent
        cache.Dispose();
        AssertEqual(8, destroyedHandles.Count, "Dispose should destroy all 8 cached handles");
        AssertTrue(destroyedHandles.All(h => h != IntPtr.Zero), "Dispose must never destroy IntPtr.Zero");
        AssertEqual(8, destroyedHandles.Distinct().Count(), "Each cached handle should be destroyed once");
        foreach (IntPtr expected in expectedHandles.Values)
        {
            AssertTrue(destroyedHandles.Contains(expected), $"Expected handle {expected} to be destroyed");
        }

        cache.Dispose();
        AssertEqual(8, destroyedHandles.Count, "Repeated Dispose must not double-destroy handles");

        // Post-dispose lookups return IntPtr.Zero without creating new handles
        AssertEqual(IntPtr.Zero, cache.GetOrCreate(0, isLightTaskbar: false), "GetOrCreate after Dispose should return IntPtr.Zero");
        AssertEqual(9, createdKeys.Count, "GetOrCreate after Dispose must not invoke creator");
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

    private static void TestF1F2IncompleteEnumerationAndNotificationSessionLifecycle()
    {
        const int eFail = unchecked((int)0x80004005);
        var groupAB = new Guid("11111111-2222-3333-4444-555555555555");
        var groupC = new Guid("66666666-7777-8888-9999-AAAAAAAAAAAA");

        var sessionA = new FakeAudioSessionControl("inst-A", 999_001, "AppAB", groupAB, volume: 0.6f);
        var sessionB = new FakeAudioSessionControl("inst-B", 999_001, "AppAB", groupAB, volume: 0.6f);
        var sessionC = new FakeAudioSessionControl("inst-C", 999_003, "AppC", groupC, volume: 0.5f);

        var sessionManager = new FakeAudioSessionManager2();
        sessionManager.SetSessions(sessionA, sessionB);

        var device = new FakeMMDevice("dev-1", sessionManager: sessionManager);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(device);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();

            // 1. Initial complete enumeration: A + B form a single group
            var dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertEqual(1, dev1.Sessions.Count, "A and B should initially form one grouped row");
            AssertEqual(2, dev1.Sessions[0].GroupedInstanceIds.Count, "Initial group should contain A and B");
            AssertTrue(dev1.Sessions[0].GroupedInstanceIds.Contains("inst-A") && dev1.Sessions[0].GroupedInstanceIds.Contains("inst-B"),
                "Initial group must contain both inst-A and inst-B");
            AssertTrue(sessionManager.RegisteredNotification != null, "Session notification callback should be registered");

            // 2. Next round: B's GetState fails transiently -> incomplete enumeration must retain A + B group
            sessionB.GetStateHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult();

            dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertEqual(1, dev1.Sessions.Count, "Incomplete enumeration must preserve grouped row");
            AssertEqual(2, dev1.Sessions[0].GroupedInstanceIds.Count, "Incomplete enumeration must not drop member B");
            AssertTrue(dev1.Sessions[0].GroupedInstanceIds.Contains("inst-A") && dev1.Sessions[0].GroupedInstanceIds.Contains("inst-B"),
                "Group must still contain both inst-A and inst-B after transient B failure");
            AssertEqual(0, sessionB.UnregisterCount, "Transient failure must not dispose session B");

            // 3. Add session C only via OnSessionCreated (absent from enumerator list)
            sessionB.GetStateHResult = 0;
            sessionManager.NotifySessionCreated(sessionC);
            engine.RefreshAsync().GetAwaiter().GetResult();

            dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertTrue(dev1.Sessions.Any(s => s.GroupedInstanceIds.Contains("inst-C")),
                "Notification-created session C should appear in snapshot even when absent from enumerator");
            AssertEqual(1, sessionC.RegisterCount, "Session C should register session events");

            // 4. Single transient GetState failure on C must NOT prematurely clear C
            sessionC.GetStateHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult();

            dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertTrue(dev1.Sessions.Any(s => s.GroupedInstanceIds.Contains("inst-C")),
                "Single transient GetState failure must not clear notification-created session C");
            AssertEqual(0, sessionC.UnregisterCount, "Session C must not be unregistered after one transient failure");

            // 5. Trigger OnSessionDisconnected on C while this round's enumeration is incomplete (B fails GetState)
            sessionB.GetStateHResult = eFail;
            sessionC.NotifyDisconnected(AudioSessionDisconnectReason.SessionDisconnected);
            engine.RefreshAsync().GetAwaiter().GetResult();

            dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertTrue(!dev1.Sessions.Any(s => s.GroupedInstanceIds.Contains("inst-C")),
                "Disconnected session C must be cleaned up immediately even during incomplete enumeration");
            AssertEqual(1, sessionC.UnregisterCount, "Disconnected session C must be unregistered and disposed");
            var groupRow = dev1.Sessions.Single();
            AssertTrue(groupRow.GroupedInstanceIds.Contains("inst-A") && groupRow.GroupedInstanceIds.Contains("inst-B"),
                "A + B group must remain intact while disconnected C is cleaned up");

            // 6. Restore complete enumeration and verify exact member convergence
            sessionB.GetStateHResult = 0;
            engine.RefreshAsync().GetAwaiter().GetResult();
            dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertEqual(1, dev1.Sessions.Count, "Should converge to single A+B group");
            AssertEqual(2, dev1.Sessions[0].GroupedInstanceIds.Count, "A+B group should have exact 2 members");

            sessionManager.SetSessions(sessionA);
            engine.RefreshAsync().GetAwaiter().GetResult();
            dev1 = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            AssertEqual(1, dev1.Sessions.Count, "Should converge to single session row");
            AssertEqual(1, dev1.Sessions[0].GroupedInstanceIds.Count, "Complete enumeration without B should converge to {A}");
            AssertEqual("inst-A", dev1.Sessions[0].GroupedInstanceIds[0], "Remaining member must be inst-A");
            AssertEqual(1, sessionB.UnregisterCount, "Removed session B should be cleanly unregistered after complete enumeration");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestRetryDelayBackoff()
    {
        AssertEqual(250, AudioEngine.ComputeRetryDelayMs(1, 250));
        AssertEqual(500, AudioEngine.ComputeRetryDelayMs(2, 250));
        AssertEqual(1_000, AudioEngine.ComputeRetryDelayMs(3, 250));
        AssertEqual(30_000, AudioEngine.ComputeRetryDelayMs(20, 250));
        AssertEqual(30_000, AudioEngine.ComputeRetryDelayMs(2, int.MaxValue));
        AssertEqual(0, AudioEngine.ComputeRetryDelayMs(1, 0));
    }

    private static void TestHiddenSessionCallbackGate()
    {
        var session = new FakeAudioSessionControl("hidden-inst", 7001, "Hidden player", Guid.NewGuid());
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(session);
        var device = new FakeMMDevice("dev-hidden", sessionManager: manager);
        var defaultDevice = new FakeMMDevice("dev-default");
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-default",
            DefaultCommunicationsDeviceId = "dev-default"
        };
        enumerator.Devices.Add(device);
        enumerator.Devices.Add(defaultDevice);

        int releaseThreadId = 0;
        int stateChanges = 0;
        var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000,
            onReleaseComObject: _ =>
            {
                releaseThreadId = Environment.CurrentManagedThreadId;
                released.TrySetResult(true);
            });
        engine.StateChanged += (_, _) => Interlocked.Increment(ref stateChanges);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            int baselineStateChanges = Volatile.Read(ref stateChanges);
            engine.SetFlyoutVisible(false);
            manager.NotifySessionCreated(session);
            device.EndpointVolume.NotifyExternalChange();
            AssertTrue(released.Task.Wait(TimeSpan.FromSeconds(2)),
                "Hidden OnSessionCreated must release the COM reference");
            AssertTrue(releaseThreadId != Environment.CurrentManagedThreadId,
                "Hidden OnSessionCreated release must run on the audio worker");
            Thread.Sleep(100);
            AssertEqual(baselineStateChanges, Volatile.Read(ref stateChanges),
                "Hidden non-default callbacks must not rebuild immediately");

            engine.SetFlyoutVisible(true);
            AssertTrue(SpinWait.SpinUntil(
                () => engine.CurrentState.Devices.Count == 2 &&
                    engine.CurrentState.Devices.Any(d =>
                        d.DeviceId == "dev-hidden" && d.Sessions.Count == 1),
                TimeSpan.FromSeconds(2)),
                "Opening the flyout must consume hidden dirty state");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestMutedGroupInheritanceDuringRefresh()
    {
        Guid grouping = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var sessionA = new FakeAudioSessionControl("visible-a", 7010, "Visible player", grouping);
        var sessionB = new FakeAudioSessionControl("visible-b", 7010, "Visible player", grouping);
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(sessionA);
        var (engine, _) = CreateSessionTestEngine(manager);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            var muteResult = engine.SetSessionMuteAsync("dev-1", new[] { sessionA.InstanceId }, true)
                .GetAwaiter().GetResult();
            AssertTrue(muteResult.Succeeded, "Visible group mute must succeed");

            manager.SetSessions(sessionA, sessionB);
            engine.RefreshAsync().GetAwaiter().GetResult();

            AssertTrue(sessionB.Muted, "A newly enumerated group member must inherit mute");
            AssertFullyMutedGroup(engine, sessionA.InstanceId, sessionB.InstanceId);
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestHiddenMutedGroupSessionCallback()
    {
        Guid grouping = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var sessionA = new FakeAudioSessionControl("hidden-muted-a", 7011, "Hidden player", grouping);
        var sessionB = new FakeAudioSessionControl("hidden-muted-b", 7011, "Hidden player", grouping);
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(sessionA);
        var released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int releaseThreadId = 0;
        var (engine, _) = CreateSessionTestEngine(manager, obj =>
        {
            if (ReferenceEquals(obj, sessionB))
            {
                releaseThreadId = Environment.CurrentManagedThreadId;
                released.TrySetResult(true);
            }
        });

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(engine.SetSessionMuteAsync("dev-1", new[] { sessionA.InstanceId }, true)
                .GetAwaiter().GetResult().Succeeded, "Hidden test setup mute must succeed");

            long baselineVersion = engine.CurrentState.Version;
            engine.SetFlyoutVisible(false);
            manager.NotifySessionCreated(sessionB);

            AssertTrue(released.Task.Wait(TimeSpan.FromSeconds(2)),
                "Hidden muted notification session must be released");
            AssertTrue(releaseThreadId != Environment.CurrentManagedThreadId,
                "Hidden muted notification session must be released on the worker");
            Thread.Sleep(100);
            AssertEqual(baselineVersion, engine.CurrentState.Version,
                "Hidden muted notification must not rebuild the snapshot");
            AssertTrue(sessionB.Muted, "Hidden notification session must be muted immediately");

            manager.SetSessions(sessionA, sessionB);
            engine.SetFlyoutVisible(true);
            AssertTrue(SpinWait.SpinUntil(
                () => engine.CurrentState.Devices.Any(d =>
                    d.Sessions.Any(s => s.GroupedInstanceIds.Contains(sessionB.InstanceId))),
                TimeSpan.FromSeconds(2)), "Opening the flyout must refresh the hidden session");
            AssertFullyMutedGroup(engine, sessionA.InstanceId, sessionB.InstanceId);
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestExternalUnmuteClearsMutedGroup()
    {
        Guid grouping = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var sessionA = new FakeAudioSessionControl("external-visible-a", 7012, "External player", grouping);
        var sessionB = new FakeAudioSessionControl("external-visible-b", 7012, "External player", grouping)
        {
            SetMuteHResult = unchecked((int)0x80004005)
        };
        var sessionC = new FakeAudioSessionControl("external-visible-c", 7012, "External player", grouping);
        var sessionD = new FakeAudioSessionControl("external-visible-d", 7012, "External player", grouping);
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(sessionA);
        var (engine, _) = CreateSessionTestEngine(manager);
        IntPtr externalContextPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        Marshal.StructureToPtr(Guid.NewGuid(), externalContextPtr, false);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(engine.SetSessionMuteAsync("dev-1", new[] { sessionA.InstanceId }, true)
                .GetAwaiter().GetResult().Succeeded, "External unmute setup mute must succeed");

            // A newly arrived stream whose initial mute write fails stays unmuted (IsMuted == false);
            // an initial OnSimpleVolumeChanged(newMute: false) on it must NOT clear the group mute lock.
            manager.SetSessions(sessionA, sessionB);
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(!sessionB.Muted, "Session B should remain unmuted while SetMute fails");
            sessionB.NotifySimpleVolumeChanged(1f, false, externalContextPtr);

            // Subsequent new stream C in the same group must still inherit mute because lock was NOT cleared.
            sessionB.SetMuteHResult = 0;
            manager.SetSessions(sessionA, sessionB, sessionC);
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(sessionC.Muted,
                "An initial false volume event on an unmuted stream must not clear the mute lock");

            // Now externally unmute the already-muted stream A -> must clear the group lock.
            sessionA.Muted = false;
            sessionA.NotifySimpleVolumeChanged(1f, false, externalContextPtr);
            manager.SetSessions(sessionA, sessionB, sessionC, sessionD);
            engine.RefreshAsync().GetAwaiter().GetResult();

            AssertTrue(!sessionD.Muted, "A later stream must remain unmuted after external unmute");
            var group = GetGroupSnapshot(engine, sessionA.InstanceId);
            AssertTrue(group.HasMixedMute, "External unmute must clear the group lock and expose the mixed state");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Marshal.FreeHGlobal(externalContextPtr);
        }

        var hiddenA = new FakeAudioSessionControl("external-hidden-a", 7013, "External hidden player", grouping);
        var hiddenB = new FakeAudioSessionControl("external-hidden-b", 7013, "External hidden player", grouping);
        var hiddenManager = new FakeAudioSessionManager2();
        hiddenManager.SetSessions(hiddenA);
        var hiddenReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (hiddenEngine, _) = CreateSessionTestEngine(hiddenManager, obj =>
        {
            if (ReferenceEquals(obj, hiddenB))
            {
                hiddenReleased.TrySetResult(true);
            }
        });
        IntPtr hiddenExternalContextPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        Marshal.StructureToPtr(Guid.NewGuid(), hiddenExternalContextPtr, false);
        try
        {
            hiddenEngine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(hiddenEngine.SetSessionMuteAsync("dev-1", new[] { hiddenA.InstanceId }, true)
                .GetAwaiter().GetResult().Succeeded, "Hidden external unmute setup mute must succeed");
            hiddenEngine.SetFlyoutVisible(false);
            hiddenA.Muted = false;
            hiddenA.NotifySimpleVolumeChanged(1f, false, hiddenExternalContextPtr);
            hiddenManager.NotifySessionCreated(hiddenB);

            AssertTrue(hiddenReleased.Task.Wait(TimeSpan.FromSeconds(2)),
                "Hidden external unmute notification must be released");
            AssertTrue(!hiddenB.Muted, "Hidden external unmute must leave the later stream unmuted");
            hiddenManager.SetSessions(hiddenA, hiddenB);
            hiddenEngine.SetFlyoutVisible(true);
            AssertTrue(SpinWait.SpinUntil(
                () => hiddenEngine.CurrentState.Devices.Any(d =>
                    d.Sessions.Any(s => s.GroupedInstanceIds.Contains(hiddenB.InstanceId))),
                TimeSpan.FromSeconds(2)), "Hidden external unmute must be reflected after reopening");
            AssertTrue(!hiddenB.Muted, "Hidden external unmute must clear the protection for later sessions");
        }
        finally
        {
            hiddenEngine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Marshal.FreeHGlobal(hiddenExternalContextPtr);
        }
    }

    private static void TestStartupMutedBaselineInheritance()
    {
        Guid grouping = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var sessionA = new FakeAudioSessionControl("baseline-a", 7014, "Baseline player", grouping, muted: true);
        var sessionB = new FakeAudioSessionControl("baseline-b", 7014, "Baseline player", grouping);
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(sessionA);
        var (engine, _) = CreateSessionTestEngine(manager);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            manager.SetSessions(sessionA, sessionB);
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(sessionB.Muted, "A later session must inherit the startup muted baseline");
            AssertFullyMutedGroup(engine, sessionA.InstanceId, sessionB.InstanceId);
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestExplicitGroupUnmuteInheritance()
    {
        Guid grouping = Guid.Parse("55555555-5555-5555-5555-555555555555");
        var sessionA = new FakeAudioSessionControl("explicit-unmute-a", 7015, "Unmute player", grouping);
        var sessionB = new FakeAudioSessionControl("explicit-unmute-b", 7015, "Unmute player", grouping);
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(sessionA);
        var (engine, _) = CreateSessionTestEngine(manager);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(engine.SetSessionMuteAsync("dev-1", new[] { sessionA.InstanceId }, true)
                .GetAwaiter().GetResult().Succeeded, "Explicit unmute setup mute must succeed");
            AssertTrue(engine.SetSessionMuteAsync("dev-1", new[] { sessionA.InstanceId }, false)
                .GetAwaiter().GetResult().Succeeded, "Explicit group unmute must succeed");

            manager.SetSessions(sessionA, sessionB);
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(!sessionB.Muted, "A later session must remain unmuted after explicit group unmute");
            AssertTrue(!GetGroupSnapshot(engine, sessionA.InstanceId).IsMuted,
                "Explicit group unmute must leave the aggregate unmuted");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestMutedGroupSubsetCoversLiveMembers()
    {
        Guid grouping = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var sessionA = new FakeAudioSessionControl("subset-a", 7016, "Subset player", grouping);
        var sessionB = new FakeAudioSessionControl("subset-b", 7016, "Subset player", grouping);
        var manager = new FakeAudioSessionManager2();
        manager.SetSessions(sessionA, sessionB);
        var (engine, _) = CreateSessionTestEngine(manager);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            var result = engine.SetSessionMuteAsync("dev-1", new[] { sessionA.InstanceId }, true)
                .GetAwaiter().GetResult();
            AssertTrue(result.Succeeded, "Muting a stale group subset must return Ok");
            AssertTrue(sessionA.Muted && sessionB.Muted,
                "Muting a stale group subset must apply to every live group member");
            AssertFullyMutedGroup(engine, sessionA.InstanceId, sessionB.InstanceId);
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static (AudioEngine Engine, FakeMMDevice Device) CreateSessionTestEngine(
        FakeAudioSessionManager2 manager,
        Action<object>? onReleaseComObject = null)
    {
        var device = new FakeMMDevice("dev-1", sessionManager: manager);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = device.DeviceId,
            DefaultCommunicationsDeviceId = device.DeviceId
        };
        enumerator.Devices.Add(device);
        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000,
            onReleaseComObject: onReleaseComObject);
        return (engine, device);
    }

    private static AudioSessionSnapshot GetGroupSnapshot(AudioEngine engine, string instanceId)
    {
        return engine.CurrentState.Devices
            .SelectMany(d => d.Sessions)
            .Single(s => s.GroupedInstanceIds.Contains(instanceId));
    }

    private static void AssertFullyMutedGroup(AudioEngine engine, params string[] instanceIds)
    {
        var group = GetGroupSnapshot(engine, instanceIds[0]);
        foreach (var instanceId in instanceIds)
        {
            AssertTrue(group.GroupedInstanceIds.Contains(instanceId),
                $"Group must contain {instanceId}");
        }

        AssertTrue(group.IsMuted && !group.HasMixedMute,
            "The aggregate group must remain completely muted");
    }

    private static void WithPeakEngine(FakeMMDevice[] devices, Action<AudioEngine, BlockingCollection<AudioPeakSnapshot>> test)
    {
        var enumerator = new FakeMMDeviceEnumerator { DefaultMultimediaDeviceId = devices[0].DeviceId };
        enumerator.Devices.AddRange(devices);
        using var frames = new BlockingCollection<AudioPeakSnapshot>();
        var engine = new AudioEngine(() => enumerator, new FakeAudioPolicyConfigBridge());
        engine.PeaksUpdated += (_, frame) => frames.Add(frame);
        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            test(engine, frames);
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static AudioPeakSnapshot NextFrame(BlockingCollection<AudioPeakSnapshot> frames) =>
        frames.TryTake(out var frame, 2000) ? frame : throw new TimeoutException("Missing peak frame");

    private static void TestPeakScopes()
    {
        var a = new FakeMMDevice("A") { Meter = new FakeMeter() };
        var b = new FakeMMDevice("B") { Meter = new FakeMeter() };
        var other = new FakeAudioSessionControl("same", 900001, "Other", Guid.Empty);
        var target = new FakeAudioSessionControl("same", 900002, "Target", Guid.Empty);
        var muted = new FakeAudioSessionControl("muted", 900002, "Target", Guid.Empty, muted: true);
        var skipped = new FakeAudioSessionControl("skip", 900003, "Skip", Guid.Empty);
        a.SessionManager.SetSessions(other);
        b.SessionManager.SetSessions(target, muted, skipped);
        WithPeakEngine([a, b], (engine, frames) =>
        {
            engine.SetPeakMeterTargets(new AudioPeakMeterTargets(["a"], [("b", "same"), ("B", "muted")]));
            engine.SetPeakMeteringEnabled(true);
            var frame = NextFrame(frames);
            AssertEqual("A", frame.DevicePeaks.Keys.Single());
            AssertEqual("same", frame.SessionPeaks.Keys.Single());
            AssertTrue(target.Reads > 0 && a.Meter.Reads > 0, "Targeted meters must be read");
            AssertEqual(0, b.Meter.Reads + other.Reads + muted.Reads + skipped.Reads);
        });
    }

    private static void TestPeakFrames()
    {
        var meter = new FakeMeter { Peak = 0.001f };
        var device = new FakeMMDevice("dev") { Meter = meter };
        var session = new FakeAudioSessionControl("s", 900004, "Player", Guid.Empty);
        device.SessionManager.SetSessions(session);
        WithPeakEngine([device], (engine, frames) =>
        {
            engine.SetPeakMeteringEnabled(true);
            var first = NextFrame(frames);
            AssertEqual(0.001f, first.DevicePeaks["dev"]);
            AssertEqual(session.Peak, first.SessionPeaks["s"]);
            AssertTrue(SpinWait.SpinUntil(() => session.Reads >= 4, 2000), "Expected repeated samples");
            engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
            var empty = NextFrame(frames);
            AssertEqual(0, empty.DevicePeaks.Count + empty.SessionPeaks.Count);
            int reads = meter.Reads + session.Reads;
            AssertTrue(!frames.TryTake(out _, 120), "Empty targets should clear only once");
            AssertEqual(reads, meter.Reads + session.Reads);

            engine.SetPeakMeterTargets(null);
            AssertEqual(session.Peak, NextFrame(frames).SessionPeaks["s"]);
            meter.Peak = 0.0009f;
            AssertEqual(0, NextFrame(frames).DevicePeaks.Count);
            session.Peak = 0f;
            AssertEqual(0, NextFrame(frames).SessionPeaks.Count);
            AssertTrue(!frames.TryTake(out _, 120), "Silence should suppress events");
            AssertEqual(0.001f, first.DevicePeaks["dev"], "Published snapshots must stay immutable");
        });
    }

    private static void TestPeakDeadbandAndPlainSnapshots()
    {
        var meter = new FakeMeter { Peak = 0.500f };
        var device = new FakeMMDevice("dev") { Meter = meter };
        var session = new FakeAudioSessionControl("s", 900005, "Player", Guid.Empty) { Peak = 0.250f };
        device.SessionManager.SetSessions(session);
        WithPeakEngine([device], (engine, frames) =>
        {
            engine.SetPeakMeteringEnabled(true);
            var first = NextFrame(frames);
            AssertTrue(first.DevicePeaks is Dictionary<string, float>, "Non-empty device peaks should use plain Dictionary");
            AssertTrue(first.SessionPeaks is Dictionary<string, float>, "Non-empty session peaks should use plain Dictionary");
            AssertEqual(0.500f, first.DevicePeaks["DEV"], "Device peaks must preserve OrdinalIgnoreCase comparer");
            AssertTrue(!first.SessionPeaks.ContainsKey("S"), "Session peaks must preserve Ordinal comparer");

            // Sub-epsilon jitter (< 0.002f) must not emit new snapshots even across multiple ticks.
            long ticksBeforeJitter = engine.PeakSampleTickCount;
            meter.Peak = 0.5015f;
            session.Peak = 0.2485f;
            AssertTrue(SpinWait.SpinUntil(() => engine.PeakSampleTickCount >= ticksBeforeJitter + 4, 2000),
                "Expected worker ticks during sub-epsilon jitter");
            AssertTrue(!frames.TryTake(out _, 80), "Sub-epsilon peak fluctuations must not emit snapshots");

            // Monotonic ramp exceeding epsilon from the last published value (0.500f) must publish.
            meter.Peak = 0.5021f;
            var second = NextFrame(frames);
            AssertTrue(second.DevicePeaks is Dictionary<string, float>, "Updated device peaks should use plain Dictionary");
            AssertEqual(0.5021f, second.DevicePeaks["dev"]);
            AssertTrue(ReferenceEquals(first.SessionPeaks, second.SessionPeaks),
                "Unchanged session peak map should be reused");
            AssertEqual(0.500f, first.DevicePeaks["dev"], "Previous plain-dictionary snapshot must remain immutable");
        });
    }

    private static void TestPeakTimerPauseAndResumeOnEmptyTargets()
    {
        var meter = new FakeMeter { Peak = 0.4f };
        var device = new FakeMMDevice("dev") { Meter = meter };
        var session = new FakeAudioSessionControl("s", 900006, "Player", Guid.Empty) { Peak = 0.3f };
        device.SessionManager.SetSessions(session);
        WithPeakEngine([device], (engine, frames) =>
        {
            // Empty targets set before enabling must keep the timer stopped with zero worker ticks.
            engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
            engine.SetPeakMeteringEnabled(true);
            AssertTrue(!engine.IsPeakTimerRunning, "Timer must stay stopped when enabled with empty targets");
            Thread.Sleep(120);
            AssertEqual(0L, engine.PeakSampleTickCount, "No worker ticks should occur while targets are empty");
            AssertTrue(!frames.TryTake(out _, 0), "No peak frames should emit while starting with empty targets");

            // Transition to non-empty targets resumes sampling immediately.
            engine.SetPeakMeterTargets(new AudioPeakMeterTargets(["dev"], []));
            AssertTrue(engine.IsPeakTimerRunning, "Timer must start when non-empty targets arrive");
            var deviceOnly = NextFrame(frames);
            AssertEqual(0.4f, deviceOnly.DevicePeaks["dev"]);
            AssertEqual(0, deviceOnly.SessionPeaks.Count);

            // Switching between two non-empty target sets keeps the timer running.
            engine.SetPeakMeterTargets(new AudioPeakMeterTargets(["dev"], [("dev", "s")]));
            AssertTrue(engine.IsPeakTimerRunning, "Timer must remain running across non-empty target updates");
            var both = NextFrame(frames);
            AssertEqual(0.4f, both.DevicePeaks["dev"]);
            AssertEqual(0.3f, both.SessionPeaks["s"]);

            // Transitioning to empty targets while enabled stops the timer and emits one clearing frame.
            engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
            AssertTrue(!engine.IsPeakTimerRunning, "Timer must pause when targets become empty");
            var empty = NextFrame(frames);
            AssertEqual(0, empty.DevicePeaks.Count + empty.SessionPeaks.Count);
            Thread.Sleep(40);
            long ticksAfterClear = engine.PeakSampleTickCount;
            Thread.Sleep(150);
            AssertEqual(ticksAfterClear, engine.PeakSampleTickCount,
                "Empty targets must stop 33ms worker wakeups after the single clear frame");
            AssertTrue(!frames.TryTake(out _, 0), "Empty targets must not emit additional frames");

            // Null targets resume unrestricted sampling immediately.
            engine.SetPeakMeterTargets(null);
            AssertTrue(engine.IsPeakTimerRunning, "Timer must resume when targets become null");
            var resumed = NextFrame(frames);
            AssertEqual(0.4f, resumed.DevicePeaks["dev"]);
            AssertEqual(0.3f, resumed.SessionPeaks["s"]);

            // Disabling before setting empty targets (OnFlyoutClosed order) must not enqueue a clear work item.
            engine.SetPeakMeteringEnabled(false);
            AssertTrue(!engine.IsPeakTimerRunning, "Timer must stop when peak metering is disabled");
            Thread.Sleep(50);
            long ticksAfterDisable = engine.PeakSampleTickCount;
            engine.SetPeakMeterTargets(AudioPeakMeterTargets.Empty);
            Thread.Sleep(100);
            AssertEqual(ticksAfterDisable, engine.PeakSampleTickCount,
                "Setting empty targets while disabled must not enqueue a redundant clear work item");
        });
    }

    private static void TestPeakQuantization()
    {
        var state = MakeState(false, MakeSession("s", 1, "Player", null, Guid.Empty));
        var settings = CreateTempSettings(out var dir);
        try
        {
            using var vm = new FlyoutViewModel(new FakeAudioEngine(state), settings, new AppIconCache());
            var device = vm.VisibleDevices.Single();
            var session = device.Sessions.Single();
            int changes = 0;
            device.PropertyChanged += (_, _) => changes++;
            session.PropertyChanged += (_, _) => changes++;
            device.PeakLevel = session.PeakLevel = 0.006;
            device.PeakLevel = session.PeakLevel = 0.004;
            AssertEqual(0.005, device.PeakLevel);
            AssertEqual(0.005, session.PeakLevel);
            AssertEqual(2, changes);
            device.PeakLevel = 0.001;
            session.PeakLevel = 0;
            AssertEqual(0.0, device.PeakLevel + session.PeakLevel);
            AssertEqual(4, changes);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void TestFlyoutPeakTargets()
    {
        var active = MakeSession("s", 1, "Player", null, Guid.Empty) with { GroupedInstanceIds = ["s", "t"] };
        var idle = MakeSession("idle", 2, "Idle", null, Guid.Empty, state: AudioSessionVisualState.Inactive);
        var engine = new FakeAudioEngine(MakeState(false, active, idle));
        var settings = CreateTempSettings(out var dir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            vm.OnFlyoutOpened();
            var device = vm.VisibleDevices.Single();
            var session = device.Sessions[0];
            AssertTrue(engine.Targets.SessionIdsByDevice["dev-1"].Count == 2 &&
                engine.Targets.SessionIdsByDevice["dev-1"].Contains("s") &&
                engine.Targets.SessionIdsByDevice["dev-1"].Contains("t"),
                "Only active instances");
            device.PeakLevel = session.PeakLevel = 0.5;
            device.IsExpanded = false;
            AssertTrue(engine.Targets.DeviceIds.Count == 1 && engine.Targets.DeviceIds.Contains("dev-1") &&
                engine.Targets.SessionIdsByDevice.Count == 0 &&
                device.PeakLevel == 0.5 && session.PeakLevel == 0,
                "Collapse keeps only the device meter and clears session bars");
            device.IsExpanded = true;
            session.IsMuted = true;
            AssertTrue(engine.Targets.DeviceIds.Contains("dev-1") && engine.Targets.SessionIdsByDevice.Count == 0,
                "Session mute keeps the device meter");
            session.IsMuted = false;
            AssertEqual(2, engine.Targets.SessionIdsByDevice["dev-1"].Count);
            device.IsMuted = true;
            AssertTrue(engine.Targets.IsEmpty, "Device mute removes all meters");
            device.IsMuted = false;
            settings.Current.ShowPeakMeters = false;
            settings.Save();
            AssertTrue(engine.Targets.IsEmpty && !engine.Metering, "Disable meters in settings");
            settings.Current.ShowPeakMeters = true;
            settings.Save();
            AssertTrue(!engine.Targets.IsEmpty && engine.Metering, "Re-enable meters");
            vm.OnFlyoutClosed();
            AssertTrue(engine.Targets.IsEmpty && !engine.Metering, "Close clears targets and stops sampling");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void TestSteadyStateVolumeSnapshotsSuppressRedundantNotificationsAndPeakTargetRebuilds()
    {
        var sess1 = MakeSession("inst-1", 101, "Player", null, Guid.Empty, volume: 0.4f);
        var sess2 = MakeSession("inst-2", 102, "Browser", null, Guid.Empty, volume: 0.6f);
        var sess3 = MakeSession("inst-3", 103, "Chat", null, Guid.Empty, volume: 0.5f) with { DeviceId = "dev-2" };

        var dev1 = new AudioDeviceSnapshot(
            "dev-1", "Speakers", "Speakers", "Primary", null, 0.7f, false, true, true, true,
            new[] { sess1, sess2 }, true);
        var dev2 = new AudioDeviceSnapshot(
            "dev-2", "Headset", "Headset", "Secondary", null, 0.5f, false, false, false, true,
            new[] { sess3 }, true);

        var initial = new AudioStateSnapshot(
            1, DateTimeOffset.UtcNow, true, null, "dev-1", "dev-1",
            new[] { dev1, dev2 }, IsPerAppRoutingSupported: true);

        var engine = new FakeAudioEngine(initial);
        var settings = CreateTempSettings(out var dir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            vm.OnFlyoutOpened();

            int emptyStateNotifications = 0;
            int hasSessionsNotifications = 0;
            int canRouteNotifications = 0;

            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(FlyoutViewModel.HasVisibleDevices)
                    or nameof(FlyoutViewModel.IsEmptyStateVisible)
                    or nameof(FlyoutViewModel.IsEmptyDueToHiddenDevices)
                    or nameof(FlyoutViewModel.EmptyStateTitle)
                    or nameof(FlyoutViewModel.EmptyStateDescription))
                {
                    emptyStateNotifications++;
                }
            };

            foreach (var device in vm.AllDevices)
            {
                device.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(AudioDeviceViewModel.HasSessions))
                    {
                        hasSessionsNotifications++;
                    }
                };
                foreach (var session in device.Sessions)
                {
                    session.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(AudioSessionViewModel.CanRoute))
                        {
                            canRouteNotifications++;
                        }
                    };
                }
            }

            int targetCallsBefore = engine.SetPeakMeterTargetsCallCount;

            for (int step = 1; step <= 20; step++)
            {
                float vol = (40 + step) / 100f;
                var updatedDev1 = dev1 with { Volume = vol };
                vm.ApplySnapshot(initial with { Version = step + 1, Devices = new[] { updatedDev1, dev2 } });
                AssertEqual((double)(40 + step), vm.AllDevices[0].VolumePercent, "Device volume should track snapshot step");
            }

            for (int step = 1; step <= 20; step++)
            {
                float vol = (20 + step) / 100f;
                var updatedSess1 = sess1 with { Volume = vol };
                var updatedDev1 = dev1 with { Sessions = new[] { updatedSess1, sess2 } };
                vm.ApplySnapshot(initial with { Version = step + 30, Devices = new[] { updatedDev1, dev2 } });
                AssertEqual((double)(20 + step), vm.AllDevices[0].Sessions[0].VolumePercent, "Session volume should track snapshot step");
            }

            AssertEqual(0, emptyStateNotifications, "Steady-state volume ticks must emit zero empty-state notifications");
            AssertEqual(0, hasSessionsNotifications, "Steady-state volume ticks must emit zero HasSessions notifications");
            AssertEqual(0, canRouteNotifications, "Steady-state volume ticks must emit zero CanRoute notifications");
            AssertEqual(targetCallsBefore, engine.SetPeakMeterTargetsCallCount,
                "Steady-state volume ticks must not call SetPeakMeterTargets when metered sets are unchanged");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void TestMembershipVisibilityAndFlyoutLifecycleUpdateTargetsAndEmptyState()
    {
        var sess1 = MakeSession("inst-1", 101, "Player", null, Guid.Empty);
        var sess2 = MakeSession("inst-2", 102, "Chat", null, Guid.Empty) with { DeviceId = "dev-2" };

        var dev1 = new AudioDeviceSnapshot(
            "dev-1", "Speakers", "Speakers", "Primary", null, 0.7f, false, false, false, true,
            new[] { sess1 }, true);
        var dev2 = new AudioDeviceSnapshot(
            "dev-2", "Headset", "Headset", "Secondary", null, 0.5f, false, false, false, true,
            new[] { sess2 }, true);

        var initial = new AudioStateSnapshot(
            1, DateTimeOffset.UtcNow, true, null, null, null,
            new[] { dev1, dev2 }, IsPerAppRoutingSupported: true);

        var engine = new FakeAudioEngine(initial);
        var settings = CreateTempSettings(out var dir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            vm.OnFlyoutOpened();

            var vmDev1 = vm.AllDevices[0];
            var vmDev2 = vm.AllDevices[1];

            int hasSessionsEvents = 0;
            int canRouteEvents = 0;
            int emptyDueToHiddenEvents = 0;
            int hasVisibleEvents = 0;

            vmDev1.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AudioDeviceViewModel.HasSessions)) hasSessionsEvents++;
            };
            vmDev1.Sessions[0].PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AudioSessionViewModel.CanRoute)) canRouteEvents++;
            };
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(FlyoutViewModel.IsEmptyDueToHiddenDevices)) emptyDueToHiddenEvents++;
                if (e.PropertyName == nameof(FlyoutViewModel.HasVisibleDevices)) hasVisibleEvents++;
            };

            // 1. Expand dev2 -> adds its active session to peak targets
            int callsBeforeExpand = engine.SetPeakMeterTargetsCallCount;
            vmDev2.IsExpanded = true;
            AssertTrue(engine.SetPeakMeterTargetsCallCount > callsBeforeExpand, "Expanding device should publish new peak targets");
            AssertTrue(engine.Targets.SessionIdsByDevice.TryGetValue("dev-2", out var dev2Sessions) && dev2Sessions.Contains("inst-2"),
                "Expanded device session must be in peak targets");

            // 2. Mute dev2 -> removes dev2 and its session from peak targets
            int callsBeforeMute = engine.SetPeakMeterTargetsCallCount;
            vmDev2.IsMuted = true;
            AssertTrue(engine.SetPeakMeterTargetsCallCount > callsBeforeMute, "Muting device should publish updated peak targets");
            AssertTrue(!engine.Targets.DeviceIds.Contains("dev-2"), "Muted device must be removed from peak targets");
            vmDev2.IsMuted = false;

            // 3. Routing support change -> CanRoute updates and notifies
            vm.ApplySnapshot(initial with { Version = 2, IsPerAppRoutingSupported = false });
            AssertTrue(!vmDev1.Sessions[0].CanRoute, "CanRoute must become false when routing is unsupported");
            AssertEqual(1, canRouteEvents, "CanRoute should fire once when routing capability changes");

            // 4. Reorder devices and remove all sessions from dev1 -> HasSessions fires and order updates
            var dev1NoSessions = dev1 with { Sessions = Array.Empty<AudioSessionSnapshot>() };
            vm.ApplySnapshot(initial with { Version = 3, Devices = new[] { dev2, dev1NoSessions }, IsPerAppRoutingSupported = false });
            AssertEqual("dev-2", vm.AllDevices[0].DeviceId, "Reordered devices should update AllDevices order");
            AssertEqual("dev-1", vm.AllDevices[1].DeviceId, "Reordered devices should preserve second device");
            AssertEqual("dev-2", vm.VisibleDevices[0].DeviceId, "Reordered devices should update VisibleDevices order");
            AssertTrue(!vmDev1.HasSessions, "HasSessions must become false when last session is removed");
            AssertEqual(1, hasSessionsEvents, "HasSessions should fire once when transitioning true -> false");

            // 5. Hide all devices -> empty-due-to-hidden state activates, then ShowHiddenDevices restores visibility
            settings.Current.HiddenDeviceIds.Add("dev-1");
            settings.Current.HiddenDeviceIds.Add("dev-2");
            settings.Save();
            AssertTrue(!vm.HasVisibleDevices && vm.IsEmptyStateVisible && vm.IsEmptyDueToHiddenDevices,
                "Hiding all non-default devices must activate empty-due-to-hidden state");
            AssertTrue(engine.Targets.IsEmpty, "Hiding all devices must clear peak targets");
            AssertTrue(hasVisibleEvents >= 1 && emptyDueToHiddenEvents >= 1,
                "Visibility and empty-due-to-hidden notifications must fire on hide transition");

            vm.ShowHiddenDevices = true;
            AssertTrue(vm.HasVisibleDevices && !vm.IsEmptyStateVisible && !vm.IsEmptyDueToHiddenDevices,
                "Enabling ShowHiddenDevices must restore visible devices and clear empty state");
            AssertTrue(engine.Targets.DeviceIds.Contains("dev-1") && engine.Targets.DeviceIds.Contains("dev-2"),
                "Enabling ShowHiddenDevices must restore peak targets");

            // 6. Close and reopen flyout -> clears cached targets and republishes on reopen
            int callsBeforeClose = engine.SetPeakMeterTargetsCallCount;
            vm.OnFlyoutClosed();
            AssertTrue(engine.Targets.IsEmpty && engine.SetPeakMeterTargetsCallCount > callsBeforeClose,
                "OnFlyoutClosed must clear engine peak targets");
            int callsAfterClose = engine.SetPeakMeterTargetsCallCount;
            vm.OnFlyoutOpened();
            AssertTrue(engine.SetPeakMeterTargetsCallCount > callsAfterClose && engine.Targets.DeviceIds.Contains("dev-1"),
                "OnFlyoutOpened must republish peak targets after cache clear");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void TestReferenceEqualsShortCircuitPreservesPendingIconRetryAndVolumeSync()
    {
        var fakeIcon = CreateFrozenIcon();
        const string retryExe = @"C:\Apps\RetryIconApp.exe";
        var now = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        bool succeedIconLoad = false;
        using var firstAttemptDone = new ManualResetEventSlim(false);

        var iconCache = new AppIconCache(
            _ =>
            {
                if (!succeedIconLoad)
                {
                    firstAttemptDone.Set();
                    return null;
                }

                return fakeIcon;
            },
            () => now);

        var sess = MakeSession("inst-retry-1", 301, "RetryApp", retryExe, Guid.Empty, volume: 0.4f);
        var dev = new AudioDeviceSnapshot(
            "dev-1", "Speakers", "Speakers", "Primary", null, 0.7f, false, true, true, true,
            new[] { sess }, true);
        var initial = new AudioStateSnapshot(
            1, DateTimeOffset.UtcNow, true, null, "dev-1", "dev-1",
            new[] { dev }, IsPerAppRoutingSupported: true);

        var engine = new FakeAudioEngine(initial);
        var settings = CreateTempSettings(out var dir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, iconCache);
            var devVm = vm.AllDevices[0];
            var sessVm = devVm.Sessions[0];

            // Wait for the initial failed icon attempt to record its backoff entry
            AssertTrue(firstAttemptDone.Wait(TimeSpan.FromSeconds(5)), "Initial icon load attempt should run");
            AssertTrue(SpinWait.SpinUntil(() => iconCache.GetEntry(retryExe) != null, TimeSpan.FromSeconds(5)),
                "Failed icon attempt should record negative cache entry");
            AssertTrue(sessVm.Icon == null, "Session icon should remain null after failed attempt");

            // Advance past backoff window and replay the EXACT SAME snapshot references
            now = now.AddMinutes(1);
            succeedIconLoad = true;
            var adopted = WaitForIconAdoption(sessVm);
            vm.ApplySnapshot(initial);
            AssertTrue(adopted.Wait(TimeSpan.FromSeconds(5)),
                "Replaying identical snapshot references must still retry pending null icon");
            AssertTrue(ReferenceEquals(fakeIcon, sessVm.Icon), "Session should adopt retried icon");

            // Pending session volume push must keep dragged value while in flight, then resync on identical snapshot
            var sessionPushTcs = new TaskCompletionSource<AudioCommandResult>();
            engine.OnSetSessionVolume = _ => sessionPushTcs.Task;
            sessVm.VolumePercent = 85;
            vm.ApplySnapshot(initial);
            AssertEqual(85.0, sessVm.VolumePercent, "In-flight session push must resist stale snapshot overwrite");
            sessionPushTcs.TrySetResult(AudioCommandResult.Ok());
            vm.ApplySnapshot(initial);
            AssertEqual(40.0, sessVm.VolumePercent,
                "Post-push identical snapshot must resync session volume instead of skipping via ReferenceEquals");

            // Pending device volume push must keep dragged value while in flight, then resync on identical snapshot
            var devicePushTcs = new TaskCompletionSource<AudioCommandResult>();
            engine.OnSetDeviceVolume = _ => devicePushTcs.Task;
            devVm.VolumePercent = 90;
            vm.ApplySnapshot(initial);
            AssertEqual(90.0, devVm.VolumePercent, "In-flight device push must resist stale snapshot overwrite");
            devicePushTcs.TrySetResult(AudioCommandResult.Ok());
            vm.ApplySnapshot(initial);
            AssertEqual(70.0, devVm.VolumePercent,
                "Post-push identical snapshot must resync device volume instead of skipping via ReferenceEquals");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static void TestHiddenFlyoutDeferredRefresh()
    {
        var first = MakeState(false);
        var secondSession = MakeSession("inst-2", 102, "Second", @"C:\second.exe", Guid.NewGuid());
        var second = MakeState(false, secondSession);
        var engine = new FakeAudioEngine(first);
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            vm.OnFlyoutClosed();
            engine.RaiseStateChanged(second);
            AssertEqual(0, vm.AllDevices[0].Sessions.Count,
                "Hidden state changes must not rebuild device rows");

            vm.OnFlyoutOpened();
            AssertEqual(1, vm.AllDevices[0].Sessions.Count,
                "Opening must apply the latest pending snapshot");
            vm.Dispose();
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestF5NotificationBackoffWithoutTeardown()
    {
        const int eFail = unchecked((int)0x80004005);
        var delays = new List<int>();
        var secondScheduled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int enumeratorCreations = 0;

        var sessionA = new FakeAudioSessionControl("inst-A", 999_011, "Player", Guid.NewGuid(), volume: 0.5f);
        var sessionManager = new FakeAudioSessionManager2();
        sessionManager.SetSessions(sessionA);

        var device = new FakeMMDevice("dev-1", sessionManager: sessionManager);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1",
            RegisterNotificationHandler = () => eFail
        };
        enumerator.Devices.Add(device);

        var engine = new AudioEngine(
            enumeratorFactory: () =>
            {
                Interlocked.Increment(ref enumeratorCreations);
                return enumerator;
            },
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L,
            onReconnectScheduled: delayMs =>
            {
                lock (delays)
                {
                    delays.Add(delayMs);
                    if (delays.Count >= 2)
                    {
                        secondScheduled.TrySetResult(true);
                    }
                }
            });

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(secondScheduled.Task.Wait(TimeSpan.FromSeconds(5)),
                "Expected at least two notification reconnect retries to be scheduled");

            int firstDelay;
            int secondDelay;
            lock (delays)
            {
                AssertTrue(delays.Count >= 2, "Expected at least 2 recorded backoff delays");
                firstDelay = delays[0];
                secondDelay = delays[1];
            }

            AssertTrue(secondDelay > firstDelay,
                $"Backoff delay must strictly increase across consecutive failures (first={firstDelay}ms, second={secondDelay}ms)");
            AssertEqual(1, Volatile.Read(ref enumeratorCreations), "Non-fatal notification failure must not tear down and recreate enumerator");
            AssertEqual(1, device.ActivateSessionManagerCount, "Working device session manager must not be torn down");
            AssertEqual(0, sessionA.UnregisterCount, "Working audio session must not be destroyed during notification retry");
            AssertTrue(engine.CurrentState.IsConnected, "Engine should remain connected while retrying non-fatal notification registration");
            AssertEqual(1, engine.CurrentState.Devices.Count, "Active device should remain available");
            AssertEqual(1, engine.CurrentState.Devices[0].Sessions.Count, "Active session should remain available");

            var cmd = engine.SetSessionVolumeAsync("dev-1", new[] { "inst-A" }, 0.42f).GetAwaiter().GetResult();
            AssertTrue(cmd.Succeeded, "SetSessionVolumeAsync should still succeed on working session");
            AssertTrue(Math.Abs(sessionA.Volume - 0.42f) < 0.001f, "Session volume should update to 0.42");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestF4EndpointVolumeFailurePreservesHealthySessions()
    {
        const int eFail = unchecked((int)0x80004005);
        var vol1 = new FakeAudioEndpointVolume { Volume = 0.7f };
        var vol2 = new FakeAudioEndpointVolume { Volume = 0.8f };
        int volActivations = 0;

        var sessionA = new FakeAudioSessionControl("inst-A", 999_021, "Music", Guid.NewGuid(), volume: 0.5f);
        var sessionManager = new FakeAudioSessionManager2();
        sessionManager.SetSessions(sessionA);

        var device = new FakeMMDevice("dev-1", vol1, sessionManager)
        {
            EndpointVolumeFactory = () => Interlocked.Increment(ref volActivations) == 1 ? vol1 : vol2
        };
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(device);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(engine.CurrentState.Devices[0].IsVolumeAvailable, "Initial endpoint volume should be available");
            AssertEqual(1, sessionA.RegisterCount, "Session A should be registered once");

            // Endpoint volume read fails while session remains healthy
            vol1.GetMasterVolumeLevelScalarHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult();

            AssertTrue(!engine.CurrentState.Devices[0].IsVolumeAvailable, "Failed GetMasterVolumeLevelScalar should mark device volume unavailable");
            AssertEqual(0, sessionA.UnregisterCount, "Endpoint volume failure must not destroy healthy session");
            AssertEqual(1, sessionA.RegisterCount, "Healthy session instance must be reused, not recreated");

            var cmdWhileFaulted = engine.SetSessionVolumeAsync("dev-1", new[] { "inst-A" }, 0.35f).GetAwaiter().GetResult();
            AssertTrue(cmdWhileFaulted.Succeeded, "SetSessionVolumeAsync must succeed on healthy session despite endpoint volume failure");
            AssertTrue(Math.Abs(sessionA.Volume - 0.35f) < 0.001f, "Session volume should update to 0.35");

            // Next refresh performs in-place endpoint volume repair without touching healthy sessions
            engine.RefreshAsync().GetAwaiter().GetResult();

            AssertTrue(engine.CurrentState.Devices[0].IsVolumeAvailable, "In-place repair should restore endpoint volume availability");
            AssertEqual(0, sessionA.UnregisterCount, "In-place endpoint repair must never destroy healthy session");
            AssertEqual(1, sessionA.RegisterCount, "Healthy session instance must remain identical across in-place repair");
            AssertEqual(0, sessionManager.UnregisterCount, "Healthy session manager must not be torn down");
            AssertEqual(1, device.ActivateSessionManagerCount, "Session manager must not be re-activated");

            var cmdAfterRepair = engine.SetSessionVolumeAsync("dev-1", new[] { "inst-A" }, 0.65f).GetAwaiter().GetResult();
            AssertTrue(cmdAfterRepair.Succeeded, "SetSessionVolumeAsync must succeed after in-place endpoint repair");
            AssertTrue(Math.Abs(sessionA.Volume - 0.65f) < 0.001f, "Session volume should update to 0.65");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestF3F6PidReuseMultiProcessAndInvalidPidRouting()
    {
        const int audclntSNoSingleProcess = 0x0889000D;
        const int reusedPid = 999_101;
        const int validPid = 999_201;
        const int multiInitialPid = 999_203;

        long reusedPidCreationTime = 1_000_000L;
        var policyBridge = new FakeAudioPolicyConfigBridge();

        var sessionReused = new FakeAudioSessionControl("inst-reused", reusedPid, "ReusedApp", Guid.NewGuid());
        var sessionValid = new FakeAudioSessionControl("inst-valid", validPid, "ValidApp", Guid.NewGuid());
        var sessionMulti = new FakeAudioSessionControl("inst-multi", multiInitialPid, "ValidApp", Guid.NewGuid())
        {
            GetProcessIdHResult = audclntSNoSingleProcess
        };

        var sm1 = new FakeAudioSessionManager2();
        sm1.SetSessions(sessionReused, sessionValid, sessionMulti);

        var dev1 = new FakeMMDevice("dev-1", sessionManager: sm1);
        var dev2 = new FakeMMDevice("dev-2");
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev1);
        enumerator.Devices.Add(dev2);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: policyBridge,
            processCreationTimeProvider: pid => pid == reusedPid ? Volatile.Read(ref reusedPidCreationTime) : 5_000_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();

            // 1. F3: PID is reused between two refreshes -> pinned creation time must NOT be overwritten
            Volatile.Write(ref reusedPidCreationTime, 2_000_000L);
            engine.RefreshAsync().GetAwaiter().GetResult();

            var reuseRes = engine.RouteProcessesToDeviceAsync(
                new[] { reusedPid },
                "dev-2",
                includeCommunications: true,
                expectedInstanceIds: new[] { "inst-reused" }).GetAwaiter().GetResult();

            AssertTrue(!reuseRes.Succeeded && !reuseRes.PartiallySucceeded,
                "Routing a reused PID must fail cleanly after creation time changed between refreshes");
            AssertEqual(0, policyBridge.CountSetCallsForPid(reusedPid),
                "SetPersistedDefaultAudioEndpoint must be called 0 times for a reused PID");

            // 2. F6: Multi-process stream (0x0889000D) must exclude initial PID from GroupedProcessIds and routing
            var dev1Snap = engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-1");
            var validSnap = dev1Snap.Sessions.Single(s => s.InstanceId == "inst-valid");
            var multiSnap = dev1Snap.Sessions.Single(s => s.InstanceId == "inst-multi");

            AssertTrue(multiSnap.IsMultiProcessSession, "AUDCLNT_S_NO_SINGLE_PROCESS stream must be marked IsMultiProcessSession");
            AssertTrue(!multiSnap.GroupedProcessIds.Contains(multiInitialPid),
                "Multi-process stream snapshot must not expose initial PID in GroupedProcessIds");

            // Verify same-app grouping merges instances while excluding the multi-process stream's initial PID
            var mergedAppGroup = SessionGroupingHelper.GroupAndSort(new[]
            {
                validSnap with { ExecutablePath = @"C:\Apps\SharedApp.exe" },
                multiSnap with { ExecutablePath = @"C:\Apps\SharedApp.exe" }
            });
            AssertEqual(1, mergedAppGroup.Count, "Same-EXE normal + multi-process streams should merge into one group");
            AssertTrue(mergedAppGroup[0].GroupedInstanceIds.Contains("inst-valid") &&
                       mergedAppGroup[0].GroupedInstanceIds.Contains("inst-multi"),
                "Merged group should track both session instance IDs");
            AssertTrue(mergedAppGroup[0].GroupedProcessIds.Contains(validPid),
                "Merged group should keep valid single-process PID");
            AssertTrue(!mergedAppGroup[0].GroupedProcessIds.Contains(multiInitialPid),
                "Merged group GroupedProcessIds must NOT contain multi-process stream initial PID");

            var multiRouteRes = engine.RouteProcessesToDeviceAsync(
                new[] { multiInitialPid },
                "dev-2",
                includeCommunications: true,
                expectedInstanceIds: new[] { "inst-multi" }).GetAwaiter().GetResult();
            AssertTrue(!multiRouteRes.Succeeded, "Routing multi-process session initial PID must not succeed");
            AssertEqual(0, policyBridge.CountSetCallsForPid(multiInitialPid),
                "SetPersistedDefaultAudioEndpoint must be called 0 times for multi-process session initial PID");

            var mixedMultiRes = engine.RouteProcessesToDeviceAsync(
                new[] { validPid, multiInitialPid },
                "dev-2",
                includeCommunications: true,
                expectedInstanceIds: new[] { "inst-valid", "inst-multi" }).GetAwaiter().GetResult();
            AssertTrue(!mixedMultiRes.Succeeded, "Routing with an unroutable multi-process PID must not report full success");
            AssertEqual(0, policyBridge.CountSetCallsForPid(multiInitialPid),
                "Mixed route request must still make 0 calls for multi-process stream initial PID");

            // 3. F3: Passing [validPid, 0] includes invalid PID 0 in denominator -> must NOT return Succeeded == true
            policyBridge.ClearCalls();
            var invalidZeroRes = engine.RouteProcessesToDeviceAsync(
                new[] { validPid, 0 },
                "dev-2",
                includeCommunications: true,
                expectedInstanceIds: new[] { "inst-valid" }).GetAwaiter().GetResult();

            AssertTrue(!invalidZeroRes.Succeeded, "Passing [validPid, 0] must not return Succeeded == true");
            AssertTrue(invalidZeroRes.PartiallySucceeded, "Valid PID should partially succeed while invalid PID 0 fails denominator");
            AssertEqual(0, policyBridge.CountSetCallsForPid(0), "Invalid PID 0 must never be passed to SetPersistedDefaultAudioEndpoint");
            AssertEqual(3, policyBridge.CountSetCallsForPid(validPid), "Valid PID should still be routed across all 3 roles");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestF7IncompleteDeviceEnumerationNoDualDefaults()
    {
        const int eFail = unchecked((int)0x80004005);
        var devA = new FakeMMDevice("dev-A");
        var devB = new FakeMMDevice("dev-B");
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-A",
            DefaultCommunicationsDeviceId = "dev-A"
        };
        enumerator.Devices.Add(devA);
        enumerator.Devices.Add(devB);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertEqual(2, engine.CurrentState.Devices.Count, "Both devices should be enumerated initially");
            AssertTrue(engine.CurrentState.Devices.Single(d => d.DeviceId == "dev-A").IsDefaultMultimedia, "dev-A should initially be default");

            // Default switches to B, while reading device A fails during enumeration (incomplete pass carries over A)
            enumerator.DefaultMultimediaDeviceId = "dev-B";
            enumerator.DefaultCommunicationsDeviceId = "dev-B";
            enumerator.ItemOverride = idx => idx == 0 ? (eFail, null) : (0, devB);

            engine.RefreshAsync().GetAwaiter().GetResult();

            var state = engine.CurrentState;
            AssertEqual(2, state.Devices.Count, "Incomplete enumeration should carry over tracked device A");
            AssertEqual(1, state.Devices.Count(d => d.IsDefaultMultimedia), "Snapshot must never contain dual default multimedia devices");
            AssertTrue(state.Devices.Single(d => d.DeviceId == "dev-B").IsDefaultMultimedia, "dev-B must be default multimedia");
            AssertTrue(!state.Devices.Single(d => d.DeviceId == "dev-A").IsDefaultMultimedia, "Carried-over dev-A must no longer be default multimedia");
            AssertEqual(1, state.Devices.Count(d => d.IsDefaultCommunications), "Snapshot must never contain dual default communications devices");
            AssertTrue(state.Devices.Single(d => d.DeviceId == "dev-B").IsDefaultCommunications, "dev-B must be default communications");
            AssertTrue(!state.Devices.Single(d => d.DeviceId == "dev-A").IsDefaultCommunications, "Carried-over dev-A must no longer be default communications");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestF8UnavailableVolumeAndPartialMuteGroup()
    {
        var unavailSession = MakeSession("inst-unavail", 10, "UnavailApp", @"C:\Apps\unavail.exe", Guid.Empty, volume: 0f) with
        {
            IsVolumeAvailable = false,
            IsMuteAvailable = false
        };

        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true, unavailSession));
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            var vm = new AudioSessionViewModel(
                unavailSession,
                isRoutingSupported: true,
                engine,
                settings,
                new AppIconCache(_ => null),
                _ => { });

            AssertTrue(!vm.IsVolumeAvailable, "IsVolumeAvailable should be false");
            AssertEqual("--", vm.VolumeText, "Session with unavailable volume must display '--'");
            AssertTrue(!vm.ToggleMuteCommand.CanExecute(null), "Mute toggle command should be disabled when mute state is unavailable");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        // Partial readable mute group: 1 readable muted + 1 unreadable must NOT mark whole group muted
        var sMutedReadable = MakeSession("inst-m1", 20, "MixApp", @"C:\Apps\mix.exe", Guid.Empty, volume: 0.4f, isMuted: true) with
        {
            IsMuteAvailable = true,
            IsVolumeAvailable = true
        };
        var sUnreadable = MakeSession("inst-m2", 21, "MixApp", @"C:\Apps\mix.exe", Guid.Empty, volume: 0f, isMuted: true) with
        {
            IsMuteAvailable = false,
            IsVolumeAvailable = false
        };

        var grouped = SessionGroupingHelper.GroupAndSort(new[] { sMutedReadable, sUnreadable });
        AssertEqual(1, grouped.Count, "Expected single grouped session");
        AssertTrue(!grouped[0].IsMuted, "Partial readable mute group must NOT mark whole group IsMuted == true");
        AssertTrue(grouped[0].HasMixedMute, "Partial readable mute group with a muted stream should flag HasMixedMute");
        AssertTrue(grouped[0].IsMuteAvailable, "Group should report IsMuteAvailable when at least one member is readable");
        AssertTrue(grouped[0].IsVolumeAvailable, "Group should report IsVolumeAvailable when at least one member has readable volume");
        AssertEqual(0.4f, grouped[0].Volume, "Group volume should use readable member's volume");
    }

    private static void TestF9SliderStaleReceiptAndCapturedGroupDrain()
    {
        var gate1 = new TaskCompletionSource<AudioCommandResult>();
        var gate2 = new TaskCompletionSource<AudioCommandResult>();
        var calls = new List<(string[] TargetIds, float Volume)>();

        var snapA = MakeSession("inst-A", 90, "App", @"C:\Apps\app.exe", Guid.Empty, volume: 0.5f);
        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true, snapA))
        {
            OnSetSessionVolumeDetailed = (ids, vol) =>
            {
                calls.Add((ids.ToArray(), vol));
                return calls.Count switch
                {
                    1 => gate1.Task,
                    2 => gate2.Task,
                    _ => Task.FromResult(AudioCommandResult.Ok())
                };
            }
        };

        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache(_ => null));
            var session = vm.AllDevices[0].Sessions[0];

            // Drag 20 -> 80 while first write (20%) is still in flight
            session.VolumePercent = 20;
            session.VolumePercent = 80;

            AssertEqual(1, calls.Count, "Only the first drag push should be in flight");
            AssertEqual(80.0, session.VolumePercent, "UI slider should reflect latest dragged value 80");

            // Stale 20% snapshot receipt arrives AND group membership expands from {A} to {A, B}
            var staleSnap20WithAB = snapA with
            {
                Volume = 0.2f,
                GroupedInstanceIds = new[] { "inst-A", "inst-B" }
            };
            session.UpdateFrom(staleSnap20WithAB, isRoutingSupported: true);

            AssertEqual(80.0, session.VolumePercent, "Stale 20% snapshot receipt must NOT pull UI slider back to 20 during drag");
            AssertEqual(2, session.GroupedInstanceIds.Count, "GroupedInstanceIds should update to {A, B}");

            // Complete first write: queued 80% drag from earlier must still target ONLY captured {A}
            gate1.SetResult(AudioCommandResult.Ok());

            AssertEqual(2, calls.Count, "Queued 80% drag should drain after first write completes");
            AssertEqual(0.8f, calls[1].Volume, "Second call must send 0.8f");
            AssertEqual(1, calls[1].TargetIds.Length, "Earlier queued drag must send only to captured {A}, not newly joined B");
            AssertEqual("inst-A", calls[1].TargetIds[0], "Captured target ID must be inst-A");

            // Stale 20% receipt while second write is still in flight must also not pull UI back
            session.UpdateFrom(staleSnap20WithAB, isRoutingSupported: true);
            AssertEqual(80.0, session.VolumePercent, "Stale 20% receipt must not revert UI while 80% push is in flight");

            gate2.SetResult(AudioCommandResult.Ok());
            AssertEqual(80.0, session.VolumePercent, "Final UI value should remain 80");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestF10ConcurrentDisposeAsync()
    {
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(new FakeMMDevice("dev-1"));

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        engine.StartAsync().GetAwaiter().GetResult();

        using var startGate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(async () =>
            {
                startGate.Wait();
                await engine.DisposeAsync();
            }))
            .ToArray();

        startGate.Set();
        AssertTrue(Task.WhenAll(tasks).Wait(TimeSpan.FromSeconds(5)),
            "Concurrent DisposeAsync calls on started AudioEngine timed out");
        AssertTrue(tasks.All(t => t.Status == TaskStatus.RanToCompletion),
            "All concurrent DisposeAsync calls must complete without fault or cancellation");

        // Subsequent DisposeAsync must also succeed idempotently
        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Also verify concurrent DisposeAsync on an unstarted AudioEngine
        var unstartedEngine = new AudioEngine();
        using var unstartedGate = new ManualResetEventSlim(false);
        var unstartedTasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () =>
            {
                unstartedGate.Wait();
                await unstartedEngine.DisposeAsync();
            }))
            .ToArray();
        unstartedGate.Set();
        AssertTrue(Task.WhenAll(unstartedTasks).Wait(TimeSpan.FromSeconds(5)),
            "Concurrent DisposeAsync calls on unstarted AudioEngine timed out");
        AssertTrue(unstartedTasks.All(t => t.Status == TaskStatus.RanToCompletion),
            "All concurrent DisposeAsync calls on unstarted AudioEngine must succeed");
    }

    private static void TestF11SettingsSaveReadBackFailureReturnsFalse()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EarTrumpetNextTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string settingsPath = Path.Combine(tempDir, "settings.json");

        try
        {
            bool allowRead = true;
            int writeCalls = 0;

            var settings = new SettingsService(
                settingsPath,
                enableRegistrySync: true,
                readStartupRegistry: (out bool enabled) =>
                {
                    if (!allowRead)
                    {
                        enabled = false;
                        return false;
                    }
                    enabled = false;
                    return true;
                },
                writeStartupRegistry: _ =>
                {
                    writeCalls++;
                    return true;
                });

            AssertTrue(!settings.Current.StartWithWindows, "Initial StartWithWindows should be false");

            // Simulate write succeeding while read-back fails
            allowRead = false;
            settings.Current.StartWithWindows = true;
            bool saved = settings.Save();

            AssertEqual(1, writeCalls, "Startup registry writer should have been invoked");
            AssertTrue(!saved, "SettingsService.Save() must return false when registry read-back fails");
            AssertTrue(settings.Current.StartWithWindows,
                "Read-back failure after successful write must not silently reset StartWithWindows to false");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestIconRetryBackoff()
    {
        const string missing = "missing.exe";
        const string transient = "transient.exe";
        var now = DateTime.UnixEpoch;
        var icon = CreateFrozenIcon();
        int attempts = 0;
        bool recovered = false;
        var cache = new AppIconCache(path =>
        {
            if (path == transient)
            {
                return recovered ? icon : null;
            }

            if (++attempts == 2)
            {
                throw new IOException("Transient icon failure");
            }

            return null;
        }, () => now);

        foreach (int seconds in new[] { 30, 60, 120 })
        {
            AssertTrue(cache.ShouldRetryLoad(missing), "Load should be eligible at the deadline");
            AssertTrue(cache.GetIconAsync(missing).GetAwaiter().GetResult() == null, "Expected a failed load");
            var deadline = now.AddSeconds(seconds);
            var entry = cache.GetEntry(missing) ?? throw new InvalidOperationException("Failure was not cached");
            AssertEqual(attempts, entry.FailureCount);
            AssertEqual(deadline, entry.NextRetryUtc);

            now = deadline.AddTicks(-1);
            AssertTrue(!cache.ShouldRetryLoad(missing), "Retry allowed one tick too early");
            AssertTrue(cache.GetIconAsync(missing).GetAwaiter().GetResult() == null, "Expected a negative hit");
            AssertEqual(entry.FailureCount, attempts, "Early lookup invoked the loader");
            now = deadline;
        }

        cache.GetIconAsync(missing).GetAwaiter().GetResult();
        var capped = cache.GetEntry(missing) ?? throw new InvalidOperationException("Missing capped entry");
        AssertEqual(4, capped.FailureCount);
        AssertEqual(DateTime.MaxValue, capped.NextRetryUtc);

        cache.GetIconAsync(transient).GetAwaiter().GetResult();
        AssertEqual<int?>(1, cache.GetEntry(transient)?.FailureCount);
        recovered = true;
        now = now.AddSeconds(30);
        AssertTrue(ReferenceEquals(icon, cache.GetIconAsync(transient).GetAwaiter().GetResult()), "Retry should succeed");
        AssertEqual<int?>(0, cache.GetEntry(transient)?.FailureCount);

        now = DateTime.MaxValue;
        AssertTrue(!cache.ShouldRetryLoad(missing), "Capped failures must wait for eviction");
        cache.GetIconAsync(missing).GetAwaiter().GetResult();
        AssertEqual(4, attempts, "A capped entry must never load again");
    }

    private static void TestNegativeIconEviction()
    {
        const string missing = "missing.exe";
        var now = DateTime.UnixEpoch;
        var icon = CreateFrozenIcon();
        var cache = new AppIconCache(path => path == missing ? null : icon, () => now);
        foreach (int seconds in new[] { 0, 30, 60, 120 })
        {
            now = now.AddSeconds(seconds);
            cache.GetIconAsync(missing).GetAwaiter().GetResult();
        }

        var capped = cache.GetEntry(missing) ?? throw new InvalidOperationException("Missing negative entry");
        AssertEqual(DateTime.MaxValue, capped.NextRetryUtc);
        for (int i = 1; i < AppIconCache.MaxCacheEntries; i++)
        {
            now = now.AddTicks(1);
            cache.GetIconAsync($"app{i}.exe").GetAwaiter().GetResult();
        }

        for (int i = 0; i < 10; i++)
        {
            now = now.AddTicks(1);
            AssertTrue(cache.TryGetCachedIcon(missing) == null, "Expected a synchronous negative hit");
            AssertTrue(cache.GetIconAsync(missing).GetAwaiter().GetResult() == null, "Expected an async negative hit");
            AssertTrue(ReferenceEquals(capped, cache.GetEntry(missing)), "Negative hits must not rewrite the entry");
        }

        // The oldest quarter should include the failure, leaving this first survivor intact.
        string survivor = $"app{AppIconCache.MaxCacheEntries / 4}.exe";
        cache.GetIconAsync("new.exe").GetAwaiter().GetResult();
        AssertTrue(cache.GetEntry(missing) == null && cache.ShouldRetryLoad(missing), "Permanent failure should have been evicted");
        AssertTrue(ReferenceEquals(icon, cache.TryGetCachedIcon(survivor)), "Valid icon displaced by negative hits");
    }

    private static void TestShellFallbackStaWorker()
    {
        static Thread CaptureThread()
        {
            var thread = Thread.CurrentThread;
            AssertTrue(thread.IsBackground, "Shell worker should run in the background");
            AssertEqual(ApartmentState.STA, thread.GetApartmentState());
            return thread;
        }

        var worker = new ShellFallbackStaWorker(TimeSpan.FromMilliseconds(80));
        var timeout = TimeSpan.FromSeconds(5);
        var expected = new IOException("Shell request failed");
        using var release = new ManualResetEventSlim();
        var first = worker.RunAsync(() =>
        {
            AssertTrue(release.Wait(timeout), "Timed out queuing shell requests");
            return CaptureThread();
        });
        var failed = worker.RunAsync<int>(() => throw expected);
        var next = worker.RunAsync(CaptureThread);
        release.Set();

        var original = first.WaitAsync(timeout).GetAwaiter().GetResult();
        var reused = next.WaitAsync(timeout).GetAwaiter().GetResult();
        AssertTrue(ReferenceEquals(original, reused), "Worker should survive a failed request");
        AssertTrue(ReferenceEquals(expected, failed.Exception?.InnerException), "Worker should propagate the original exception");
        AssertTrue(original.Join(timeout), "Idle shell thread should exit");

        var restarted = worker.RunAsync(CaptureThread).WaitAsync(timeout).GetAwaiter().GetResult();
        AssertTrue(!ReferenceEquals(original, restarted), "A new request should start a fresh STA thread");
        AssertTrue(restarted.Join(timeout), "Restarted shell thread should also exit when idle");
    }

    private static BitmapSource CreateFrozenIcon()
    {
        var fakeIcon = BitmapSource.Create(
            1, 1, 96, 96,
            PixelFormats.Bgra32,
            null,
            new byte[] { 255, 0, 0, 255 },
            4);
        fakeIcon.Freeze();
        return fakeIcon;
    }

    private static void TestF12SharedExeIconCacheAdoption()
    {
        var fakeIcon = CreateFrozenIcon();
        const string sharedExe = @"C:\Apps\SharedIconApp.exe";
        int loadCalls = 0;
        using var loaderStarted = new ManualResetEventSlim(false);
        using var releaseLoader = new ManualResetEventSlim(false);

        var iconCache = new AppIconCache(_ =>
        {
            Interlocked.Increment(ref loadCalls);
            loaderStarted.Set();
            releaseLoader.Wait(TimeSpan.FromSeconds(5));
            return fakeIcon;
        });

        var snap1 = MakeSession("inst-icon-1", 501, "App1", sharedExe, Guid.NewGuid());
        var snap2 = MakeSession("inst-icon-2", 502, "App2", sharedExe, Guid.NewGuid());
        var snap3 = MakeSession("inst-icon-3", 503, "App3", sharedExe, Guid.NewGuid());

        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true, snap1));
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            var row1 = new AudioSessionViewModel(snap1, true, engine, settings, iconCache, _ => { });
            AssertTrue(loaderStarted.Wait(TimeSpan.FromSeconds(5)), "Shared icon loader should start");

            var row2 = new AudioSessionViewModel(snap2, true, engine, settings, iconCache, _ => { });
            // Calling UpdateFrom while load is in-flight should remain empty without triggering duplicate loads
            row2.UpdateFrom(snap2, true);
            AssertTrue(row1.Icon == null && row2.Icon == null, "Both rows should have null Icon while load is in-flight");

            var row1Loaded = WaitForIconAdoption(row1);
            var row2Loaded = WaitForIconAdoption(row2);

            // Release the single shared load and verify both empty-icon rows adopt the icon
            releaseLoader.Set();
            AssertTrue(row1Loaded.Wait(TimeSpan.FromSeconds(5)), "row1 should adopt asynchronously loaded icon");
            AssertTrue(row2Loaded.Wait(TimeSpan.FromSeconds(5)), "row2 should adopt asynchronously loaded icon");
            AssertTrue(ReferenceEquals(fakeIcon, row1.Icon) && row1.HasIcon, "row1 must adopt fakeIcon");
            AssertTrue(ReferenceEquals(fakeIcon, row2.Icon) && row2.HasIcon, "row2 must adopt fakeIcon");
            AssertEqual(1, Volatile.Read(ref loadCalls), "Shared EXE path should only invoke icon loader once");

            // Row created or updated when cache already holds a successful icon must adopt it immediately
            var row3 = new AudioSessionViewModel(snap3, true, engine, settings, iconCache, _ => { });
            AssertTrue(ReferenceEquals(fakeIcon, row3.Icon) && row3.HasIcon, "Row sharing cached EXE must adopt icon immediately");
            AssertEqual(1, Volatile.Read(ref loadCalls), "Cached icon must be reused without invoking loader again");

            // Empty-icon row initially without EXE path adopts cached icon on UpdateFrom
            var snapEmpty = MakeSession("inst-icon-4", 504, "App4", null, Guid.NewGuid());
            var row4 = new AudioSessionViewModel(snapEmpty, true, engine, settings, iconCache, _ => { });
            AssertTrue(row4.Icon == null, "Row without EXE path should initially have null icon");
            row4.UpdateFrom(snapEmpty with { ExecutablePath = sharedExe }, true);
            AssertTrue(ReferenceEquals(fakeIcon, row4.Icon) && row4.HasIcon,
                "Empty-icon row must adopt already-cached icon on UpdateFrom");
            AssertEqual(1, Volatile.Read(ref loadCalls), "UpdateFrom cache adoption must not re-invoke loader");
        }
        finally
        {
            releaseLoader.Set();
            TryDeleteDir(tempDir);
        }
    }

    private static Task<bool> WaitForIconAdoption(AudioSessionViewModel row)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PropertyChangedEventHandler? handler = null;
        handler = (_, e) =>
        {
            if (e.PropertyName == nameof(AudioSessionViewModel.Icon) && row.Icon != null)
            {
                row.PropertyChanged -= handler;
                tcs.TrySetResult(true);
            }
        };
        row.PropertyChanged += handler;
        if (row.Icon != null)
        {
            row.PropertyChanged -= handler;
            tcs.TrySetResult(true);
        }
        return tcs.Task;
    }

    private static void TestF13FlyoutPositionerSmallScreenBounds()
    {
        var bounds = FlyoutPositioner.ComputeLayoutBounds(180, 120);
        AssertTrue(bounds.Width > 0 && bounds.Width <= 180.0, $"Width must be in (0, 180], actual {bounds.Width}");
        AssertTrue(bounds.MaxHeight > 0 && bounds.MaxHeight <= 120.0, $"MaxHeight must be in (0, 120], actual {bounds.MaxHeight}");
        AssertTrue(bounds.MinHeight > 0 && bounds.MinHeight <= bounds.MaxHeight,
            $"MinHeight ({bounds.MinHeight}) must be in (0, MaxHeight ({bounds.MaxHeight})]");
    }

    private static void TestN1TransientGetProcessIdPreservesBaseline()
    {
        const int eFail = unchecked((int)0x80004005);
        const int deviceInvalidated = unchecked((int)0x88890004);
        var groupAB = new Guid("22222222-3333-4444-5555-666666666666");

        var sessionA = new FakeAudioSessionControl("inst-A", 999_301, "AppAB", groupAB, volume: 0.5f);
        var sessionB = new FakeAudioSessionControl("inst-B", 999_301, "AppAB", groupAB, volume: 0.5f);

        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(sessionA, sessionB);

        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            var devSnap = engine.CurrentState.Devices.Single();
            AssertEqual(1, devSnap.Sessions.Count, "A and B should initially form 1 group");
            AssertEqual(2, devSnap.Sessions[0].GroupedInstanceIds.Count, "Group should contain A and B");

            // Transient GetProcessId failure on B must NOT split group or corrupt trusted baseline
            sessionB.GetProcessIdHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult();
            devSnap = engine.CurrentState.Devices.Single();
            AssertEqual(1, devSnap.Sessions.Count, "Transient GetProcessId failure must not split A+B into 2 rows");
            AssertEqual(2, devSnap.Sessions[0].GroupedInstanceIds.Count, "Group must still contain A and B");

            // Next round: B fails GetState too -> fallback must still use uncorrupted A+B baseline
            sessionB.GetStateHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult();
            devSnap = engine.CurrentState.Devices.Single();
            AssertEqual(1, devSnap.Sessions.Count, "Fallback after transient GetProcessId failure must still keep 1 group");
            AssertEqual(2, devSnap.Sessions[0].GroupedInstanceIds.Count, "Fallback group must still have A and B");

            // Definite terminal error on GetProcessId must clean up B immediately
            sessionB.GetStateHResult = 0;
            sessionB.GetProcessIdHResult = deviceInvalidated;
            engine.RefreshAsync().GetAwaiter().GetResult();
            devSnap = engine.CurrentState.Devices.Single();
            AssertEqual(1, devSnap.Sessions.Count, "Only A should remain after B terminal GetProcessId error");
            AssertEqual(1, devSnap.Sessions[0].GroupedInstanceIds.Count, "Terminated B must be removed from group");
            AssertEqual("inst-A", devSnap.Sessions[0].GroupedInstanceIds[0], "Remaining session must be inst-A");
            AssertEqual(1, sessionB.UnregisterCount, "Terminated B must be unregistered");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestN2NotificationSessionTransientSurvivalAndExpiredCallback()
    {
        const int eFail = unchecked((int)0x80004005);
        var sessionC = new FakeAudioSessionControl("inst-C", 999_401, "NotifyApp", Guid.NewGuid(), volume: 0.7f);
        var sm = new FakeAudioSessionManager2();
        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            sm.NotifySessionCreated(sessionC);
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(engine.CurrentState.Devices[0].Sessions.Any(s => s.InstanceId == "inst-C"),
                "Notification-only session C should be tracked");

            // 4 consecutive ordinary E_FAILs on GetState must NOT permanently delete C
            sessionC.GetStateHResult = eFail;
            for (int i = 0; i < 4; i++)
            {
                engine.RefreshAsync().GetAwaiter().GetResult();
                AssertTrue(engine.CurrentState.Devices[0].Sessions.Any(s => s.InstanceId == "inst-C"),
                    $"Notification session C must survive transient E_FAIL #{i + 1}");
                AssertEqual(0, sessionC.UnregisterCount, $"Session C must not be unregistered on transient E_FAIL #{i + 1}");
            }

            // 5th pass recovers cleanly
            sessionC.GetStateHResult = 0;
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(engine.CurrentState.Devices[0].Sessions.Any(s => s.InstanceId == "inst-C"),
                "Notification session C should recover on 5th pass");

            // OnStateChanged(Expired) recorded -> cleaned up even if subsequent GetState transiently fails
            sessionC.GetStateHResult = eFail;
            sessionC.NotifyStateChanged(AudioSessionState.Expired);
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(!engine.CurrentState.Devices[0].Sessions.Any(s => s.InstanceId == "inst-C"),
                "Session C must be removed once OnStateChanged(Expired) is received");
            AssertEqual(1, sessionC.UnregisterCount, "Expired session C must be unregistered");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestN3SameRcwRepairBalancesComReleases()
    {
        const int eFail = unchecked((int)0x80004005);
        var sharedVol = new FakeAudioEndpointVolume { Volume = 0.6f };
        int activateCount = 0;
        int releaseCount = 0;

        var dev = new FakeMMDevice("dev-1", endpointVolume: sharedVol)
        {
            EndpointVolumeFactory = () =>
            {
                Interlocked.Increment(ref activateCount);
                return sharedVol; // Same object instance simulating same RCW
            }
        };
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L)
        {
            OnReleaseComObject = obj =>
            {
                if (ReferenceEquals(obj, sharedVol))
                {
                    Interlocked.Increment(ref releaseCount);
                }
            }
        };

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertEqual(1, Volatile.Read(ref activateCount), "Initial activation count should be 1");
            AssertEqual(0, Volatile.Read(ref releaseCount), "No release yet while active");

            // 1. Fault endpoint volume; probe on repair fails -> candidate (same RCW) MUST be released once
            sharedVol.GetMasterVolumeLevelScalarHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult(); // Marks _endpointVolumeFaulted
            int releasesBeforeFailedRepair = Volatile.Read(ref releaseCount);
            int activatesBeforeFailedRepair = Volatile.Read(ref activateCount);

            engine.RefreshAsync().GetAwaiter().GetResult(); // Attempts repair, probe fails
            AssertEqual(activatesBeforeFailedRepair + 1, Volatile.Read(ref activateCount), "Failed repair should activate candidate once");
            AssertEqual(releasesBeforeFailedRepair + 1, Volatile.Read(ref releaseCount),
                "Failed repair returning same RCW must still release candidate reference once");

            // 2. Endpoint recovers; repair succeeds -> old share (same RCW) MUST be released once
            sharedVol.GetMasterVolumeLevelScalarHResult = 0;
            int releasesBeforeSuccessRepair = Volatile.Read(ref releaseCount);
            int activatesBeforeSuccessRepair = Volatile.Read(ref activateCount);

            engine.RefreshAsync().GetAwaiter().GetResult(); // Repair succeeds
            AssertEqual(activatesBeforeSuccessRepair + 1, Volatile.Read(ref activateCount), "Successful repair should activate candidate once");
            AssertEqual(releasesBeforeSuccessRepair + 1, Volatile.Read(ref releaseCount),
                "Successful repair returning same RCW must still release old held reference once");
            AssertTrue(engine.CurrentState.Devices[0].IsVolumeAvailable, "Device volume should be available after repair");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        // After Dispose, total releases must exactly equal total activations
        AssertEqual(Volatile.Read(ref activateCount), Volatile.Read(ref releaseCount),
            "Total COM releases for shared RCW must exactly balance total activations");
    }

    private static void TestN4RoutingSkipsUnverifiedSessionState()
    {
        const int eFail = unchecked((int)0x80004005);
        const int targetPid = 999_501;
        var bridge = new FakeAudioPolicyConfigBridge();
        var session = new FakeAudioSessionControl("inst-route", targetPid, "RouteApp", Guid.NewGuid());
        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(session);

        var dev1 = new FakeMMDevice("dev-1", sessionManager: sm);
        var dev2 = new FakeMMDevice("dev-2");
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev1);
        enumerator.Devices.Add(dev2);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: bridge,
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();

            // GetState returns ordinary E_FAIL -> must NOT write persisted route
            session.GetStateHResult = eFail;
            var res = engine.RouteProcessesToDeviceAsync(
                new[] { targetPid },
                "dev-2",
                includeCommunications: true,
                expectedInstanceIds: new[] { "inst-route" }).GetAwaiter().GetResult();

            AssertTrue(!res.Succeeded && !res.PartiallySucceeded, "Routing with unverified GetState E_FAIL must fail");
            AssertEqual(0, bridge.CountSetCallsForPid(targetPid), "Must not invoke SetPersistedDefaultAudioEndpoint when GetState fails");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestN5ExplicitRemovalConsumedOnFullEnumFailure()
    {
        const int eFail = unchecked((int)0x80004005);
        var devA = new FakeMMDevice("dev-A");
        var devB = new FakeMMDevice("dev-B");
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-A",
            DefaultCommunicationsDeviceId = "dev-A"
        };
        enumerator.Devices.Add(devA);
        enumerator.Devices.Add(devB);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertEqual(2, engine.CurrentState.Devices.Count, "Initially 2 devices");

            // Explicit removal of dev-A followed by full EnumAudioEndpoints non-fatal failure
            enumerator.EnumAudioEndpointsHResult = eFail;
            enumerator.NotifyDeviceRemoved("dev-A");
            engine.RefreshAsync().GetAwaiter().GetResult();

            var state = engine.CurrentState;
            AssertTrue(!state.Devices.Any(d => d.DeviceId == "dev-A"),
                "Explicitly removed dev-A must be evicted from snapshot even when EnumAudioEndpoints fails");
            AssertTrue(state.Devices.Any(d => d.DeviceId == "dev-B"),
                "Unaffected dev-B must remain in snapshot");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestN6UnrelatedSaveAfterRegistryReadFailureDoesNotWriteStartup()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "EarTrumpetNextTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string settingsPath = Path.Combine(tempDir, "settings.json");

        int writeCalls = 0;
        bool readShouldFail = true;

        try
        {
            var settings = new SettingsService(
                settingsPath,
                enableRegistrySync: true,
                readStartupRegistry: (out bool enabled) =>
                {
                    if (readShouldFail)
                    {
                        enabled = false;
                        return false;
                    }
                    enabled = true; // Real startup entry is actually enabled
                    return true;
                },
                writeStartupRegistry: _ =>
                {
                    Interlocked.Increment(ref writeCalls);
                    return true;
                });

            // Initial read failed & JSON missing -> StartWithWindows defaulted to false.
            // Now registry permission recovers, and user toggles an unrelated setting (ShowPeakMeters).
            readShouldFail = false;
            settings.Current.ShowPeakMeters = false;
            bool saved = settings.Save();

            AssertTrue(saved, "Unrelated setting save should succeed");
            AssertEqual(0, Volatile.Read(ref writeCalls),
                "Unrelated Save after initial registry read failure must NOT blindly write startup registry");
            AssertTrue(settings.Current.StartWithWindows,
                "Read-only probe during unrelated Save should refresh real StartWithWindows=true without overwriting it");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestN7InitialActivationFailureSchedulesRepair()
    {
        const int eFail = unchecked((int)0x80004005);
        int failInitialActivations = 1;
        var healthyVol = new FakeAudioEndpointVolume { Volume = 0.85f };
        var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var dev = new FakeMMDevice("dev-1", endpointVolume: healthyVol)
        {
            EndpointVolumeActivateHandler = () =>
            {
                if (Interlocked.Decrement(ref failInitialActivations) >= 0)
                {
                    return (eFail, null);
                }
                return (0, healthyVol);
            }
        };
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        engine.StateChanged += (_, s) =>
        {
            if (s.Devices.Count == 1 && s.Devices[0].IsVolumeAvailable)
            {
                recoveredTcs.TrySetResult(true);
            }
        };

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(!engine.CurrentState.Devices[0].IsVolumeAvailable,
                "Initial endpoint volume activation failure should start with IsVolumeAvailable=false");

            // Without manual RefreshAsync, the scheduled repair refresh must autonomously recover volume availability
            AssertTrue(recoveredTcs.Task.Wait(TimeSpan.FromSeconds(5)),
                "New device with initial activation failure must autonomously schedule repair and recover");
            AssertTrue(engine.CurrentState.Devices[0].IsVolumeAvailable,
                "Recovered device must report IsVolumeAvailable=true");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestM1ReactivatedDeviceNotEvictedOnEnumFailure()
    {
        const int eFail = unchecked((int)0x80004005);
        var devA = new FakeMMDevice("dev-A");
        var devB = new FakeMMDevice("dev-B");
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-A",
            DefaultCommunicationsDeviceId = "dev-A"
        };
        enumerator.Devices.Add(devA);
        enumerator.Devices.Add(devB);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertEqual(2, engine.CurrentState.Devices.Count, "Initially 2 devices");

            // Case 1: Pause inside EnumAudioEndpoints (AFTER removedSnapshot is captured) and re-activate dev-A.
            // ConsumeExplicitDeviceRemovalsOnEnumFailure MUST NOT evict dev-A because TryRemove(kv) fails.
            enumerator.EnumAudioEndpointsHResult = eFail;
            enumerator.NotifyDeviceRemoved("dev-A");
            enumerator.OnBeforeEnumAudioEndpoints = () =>
            {
                enumerator.OnBeforeEnumAudioEndpoints = null;
                enumerator.NotifyDeviceAdded("dev-A");
            };
            engine.RefreshAsync().GetAwaiter().GetResult();

            AssertTrue(engine.CurrentState.Devices.Any(d => d.DeviceId == "dev-A"),
                "Re-activated dev-A during EnumAudioEndpoints must NOT be evicted by stale removedSnapshot");
            AssertTrue(engine.CurrentState.Devices.Any(d => d.DeviceId == "dev-B"),
                "dev-B must remain in snapshot");

            // Case 2: Pause inside EnumAudioEndpoints (AFTER removedSnapshot captures seq1), then re-add AND remove again (seq2).
            // The current pass must NOT consume seq2; the subsequent refresh consumes seq2 and evicts dev-A.
            enumerator.NotifyDeviceRemoved("dev-A");
            enumerator.OnBeforeEnumAudioEndpoints = () =>
            {
                enumerator.OnBeforeEnumAudioEndpoints = null;
                enumerator.NotifyDeviceAdded("dev-A");
                enumerator.NotifyDeviceRemoved("dev-A");
            };
            engine.RefreshAsync().GetAwaiter().GetResult();

            AssertTrue(engine.CurrentState.Devices.Any(d => d.DeviceId == "dev-A"),
                "Pass with stale seq1 must NOT consume newer seq2 removal marker");

            // Subsequent refresh captures and consumes seq2
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(!engine.CurrentState.Devices.Any(d => d.DeviceId == "dev-A"),
                "Next refresh should consume newer seq2 and evict dev-A");

            // Case 3: Partial-enumeration path (EnumAudioEndpoints succeeds, Item(0)=dev-A fails):
            // Re-add dev-A so it's tracked again, then capture seq1, re-add+remove(seq2) inside EnumAudioEndpoints while Item(0) fails.
            enumerator.EnumAudioEndpointsHResult = 0;
            enumerator.ItemOverride = null;
            enumerator.NotifyDeviceAdded("dev-A");
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertEqual(2, engine.CurrentState.Devices.Count, "dev-A should be tracked again before partial-enum test");

            enumerator.NotifyDeviceRemoved("dev-A");
            enumerator.ItemOverride = idx => idx == 0 ? (eFail, null) : (0, devB);
            enumerator.OnBeforeEnumAudioEndpoints = () =>
            {
                enumerator.OnBeforeEnumAudioEndpoints = null;
                enumerator.NotifyDeviceAdded("dev-A");
                enumerator.NotifyDeviceRemoved("dev-A");
            };
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(engine.CurrentState.Devices.Any(d => d.DeviceId == "dev-A"),
                "Partial enumeration with stale seq1 must NOT consume newer seq2 or evict dev-A");

            // Next partial-enum refresh captures and consumes seq2
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(!engine.CurrentState.Devices.Any(d => d.DeviceId == "dev-A"),
                "Next partial-enum refresh should consume seq2 and evict dev-A");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestM2FailedUnregisterAvoidsDuplicatesAndRetries()
    {
        const int eFail = unchecked((int)0x80004005);

        // Part A: Same-RCW unregister failure must not register a duplicate callback
        var sharedVol = new FakeAudioEndpointVolume { Volume = 0.6f };
        var devSame = new FakeMMDevice("dev-same", endpointVolume: sharedVol)
        {
            EndpointVolumeFactory = () => sharedVol
        };
        var enumSame = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-same",
            DefaultCommunicationsDeviceId = "dev-same"
        };
        enumSame.Devices.Add(devSame);

        var engineSame = new AudioEngine(
            enumeratorFactory: () => enumSame,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engineSame.StartAsync().GetAwaiter().GetResult();
            AssertEqual(1, sharedVol.ActiveCallbackCount, "Initially 1 registered callback");

            sharedVol.GetMasterVolumeLevelScalarHResult = eFail;
            engineSame.RefreshAsync().GetAwaiter().GetResult();

            sharedVol.GetMasterVolumeLevelScalarHResult = 0;
            sharedVol.UnregisterControlChangeNotifyHResult = eFail;
            engineSame.RefreshAsync().GetAwaiter().GetResult();

            AssertEqual(1, sharedVol.ActiveCallbackCount,
                "Failed unregister on same RCW must NOT register a duplicate callback");
            AssertEqual(1, sharedVol.RegisterCount,
                "RegisterControlChangeNotify should not be called a second time when old callback remains active on same RCW");

            sharedVol.UnregisterControlChangeNotifyHResult = 0;
        }
        finally
        {
            engineSame.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        AssertEqual(0, sharedVol.ActiveCallbackCount, "All callbacks must be cleanly unregistered on Dispose");

        // Part B: Different-RCW replacement for BOTH EndpointVolume (vol1->vol2) and SessionManager (sm1->sm2)
        // must retain original interface ownership when unregister fails and retry against the original interface!
        var vol1 = new FakeAudioEndpointVolume { Volume = 0.5f };
        var vol2 = new FakeAudioEndpointVolume { Volume = 0.8f };
        var sm1 = new FakeAudioSessionManager2();
        var sm2 = new FakeAudioSessionManager2();
        int volAct = 0;
        int smAct = 0;
        int vol1Releases = 0;
        int sm1Releases = 0;

        var devSwap = new FakeMMDevice("dev-swap", endpointVolume: vol1, sessionManager: sm1)
        {
            EndpointVolumeFactory = () => Interlocked.Increment(ref volAct) == 1 ? vol1 : vol2,
            SessionManagerFactory = () => Interlocked.Increment(ref smAct) == 1 ? sm1 : sm2
        };
        var enumSwap = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-swap",
            DefaultCommunicationsDeviceId = "dev-swap"
        };
        enumSwap.Devices.Add(devSwap);

        var engineSwap = new AudioEngine(
            enumeratorFactory: () => enumSwap,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L)
        {
            OnReleaseComObject = obj =>
            {
                if (ReferenceEquals(obj, vol1)) Interlocked.Increment(ref vol1Releases);
                if (ReferenceEquals(obj, sm1)) Interlocked.Increment(ref sm1Releases);
            }
        };

        try
        {
            engineSwap.StartAsync().GetAwaiter().GetResult();
            AssertEqual(1, vol1.ActiveCallbackCount, "vol1 initially has 1 callback");
            AssertTrue(sm1.RegisteredNotification != null, "sm1 initially has 1 session notification");

            // Fault both vol1 and sm1
            vol1.GetMasterVolumeLevelScalarHResult = eFail;
            sm1.GetSessionEnumeratorHResult = eFail;
            engineSwap.RefreshAsync().GetAwaiter().GetResult();

            // Fail unregister on BOTH vol1 and sm1 while replacing with vol2 and sm2
            vol1.UnregisterControlChangeNotifyHResult = eFail;
            sm1.UnregisterSessionNotificationHResult = eFail;
            engineSwap.RefreshAsync().GetAwaiter().GetResult();

            AssertEqual(1, vol1.ActiveCallbackCount, "vol1 still holds un-unregistered callback");
            AssertEqual(1, vol2.ActiveCallbackCount, "vol2 should have its own new callback");
            AssertEqual(0, Volatile.Read(ref vol1Releases), "vol1 ownership must be retained while unregister is pending");
            AssertTrue(sm1.RegisteredNotification != null, "sm1 still holds un-unregistered notification");
            AssertTrue(sm2.RegisteredNotification != null, "sm2 should have its own new notification");
            AssertEqual(0, Volatile.Read(ref sm1Releases), "sm1 ownership must be retained while unregister is pending");

            // Now allow unregister on vol1 and sm1 to succeed; next refresh drains stale credentials against original owners
            vol1.UnregisterControlChangeNotifyHResult = 0;
            sm1.UnregisterSessionNotificationHResult = 0;
            engineSwap.RefreshAsync().GetAwaiter().GetResult();

            AssertEqual(0, vol1.ActiveCallbackCount, "Retry must unregister callback against original vol1");
            AssertEqual(1, Volatile.Read(ref vol1Releases), "vol1 must be released once stale callback is unregistered");
            AssertTrue(sm1.RegisteredNotification == null, "Retry must unregister notification against original sm1");
            AssertEqual(1, Volatile.Read(ref sm1Releases), "sm1 must be released once stale notification is unregistered");
        }
        finally
        {
            engineSwap.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestM3TransientPidAndMuteFailureDoesNotReportAvailable()
    {
        const int eFail = unchecked((int)0x80004005);
        var sessionA = new FakeAudioSessionControl("inst-A", 999_601, "AppA", Guid.NewGuid(), volume: 0.6f, muted: true);
        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(sessionA);

        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            var initial = engine.CurrentState.Devices[0].Sessions.Single();
            AssertTrue(initial.IsMuted && initial.IsMuteAvailable && initial.IsVolumeAvailable,
                "Initial session should be muted with available volume and mute");

            // Both GetProcessId and GetMute fail transiently in the same pass
            sessionA.GetProcessIdHResult = eFail;
            sessionA.GetMuteHResult = eFail;
            sessionA.GetMasterVolumeHResult = eFail;
            engine.RefreshAsync().GetAwaiter().GetResult();

            var degraded = engine.CurrentState.Devices[0].Sessions.Single();
            AssertEqual("inst-A", degraded.InstanceId, "Identity should be preserved");
            AssertTrue(!degraded.IsMuteAvailable, "Failed GetMute must report IsMuteAvailable=false, not stale true");
            AssertTrue(!degraded.IsVolumeAvailable, "Failed GetMasterVolume must report IsVolumeAvailable=false, not stale true");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestM4SinglePidFailureDoesNotBlockUnrelatedPruning()
    {
        const int eFail = unchecked((int)0x80004005);
        var sessionA = new FakeAudioSessionControl("inst-A", 999_701, "AppA", Guid.NewGuid());
        var sessionB = new FakeAudioSessionControl("inst-B", 999_702, "AppB", Guid.NewGuid());
        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(sessionA, sessionB);

        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertEqual(2, engine.CurrentState.Devices[0].Sessions.Count, "Initially A and B");

            // Session A has transient GetProcessId failure, while unrelated session B disappears from enumerator
            sessionA.GetProcessIdHResult = eFail;
            sm.SetSessions(sessionA);
            engine.RefreshAsync().GetAwaiter().GetResult();

            var sessions = engine.CurrentState.Devices[0].Sessions;
            AssertEqual(1, sessions.Count, "Disappeared session B must still be pruned despite A's PID read failure");
            AssertEqual("inst-A", sessions[0].InstanceId, "Session A must remain");
            AssertEqual(1, sessionB.UnregisterCount, "Pruned session B must be unregistered");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestR14StateChangedExceptionIsolationAndDisposeGuard()
    {
        var sessionA = new FakeAudioSessionControl("inst-A", 999_801, "AppA", Guid.NewGuid(), volume: 0.5f);
        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(sessionA);

        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        int goodCalls = 0;
        engine.StateChanged += (_, _) => throw new InvalidOperationException("Simulated subscriber failure");
        engine.StateChanged += (_, _) => Interlocked.Increment(ref goodCalls);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();
            AssertTrue(Volatile.Read(ref goodCalls) >= 1, "Second subscriber must still receive initial state despite first throwing");

            int callsBeforeWrite = Volatile.Read(ref goodCalls);
            var writeRes = engine.SetDeviceVolumeAsync("dev-1", 0.42f).GetAwaiter().GetResult();
            AssertTrue(writeRes.Succeeded, "Subscriber exception must not poison SetDeviceVolumeAsync return value");
            AssertTrue(Math.Abs(dev.EndpointVolume.Volume - 0.42f) < 0.001f, "Device volume write should apply cleanly");
            AssertTrue(Volatile.Read(ref goodCalls) > callsBeforeWrite, "Good subscriber should receive post-write snapshot");

            // Worker thread must still be alive for subsequent commands
            engine.RefreshAsync().GetAwaiter().GetResult();
            AssertTrue(engine.CurrentState.IsConnected, "Engine must remain connected after subscriber exceptions");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        int callsAfterDispose = Volatile.Read(ref goodCalls);
        var postDisposeRes = engine.SetDeviceVolumeAsync("dev-1", 0.9f).GetAwaiter().GetResult();
        AssertTrue(!postDisposeRes.Succeeded, "Write after DisposeAsync must fail cleanly");
        AssertEqual(callsAfterDispose, Volatile.Read(ref goodCalls), "Disposed engine must not dispatch StateChanged");
    }

    private static void TestR15SessionEventsNullContextTriggersRefresh()
    {
        var sessionA = new FakeAudioSessionControl("inst-A", 999_802, "AppA", Guid.NewGuid(), volume: 0.5f);
        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(sessionA);

        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        var volumeUpdatedTcs = new TaskCompletionSource<AudioStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.StateChanged += (_, snap) =>
        {
            var s = snap.Devices.FirstOrDefault()?.Sessions.FirstOrDefault(x => x.InstanceId == "inst-A");
            if (s != null && Math.Abs(s.Volume - 0.25f) < 0.01f)
            {
                volumeUpdatedTcs.TrySetResult(snap);
            }
        };

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();

            // Simulate external volume change with NULL (IntPtr.Zero) EventContext
            sessionA.Volume = 0.25f;
            int hr = sessionA.NotifySimpleVolumeChanged(0.25f, false, IntPtr.Zero);
            AssertEqual(0, hr, "OnSimpleVolumeChanged(IntPtr.Zero) must return S_OK without NRE");

            // Other IAudioSessionEvents callbacks with IntPtr.Zero EventContext must also succeed cleanly
            AssertEqual(0, sessionA.NotifyDisplayNameChanged("AppA-New", IntPtr.Zero), "OnDisplayNameChanged(IntPtr.Zero) must return S_OK");
            AssertEqual(0, sessionA.NotifyIconPathChanged(string.Empty, IntPtr.Zero), "OnIconPathChanged(IntPtr.Zero) must return S_OK");
            AssertEqual(0, sessionA.NotifyChannelVolumeChanged(2, IntPtr.Zero, 0, IntPtr.Zero), "OnChannelVolumeChanged(IntPtr.Zero) must return S_OK");
            var newGroup = Guid.NewGuid();
            AssertEqual(0, sessionA.NotifyGroupingParamChanged(ref newGroup, IntPtr.Zero), "OnGroupingParamChanged(IntPtr.Zero) must return S_OK");

            AssertTrue(volumeUpdatedTcs.Task.Wait(TimeSpan.FromSeconds(3)),
                "OnSimpleVolumeChanged with IntPtr.Zero EventContext must schedule and publish refreshed volume");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestR16SanitizeScalarNonFiniteAndNullCollectionGuards()
    {
        const int eInvalidArg = unchecked((int)0x80070057);

        // SanitizeScalar unit checks
        AssertEqual(0f, AudioEngine.SanitizeScalar(float.NaN), "NaN should sanitize to 0");
        AssertEqual(0f, AudioEngine.SanitizeScalar(float.PositiveInfinity), "+Infinity should sanitize to 0");
        AssertEqual(0f, AudioEngine.SanitizeScalar(float.NegativeInfinity), "-Infinity should sanitize to 0");
        AssertEqual(0f, AudioEngine.SanitizeScalar(-0.25f), "Negative scalar should clamp to 0");
        AssertEqual(1f, AudioEngine.SanitizeScalar(1.75f), "Scalar > 1 should clamp to 1");
        AssertEqual(0.42f, AudioEngine.SanitizeScalar(0.42f), "Finite in-range scalar should remain unchanged");

        var sessionA = new FakeAudioSessionControl("inst-A", 999_803, "AppA", Guid.NewGuid(), volume: 0.5f);
        var sm = new FakeAudioSessionManager2();
        sm.SetSessions(sessionA);

        var dev = new FakeMMDevice("dev-1", sessionManager: sm);
        var enumerator = new FakeMMDeviceEnumerator
        {
            DefaultMultimediaDeviceId = "dev-1",
            DefaultCommunicationsDeviceId = "dev-1"
        };
        enumerator.Devices.Add(dev);

        var engine = new AudioEngine(
            enumeratorFactory: () => enumerator,
            policyConfigBridge: new FakeAudioPolicyConfigBridge(),
            processCreationTimeProvider: _ => 10_000L);

        try
        {
            engine.StartAsync().GetAwaiter().GetResult();

            // Non-finite volume rejected with EInvalidArg
            foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                var devRes = engine.SetDeviceVolumeAsync("dev-1", bad).GetAwaiter().GetResult();
                AssertTrue(!devRes.Succeeded && devRes.HResult == eInvalidArg, $"SetDeviceVolumeAsync({bad}) must fail with EInvalidArg");

                var sessRes = engine.SetSessionVolumeAsync("dev-1", new[] { "inst-A" }, bad).GetAwaiter().GetResult();
                AssertTrue(!sessRes.Succeeded && sessRes.HResult == eInvalidArg, $"SetSessionVolumeAsync({bad}) must fail with EInvalidArg");
            }

            // Null collections fail safely with EInvalidArg (no NRE)
            var nullVol = engine.SetSessionVolumeAsync("dev-1", null!, 0.5f).GetAwaiter().GetResult();
            AssertTrue(!nullVol.Succeeded && nullVol.HResult == eInvalidArg, "SetSessionVolumeAsync(null) must fail with EInvalidArg");

            var nullMute = engine.SetSessionMuteAsync("dev-1", null!, true).GetAwaiter().GetResult();
            AssertTrue(!nullMute.Succeeded && nullMute.HResult == eInvalidArg, "SetSessionMuteAsync(null) must fail with EInvalidArg");

            var nullRoute = engine.RouteProcessesToDeviceAsync(null!, "dev-1").GetAwaiter().GetResult();
            AssertTrue(!nullRoute.Succeeded && nullRoute.HResult == eInvalidArg, "RouteProcessesToDeviceAsync(null) must fail with EInvalidArg");

            // Driver returning NaN / Infinity must fall back to 0f in published snapshot
            dev.EndpointVolume.Volume = float.NaN;
            sessionA.Volume = float.PositiveInfinity;
            engine.RefreshAsync().GetAwaiter().GetResult();

            var snapDev = engine.CurrentState.Devices.Single();
            AssertEqual(0f, snapDev.Volume, "Driver NaN device volume must sanitize to 0f in snapshot");
            AssertEqual(0f, snapDev.Sessions.Single().Volume, "Driver +Infinity session volume must sanitize to 0f in snapshot");
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestR17SetDefaultDeviceRejectsBlankDeviceId()
    {
        const int eInvalidArg = unchecked((int)0x80070057);
        var engine = new AudioEngine();
        try
        {
            foreach (string? badId in new string?[] { null, "", "   " })
            {
                var res = engine.SetDefaultDeviceAsync(badId!).GetAwaiter().GetResult();
                AssertTrue(!res.Succeeded && res.HResult == eInvalidArg, $"SetDefaultDeviceAsync('{badId ?? "<null>"}') must fail with EInvalidArg");
            }
        }
        finally
        {
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void TestR18ProcessInfoResolverCacheAndDisplayNameIsolation()
    {
        // 1. CreationTimeUtcTicks == 0 must NOT be cached or false-hit across calls
        long mockCreationTime = 0L;
        var zeroTickResolver = new ProcessInfoResolver(_ => Volatile.Read(ref mockCreationTime));

        var firstZero = zeroTickResolver.Resolve(999_811, "EphemeralSessionA", isSystemSounds: false);
        AssertEqual("EphemeralSessionA", firstZero.DisplayName, "Session-specific name should be used for current call");
        AssertEqual(0L, firstZero.CreationTimeUtcTicks, "Zero creation time should be preserved in result");

        var secondZero = zeroTickResolver.Resolve(999_811, null, isSystemSounds: false);
        AssertTrue(!string.Equals(secondZero.DisplayName, "EphemeralSessionA", StringComparison.Ordinal),
            "Zero-tick entry must not pollute cache or leak previous session DisplayName");

        // 2. Cached process entry (CreationTimeUtcTicks != 0) must not be polluted by a session-level DisplayName
        var cachedResolver = new ProcessInfoResolver(_ => 123_456_789L);

        var sessionWithCustomName = cachedResolver.Resolve(999_812, "Browser Tab Audio", isSystemSounds: false);
        AssertEqual("Browser Tab Audio", sessionWithCustomName.DisplayName, "First session should receive its custom session DisplayName");

        var siblingSessionNoName = cachedResolver.Resolve(999_812, null, isSystemSounds: false);
        AssertTrue(!string.Equals(siblingSessionNoName.DisplayName, "Browser Tab Audio", StringComparison.Ordinal),
            "Sibling session without DisplayName must not inherit another session's DisplayName from process cache");
        AssertEqual("PID 999812", siblingSessionNoName.DisplayName, "Sibling session should fall back to process-level default DisplayName");

        var thirdSessionOtherName = cachedResolver.Resolve(999_812, "Second Tab Audio", isSystemSounds: false);
        AssertEqual("Second Tab Audio", thirdSessionOtherName.DisplayName, "Third session should receive its own session DisplayName");
    }

    private static void TestR19MuteFailureRollsBackUiAndReportsError()
    {
        var engine = new FakeAudioEngine(MakeState(isRoutingSupported: true,
            MakeSession("inst-1", 999_821, "Player", @"C:\player.exe", Guid.Empty, isMuted: false)))
        {
            NextCommandResult = AudioCommandResult.Fail(unchecked((int)0x80070005), "静音命令被拒绝")
        };

        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var devVm = vm.AllDevices[0];
            var sessVm = devVm.Sessions[0];

            // 1. AudioCommandResult.Fail -> UI IsMuted must roll back to false and report error
            devVm.IsMuted = true;
            AssertTrue(!devVm.IsMuted, "Device IsMuted must roll back to snapshot value (false) when SetDeviceMuteAsync fails");
            AssertTrue(vm.HasStatusMessage && vm.StatusMessage!.Contains("静音命令被拒绝"),
                "Device mute failure must surface error message");

            sessVm.IsMuted = true;
            AssertTrue(!sessVm.IsMuted, "Session IsMuted must roll back to snapshot value (false) when SetSessionMuteAsync fails");
            AssertTrue(vm.HasStatusMessage && vm.StatusMessage!.Contains("静音命令被拒绝"),
                "Session mute failure must surface error message");

            // 2. Thrown exception -> UI IsMuted must also roll back and report error
            engine.OnSetDeviceMute = _ => Task.FromException<AudioCommandResult>(new InvalidOperationException("设备静音异常"));
            engine.OnSetSessionMute = _ => Task.FromException<AudioCommandResult>(new InvalidOperationException("会话静音异常"));

            devVm.IsMuted = true;
            AssertTrue(!devVm.IsMuted, "Device IsMuted must roll back when SetDeviceMuteAsync throws");
            AssertTrue(vm.HasStatusMessage && vm.StatusMessage!.Contains("设备静音异常"),
                "Device mute exception must surface error message");

            sessVm.IsMuted = true;
            AssertTrue(!sessVm.IsMuted, "Session IsMuted must roll back when SetSessionMuteAsync throws");
            AssertTrue(vm.HasStatusMessage && vm.StatusMessage!.Contains("会话静音异常"),
                "Session mute exception must surface error message");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestR20DuplicateKeysAndDisposeCallbackGuards()
    {
        // Duplicate GroupKey in sessions + duplicate DeviceId in snapshot
        var dupSess1 = MakeSession("inst-1", 101, "AppA-1", @"C:\a.exe", Guid.Empty) with { GroupKey = "dup-group" };
        var dupSess2 = MakeSession("inst-2", 102, "AppA-2", @"C:\a.exe", Guid.Empty) with { GroupKey = "dup-group" };
        var otherSess = MakeSession("inst-3", 103, "AppB", @"C:\b.exe", Guid.Empty) with { GroupKey = "other-group" };

        var dev1a = new AudioDeviceSnapshot(
            "dev-1", "Speakers A", "Speakers", "Test", null, 0.5f, false, true, true, true,
            new[] { dupSess1, dupSess2, otherSess }, true);
        var dev1b = dev1a with { FriendlyName = "Speakers A Updated", Volume = 0.8f };
        var dev2 = new AudioDeviceSnapshot(
            "dev-2", "Headphones", "Headphones", "Test", null, 0.4f, false, false, false, true,
            Array.Empty<AudioSessionSnapshot>(), true);

        var dupState = new AudioStateSnapshot(
            Version: 1,
            Timestamp: DateTimeOffset.UtcNow,
            IsConnected: true,
            ErrorMessage: null,
            DefaultMultimediaDeviceId: "dev-1",
            DefaultCommunicationsDeviceId: "dev-1",
            Devices: new[] { dev1a, dev1b, dev2 },
            IsPerAppRoutingSupported: true,
            PerAppRoutingInitHResult: 0);

        var engine = new FakeAudioEngine(dupState);
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            var vm = new FlyoutViewModel(engine, settings, new AppIconCache());

            // Initial construction with duplicate DeviceId and duplicate GroupKey must not throw
            AssertEqual(2, vm.AllDevices.Count, "Duplicate DeviceId should collapse to 2 unique devices");
            AssertEqual("Speakers A Updated", vm.AllDevices[0].FriendlyName, "Duplicate DeviceId should update existing VM cleanly");
            AssertEqual(2, vm.AllDevices[0].Sessions.Count, "Duplicate GroupKey should collapse to 2 unique session rows");

            // Re-applying duplicate snapshot must also succeed without ArgumentException or ArgumentOutOfRangeException
            vm.ApplySnapshot(dupState with { Version = 2 });
            AssertEqual(2, vm.AllDevices.Count, "Re-applying duplicate DeviceId snapshot must keep 2 unique devices");
            AssertEqual(2, vm.AllDevices[0].Sessions.Count, "Re-applying duplicate GroupKey sessions must keep 2 unique rows");

            // Dispose FlyoutViewModel and verify callbacks short-circuit safely
            vm.Dispose();
            vm.ReportTransientError("post-dispose-error");
            AssertTrue(!vm.HasStatusMessage, "ReportTransientError must short-circuit after Dispose");

            vm.ApplySnapshot(dupState with { Version = 3, ErrorMessage = "post-dispose-engine-error", Devices = Array.Empty<AudioDeviceSnapshot>() });
            AssertEqual(2, vm.AllDevices.Count, "ApplySnapshot must short-circuit after Dispose");
            AssertTrue(!vm.HasStatusMessage, "Post-dispose ApplySnapshot must not mutate StatusMessage");

            engine.RaiseStateChanged(dupState with { Version = 4, ErrorMessage = "post-dispose-event" });
            settings.Current.ShowPeakMeters = false;
            settings.Save();
            AssertEqual(2, vm.AllDevices.Count, "Post-dispose engine/settings events must not mutate disposed FlyoutViewModel");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestR21SettingsSaveFailureRollsBackAndSuppressesEvent()
    {
        var settings = CreateTempSettings(out var tempDir, out var settingsPath);
        try
        {
            // Persist initial valid state
            settings.Current.ShowPeakMeters = true;
            settings.Current.ShowInactiveSessions = true;
            settings.Current.HiddenDeviceIds.Add("dev-keep");
            AssertTrue(settings.Save(), "Initial save should succeed");

            int settingsChangedCount = 0;
            settings.SettingsChanged += (_, _) => settingsChangedCount++;

            // Hold an exclusive lock on settings.json so atomic File.Replace / File.Move fails deterministically
            using (new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                settings.Current.ShowPeakMeters = false;
                settings.Current.ShowInactiveSessions = false;
                settings.Current.HiddenDeviceIds.Add("dev-unpersisted");

                bool saved = settings.Save();
                AssertTrue(!saved, "Save must return false when settings.json cannot be replaced on disk");
            }

            AssertEqual(0, settingsChangedCount, "SettingsChanged must NOT fire when disk write fails");
            AssertTrue(settings.Current.ShowPeakMeters, "ShowPeakMeters must roll back to last persisted value (true)");
            AssertTrue(settings.Current.ShowInactiveSessions, "ShowInactiveSessions must roll back to last persisted value (true)");
            AssertTrue(settings.IsDeviceHidden("dev-keep"), "Previously persisted hidden device must remain after rollback");
            AssertTrue(!settings.IsDeviceHidden("dev-unpersisted"), "Unpersisted hidden device must be rolled back");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestThemeServiceCoalescing()
    {
        using var service = new ThemeService();
        var queue = new Queue<Action>();
        int reloadCount = 0;

        // Burst of 3 preference notifications before UI dispatcher runs -> only 1 dispatch queued
        AssertTrue(service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++), "First broadcast should schedule a dispatch");
        AssertTrue(!service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++), "Second burst broadcast should be coalesced");
        AssertTrue(!service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++), "Third burst broadcast should be coalesced");
        AssertEqual(1, queue.Count, "Burst should queue exactly one UI dispatch");

        // Mid-reload broadcast schedules exactly one follow-up pass because flag is reset before reload runs
        bool midReloadFirstScheduled = false;
        bool midReloadSecondScheduled = true;
        var firstCallback = queue.Dequeue();
        firstCallback();
        AssertEqual(1, reloadCount, "First queued dispatch should invoke reload once");

        AssertTrue(service.TryScheduleThemeReload(queue.Enqueue, () =>
        {
            reloadCount++;
            midReloadFirstScheduled = service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++);
            midReloadSecondScheduled = service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++);
        }), "New broadcast after completion should schedule");
        AssertEqual(1, queue.Count, "Should have one queued callback");

        queue.Dequeue()();
        AssertEqual(2, reloadCount, "Outer reload should have executed");
        AssertTrue(midReloadFirstScheduled, "Broadcast arriving mid-reload must schedule a follow-up pass");
        AssertTrue(!midReloadSecondScheduled, "Second mid-reload broadcast must coalesce into the follow-up pass");
        AssertEqual(1, queue.Count, "Exactly one follow-up dispatch should be queued");

        queue.Dequeue()();
        AssertEqual(3, reloadCount, "Follow-up dispatch should invoke reload once");
        AssertEqual(0, queue.Count, "Queue should now be empty");

        // If dispatch throws, the flag must be reset so subsequent broadcasts are not permanently blocked
        bool threw = false;
        try
        {
            service.TryScheduleThemeReload(_ => throw new InvalidOperationException("dispatch failed"), () => reloadCount++);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }
        AssertTrue(threw, "Dispatch exception should propagate");
        AssertTrue(service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++),
            "Coalescing flag must reset if dispatch throws");
        AssertEqual(1, queue.Count, "Recovery schedule should queue one callback");

        // Dispose prevents queued callback from executing reload and rejects new schedules
        service.Dispose();
        queue.Dequeue()();
        AssertEqual(3, reloadCount, "Queued callback must not run reload after Dispose");
        AssertTrue(!service.TryScheduleThemeReload(queue.Enqueue, () => reloadCount++),
            "TryScheduleThemeReload must return false after Dispose");
    }

    private static void TestThemeServiceChangeDetection()
    {
        var accentA = Color.FromRgb(0x00, 0x67, 0xC0);
        var accentB = Color.FromRgb(0x60, 0xCD, 0xFF);

        // Initial apply must always reload even when incoming values match current/default values
        AssertTrue(
            ThemeService.ShouldReloadTheme(
                hasAppliedTheme: false,
                currentTaskbarLight: false,
                currentLight: false,
                currentAccent: accentA,
                nextTaskbarLight: false,
                nextLight: false,
                nextAccent: accentA),
            "Initial apply must reload even when values match defaults");

        // Unchanged values after initial apply must be suppressed
        AssertTrue(
            !ThemeService.ShouldReloadTheme(
                hasAppliedTheme: true,
                currentTaskbarLight: true,
                currentLight: false,
                currentAccent: accentA,
                nextTaskbarLight: true,
                nextLight: false,
                nextAccent: accentA),
            "Unchanged theme values must suppress reload");

        // Single-field change: IsTaskbarLightTheme
        AssertTrue(
            ThemeService.ShouldReloadTheme(
                hasAppliedTheme: true,
                currentTaskbarLight: true,
                currentLight: false,
                currentAccent: accentA,
                nextTaskbarLight: false,
                nextLight: false,
                nextAccent: accentA),
            "IsTaskbarLightTheme change must trigger reload");

        // Single-field change: IsLightTheme
        AssertTrue(
            ThemeService.ShouldReloadTheme(
                hasAppliedTheme: true,
                currentTaskbarLight: true,
                currentLight: false,
                currentAccent: accentA,
                nextTaskbarLight: true,
                nextLight: true,
                nextAccent: accentA),
            "IsLightTheme change must trigger reload");

        // Single-field change: AccentColor
        AssertTrue(
            ThemeService.ShouldReloadTheme(
                hasAppliedTheme: true,
                currentTaskbarLight: true,
                currentLight: false,
                currentAccent: accentA,
                nextTaskbarLight: true,
                nextLight: false,
                nextAccent: accentB),
            "AccentColor change must trigger reload");
    }

    private static void TestThemeDictionariesFreezeBrushesInXaml()
    {
        XNamespace wpfNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace poNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";
        XNamespace mcNs = "http://schemas.openxmlformats.org/markup-compatibility/2006";

        string repoRoot = FindRepoRoot();
        string darkPath = Path.Combine(repoRoot, "src", "EarTrumpetNext.App", "Themes", "Colors.Dark.xaml");
        string lightPath = Path.Combine(repoRoot, "src", "EarTrumpetNext.App", "Themes", "Colors.Light.xaml");

        var darkKeys = ValidateThemeBrushDictionary(darkPath, wpfNs, xNs, poNs, mcNs);
        var lightKeys = ValidateThemeBrushDictionary(lightPath, wpfNs, xNs, poNs, mcNs);

        AssertEqual(darkKeys.Count, lightKeys.Count, "Dark and light theme brush key counts must match");
        AssertTrue(darkKeys.SetEquals(lightKeys), "Dark and light theme dictionaries must define identical SolidColorBrush keys");
    }

    private static HashSet<string> ValidateThemeBrushDictionary(
        string path,
        XNamespace wpfNs,
        XNamespace xNs,
        XNamespace poNs,
        XNamespace mcNs)
    {
        AssertTrue(File.Exists(path), $"Theme dictionary not found: {path}");

        var doc = XDocument.Load(path);
        var root = doc.Root ?? throw new InvalidOperationException($"Missing root element in {path}");
        AssertEqual(wpfNs + "ResourceDictionary", root.Name, $"Root element in {Path.GetFileName(path)}");

        AssertEqual(
            poNs.NamespaceName,
            root.GetNamespaceOfPrefix("po")?.NamespaceName,
            $"xmlns:po declaration in {Path.GetFileName(path)}");
        AssertEqual(
            mcNs.NamespaceName,
            root.GetNamespaceOfPrefix("mc")?.NamespaceName,
            $"xmlns:mc declaration in {Path.GetFileName(path)}");

        var ignorable = root.Attribute(mcNs + "Ignorable")?.Value
            ?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        AssertTrue(
            ignorable != null && ignorable.Contains("po", StringComparer.Ordinal),
            $"mc:Ignorable must include 'po' in {Path.GetFileName(path)}");

        var brushes = root.Descendants(wpfNs + "SolidColorBrush").ToList();
        AssertTrue(brushes.Count > 0, $"Expected SolidColorBrush resources in {Path.GetFileName(path)}");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var brush in brushes)
        {
            string? key = brush.Attribute(xNs + "Key")?.Value;
            AssertTrue(!string.IsNullOrWhiteSpace(key), $"SolidColorBrush missing x:Key in {Path.GetFileName(path)}");
            AssertTrue(keys.Add(key!), $"Duplicate SolidColorBrush x:Key '{key}' in {Path.GetFileName(path)}");
            AssertEqual(
                "True",
                brush.Attribute(poNs + "Freeze")?.Value,
                $"SolidColorBrush '{key}' in {Path.GetFileName(path)} must set po:Freeze=\"True\"");
        }

        return keys;
    }

    private static string FindRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "EarTrumpetNext.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate EarTrumpetNext.sln from test directory.");
    }

    private static void TestThemeServiceFreezeFreezableResources()
    {
        var mutableBrush = new SolidColorBrush(Color.FromRgb(0x20, 0x40, 0x60));
        AssertTrue(!mutableBrush.IsFrozen && mutableBrush.CanFreeze, "Test setup brush should start mutable and freezable");

        var frozenBrush = new SolidColorBrush(Colors.White);
        frozenBrush.Freeze();

        var unfreezable = new UnfreezableTestObject();
        AssertTrue(!unfreezable.IsFrozen && !unfreezable.CanFreeze, "Unfreezable test object must report CanFreeze=false");

        var dict = new ResourceDictionary
        {
            ["MutableBrush"] = mutableBrush,
            ["FrozenBrush"] = frozenBrush,
            ["Unfreezable"] = unfreezable,
            ["TextValue"] = "keep-me",
            ["NumericValue"] = 12.0
        };

        ThemeService.FreezeFreezableResources(dict);

        AssertTrue(mutableBrush.IsFrozen, "Mutable SolidColorBrush should be frozen by FreezeFreezableResources");
        AssertTrue(ReferenceEquals(mutableBrush, dict["MutableBrush"]), "Frozen brush should remain stored under its key");
        AssertTrue(frozenBrush.IsFrozen && ReferenceEquals(frozenBrush, dict["FrozenBrush"]), "Already-frozen brush should remain valid");
        AssertTrue(!unfreezable.IsFrozen && ReferenceEquals(unfreezable, dict["Unfreezable"]), "Non-freezable entry must be skipped without throwing");
        AssertEqual("keep-me", (string)dict["TextValue"], "String resource should remain unchanged");
        AssertEqual(12.0, (double)dict["NumericValue"], "Numeric resource should remain unchanged");
    }

    private sealed class UnfreezableTestObject : Freezable
    {
        protected override Freezable CreateInstanceCore() => new UnfreezableTestObject();

        protected override bool FreezeCore(bool isChecking) => false;
    }

    private static void TestFlyoutWindowDeferredBackdropStateTransitions()
    {
        bool dirty = false;

        // Theme change while hidden defers backdrop and sets dirty flag
        AssertTrue(!FlyoutWindow.ShouldApplyBackdropOnThemeChanged(isVisible: false, ref dirty),
            "Hidden flyout must defer backdrop update on ThemeChanged");
        AssertTrue(dirty, "Hidden flyout must mark backdrop dirty");

        // Repeated theme change while still hidden stays deferred and dirty
        AssertTrue(!FlyoutWindow.ShouldApplyBackdropOnThemeChanged(isVisible: false, ref dirty),
            "Repeated ThemeChanged while hidden must stay deferred");
        AssertTrue(dirty, "Dirty flag must remain set while hidden");

        // ShowFlyout consumes pending update once and clears dirty flag
        AssertTrue(FlyoutWindow.ConsumePendingBackdropUpdate(ref dirty),
            "ShowFlyout must apply pending backdrop when dirty");
        AssertTrue(!dirty, "Dirty flag must be cleared after ShowFlyout consumes it");
        AssertTrue(!FlyoutWindow.ConsumePendingBackdropUpdate(ref dirty),
            "Subsequent ShowFlyout without theme change must not re-apply backdrop");

        // Theme change while visible applies immediately and keeps dirty flag clear
        dirty = true;
        AssertTrue(FlyoutWindow.ShouldApplyBackdropOnThemeChanged(isVisible: true, ref dirty),
            "Visible flyout must apply backdrop immediately on ThemeChanged");
        AssertTrue(!dirty, "Immediate apply on visible flyout must clear dirty flag");

        // SourceInitialized clears any pending dirty flag to avoid duplicate DWM calls
        AssertTrue(!FlyoutWindow.ShouldApplyBackdropOnThemeChanged(isVisible: false, ref dirty),
            "ThemeChanged before SourceInitialized marks dirty");
        AssertTrue(dirty, "Dirty flag should be set prior to SourceInitialized");
        FlyoutWindow.MarkBackdropAppliedOnSourceInitialized(ref dirty);
        AssertTrue(!dirty, "SourceInitialized must clear dirty flag");
        AssertTrue(!FlyoutWindow.ConsumePendingBackdropUpdate(ref dirty),
            "ShowFlyout after SourceInitialized must not run duplicate backdrop update");
    }

    private static void TestDeferredExpandedSessionsAndItemsControlBinding()
    {
        var defaultSession = MakeSession("inst-def-1", 1001, "Browser", @"C:\Apps\browser.exe", Guid.NewGuid());
        var secSessions = new[]
        {
            MakeSession("inst-sec-1", 2001, "Music", @"C:\Apps\music.exe", Guid.NewGuid(), volume: 0.4f),
            MakeSession("inst-sec-2", 2002, "Chat", @"C:\Apps\chat.exe", Guid.NewGuid(), isMuted: true),
            MakeSession("inst-sec-3", 2003, "Game", @"C:\Apps\game.exe", Guid.NewGuid(), volume: 0.9f)
        };

        var defaultDevice = new AudioDeviceSnapshot(
            DeviceId: "dev-default",
            FriendlyName: "Speakers (Default)",
            ShortName: "Speakers",
            Description: "Default Device",
            IconPath: null,
            Volume: 0.8f,
            IsMuted: false,
            IsDefaultMultimedia: true,
            IsDefaultCommunications: true,
            IsActive: true,
            Sessions: new[] { defaultSession },
            IsVolumeAvailable: true);

        var secondaryDevice = new AudioDeviceSnapshot(
            DeviceId: "dev-secondary",
            FriendlyName: "Headphones (Secondary)",
            ShortName: "Headphones",
            Description: "Secondary Device",
            IconPath: null,
            Volume: 0.6f,
            IsMuted: false,
            IsDefaultMultimedia: false,
            IsDefaultCommunications: false,
            IsActive: true,
            Sessions: secSessions,
            IsVolumeAvailable: true);

        var state = new AudioStateSnapshot(
            Version: 1,
            Timestamp: DateTimeOffset.UtcNow,
            IsConnected: true,
            ErrorMessage: null,
            DefaultMultimediaDeviceId: "dev-default",
            DefaultCommunicationsDeviceId: "dev-default",
            Devices: new[] { defaultDevice, secondaryDevice },
            IsPerAppRoutingSupported: true,
            PerAppRoutingInitHResult: 0);

        var engine = new FakeAudioEngine(state);
        var settings = CreateTempSettings(out var tempDir);
        try
        {
            using var vm = new FlyoutViewModel(engine, settings, new AppIconCache());
            var defVm = vm.VisibleDevices.Single(d => d.DeviceId == "dev-default");
            var secVm = vm.VisibleDevices.Single(d => d.DeviceId == "dev-secondary");

            AssertTrue(defVm.IsExpanded, "Default device should start expanded");
            AssertTrue(ReferenceEquals(defVm.Sessions, defVm.ExpandedSessions),
                "Expanded default device must expose Sessions via ExpandedSessions");

            AssertTrue(!secVm.IsExpanded, "Secondary device should start collapsed");
            AssertTrue(secVm.HasSessions, "Collapsed device must keep HasSessions accurate for expand toggle");
            AssertEqual(3, secVm.Sessions.Count, "Collapsed device must keep Sessions collection accurate");
            AssertTrue(secVm.ExpandedSessions == null, "Collapsed device must return null ExpandedSessions");

            var changedProps = new List<string?>();
            secVm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            var itemsControl = new System.Windows.Controls.ItemsControl { DataContext = secVm };
            itemsControl.SetBinding(
                System.Windows.Controls.ItemsControl.ItemsSourceProperty,
                new System.Windows.Data.Binding(nameof(AudioDeviceViewModel.ExpandedSessions)));

            AssertTrue(itemsControl.ItemsSource == null, "Collapsed ItemsControl must have null ItemsSource");
            AssertEqual(0, itemsControl.Items.Count, "Collapsed ItemsControl must have 0 realized items");

            secVm.IsExpanded = true;
            AssertTrue(changedProps.Contains(nameof(AudioDeviceViewModel.ExpandedSessions)),
                "Expanding must raise PropertyChanged for ExpandedSessions");
            AssertTrue(ReferenceEquals(secVm.Sessions, secVm.ExpandedSessions),
                "Expanded device must expose Sessions via ExpandedSessions");
            AssertEqual(3, itemsControl.Items.Count, "Expanded ItemsControl must realize all session items");

            changedProps.Clear();
            secVm.IsExpanded = false;
            AssertTrue(changedProps.Contains(nameof(AudioDeviceViewModel.ExpandedSessions)),
                "Collapsing must raise PropertyChanged for ExpandedSessions");
            AssertTrue(secVm.ExpandedSessions == null, "Collapsed device must release ExpandedSessions");
            AssertTrue(itemsControl.ItemsSource == null, "Collapsed ItemsControl must unbind ItemsSource");
            AssertEqual(0, itemsControl.Items.Count, "Collapsed ItemsControl must clear all session items");
            AssertTrue(secVm.HasSessions && secVm.Sessions.Count == 3,
                "Collapsing must preserve underlying Sessions and HasSessions state");

            secVm.IsExpanded = true;
            AssertEqual(3, itemsControl.Items.Count, "Re-expanding must restore all session items");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static void TestFlyoutPositionerApplyLayoutBounds()
    {
        var window = new Window
        {
            Width = 372,
            MinHeight = 140,
            MaxHeight = 720
        };

        // Already within 1.0 DIP tolerance -> no-op, no layout change
        bool unchanged = FlyoutPositioner.ApplyLayoutBounds(
            window,
            new FlyoutPositioner.FlyoutLayoutBounds(Width: 372.5, MaxHeight: 719.6, MinHeight: 140.4, MarginX: 12, MarginY: 12));
        AssertTrue(!unchanged, "Bounds within 1.0 DIP tolerance must not report layoutChanged");
        AssertEqual(372.0, window.Width, "No-op pass must not mutate Width");
        AssertEqual(140.0, window.MinHeight, "No-op pass must not mutate MinHeight");
        AssertEqual(720.0, window.MaxHeight, "No-op pass must not mutate MaxHeight");

        // Shrinking to tiny monitor work area clamps all bounds cleanly
        var tiny = FlyoutPositioner.ComputeLayoutBounds(180, 120);
        bool shrank = FlyoutPositioner.ApplyLayoutBounds(window, tiny);
        AssertTrue(shrank, "Clamping to smaller work area must report layoutChanged");
        AssertEqual(tiny.Width, window.Width, "Width clamped");
        AssertEqual(tiny.MinHeight, window.MinHeight, "MinHeight clamped");
        AssertEqual(tiny.MaxHeight, window.MaxHeight, "MaxHeight clamped");
        AssertTrue(window.MinHeight <= window.MaxHeight, "Clamped MinHeight must not exceed MaxHeight");

        // Re-applying identical bounds after pre-layout clamp must be a no-op
        bool secondPass = FlyoutPositioner.ApplyLayoutBounds(window, tiny);
        AssertTrue(!secondPass, "Second bounds pass with matching bounds must be a no-op");

        // Growing back to standard monitor restores full bounds
        var standard = FlyoutPositioner.ComputeLayoutBounds(1920, 1040);
        bool grew = FlyoutPositioner.ApplyLayoutBounds(window, standard);
        AssertTrue(grew, "Expanding to standard monitor must report layoutChanged");
        AssertEqual(standard.Width, window.Width, "Width restored");
        AssertEqual(standard.MinHeight, window.MinHeight, "MinHeight restored");
        AssertEqual(standard.MaxHeight, window.MaxHeight, "MaxHeight restored");
    }

    private static void TestFlyoutWindowOpenLayoutCoalescing()
    {
        // SizeChanged repositioning is suppressed while opening, pre-warming, or hidden
        AssertTrue(!FlyoutWindow.ShouldRepositionOnSizeChanged(isVisible: true, isPreWarming: false, isOpening: true),
            "SizeChanged must be suppressed while ShowFlyout is in flight");
        AssertTrue(!FlyoutWindow.ShouldRepositionOnSizeChanged(isVisible: true, isPreWarming: true, isOpening: false),
            "SizeChanged must be suppressed while PreWarm is running");
        AssertTrue(!FlyoutWindow.ShouldRepositionOnSizeChanged(isVisible: false, isPreWarming: false, isOpening: false),
            "SizeChanged must be suppressed while window is hidden");
        AssertTrue(FlyoutWindow.ShouldRepositionOnSizeChanged(isVisible: true, isPreWarming: false, isOpening: false),
            "SizeChanged must reposition when visible and not opening or pre-warming");

        // Deferred post-Show reposition skips when rendered bounds match pre-Show positioned bounds
        AssertTrue(!FlyoutWindow.ShouldRepositionAfterShow(
                isVisible: true, actualWidth: 372, actualHeight: 280,
                lastPositionedWidth: 372, lastPositionedHeight: 280),
            "Matching rendered dimensions must skip deferred reposition");
        AssertTrue(!FlyoutWindow.ShouldRepositionAfterShow(
                isVisible: true, actualWidth: 372.4, actualHeight: 280.3,
                lastPositionedWidth: 372, lastPositionedHeight: 280),
            "Sub-pixel drift within 0.5 DIP must skip deferred reposition");
        AssertTrue(!FlyoutWindow.ShouldRepositionAfterShow(
                isVisible: false, actualWidth: 372, actualHeight: 350,
                lastPositionedWidth: 372, lastPositionedHeight: 280),
            "Hidden window must never run deferred reposition");

        // Deferred post-Show reposition runs when height/width diverged or pre-Show size was unmeasured
        AssertTrue(FlyoutWindow.ShouldRepositionAfterShow(
                isVisible: true, actualWidth: 372, actualHeight: 340,
                lastPositionedWidth: 372, lastPositionedHeight: 280),
            "Diverged height must trigger deferred reposition");
        AssertTrue(FlyoutWindow.ShouldRepositionAfterShow(
                isVisible: true, actualWidth: 350, actualHeight: 280,
                lastPositionedWidth: 372, lastPositionedHeight: 280),
            "Diverged width must trigger deferred reposition");
        AssertTrue(FlyoutWindow.ShouldRepositionAfterShow(
                isVisible: true, actualWidth: 372, actualHeight: 280,
                lastPositionedWidth: double.NaN, lastPositionedHeight: double.NaN),
            "Unmeasured pre-Show dimensions must trigger deferred reposition");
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
        public Func<float, Task<AudioCommandResult>>? OnSetDeviceVolume { get; set; }
        public Func<float, Task<AudioCommandResult>>? OnSetSessionVolume { get; set; }
        public Func<IReadOnlyList<string>, float, Task<AudioCommandResult>>? OnSetSessionVolumeDetailed { get; set; }
        public Func<bool, Task<AudioCommandResult>>? OnSetDeviceMute { get; set; }
        public Func<bool, Task<AudioCommandResult>>? OnSetSessionMute { get; set; }

        public event EventHandler<AudioStateSnapshot>? StateChanged;
        public event EventHandler<AudioPeakSnapshot>? PeaksUpdated { add { } remove { } }

        public void RaiseStateChanged(AudioStateSnapshot snapshot)
        {
            CurrentState = snapshot;
            StateChanged?.Invoke(this, snapshot);
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RefreshAsync() => Task.CompletedTask;
        public Task<AudioCommandResult> SetDeviceVolumeAsync(string deviceId, float volume)
            => OnSetDeviceVolume != null ? OnSetDeviceVolume(volume) : Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetDeviceMuteAsync(string deviceId, bool isMuted)
            => OnSetDeviceMute != null ? OnSetDeviceMute(isMuted) : Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetDefaultDeviceAsync(string deviceId, bool includeCommunications = true) => Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetSessionVolumeAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, float volume)
            => OnSetSessionVolumeDetailed != null
                ? OnSetSessionVolumeDetailed(sessionInstanceIds, volume)
                : OnSetSessionVolume != null
                    ? OnSetSessionVolume(volume)
                    : Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> SetSessionMuteAsync(string deviceId, IReadOnlyList<string> sessionInstanceIds, bool isMuted)
            => OnSetSessionMute != null ? OnSetSessionMute(isMuted) : Task.FromResult(NextCommandResult);
        public Task<AudioCommandResult> RouteProcessesToDeviceAsync(IReadOnlyList<int> processIds, string? targetDeviceId, bool includeCommunications = true, IReadOnlyList<string>? expectedInstanceIds = null) => Task.FromResult(NextCommandResult);
        public AudioPeakMeterTargets Targets { get; private set; } = AudioPeakMeterTargets.Empty;
        public int SetPeakMeterTargetsCallCount { get; private set; }
        public bool Metering { get; private set; }
        public void SetPeakMeterTargets(AudioPeakMeterTargets? targets)
        {
            SetPeakMeterTargetsCallCount++;
            Targets = targets ?? throw new ArgumentNullException(nameof(targets));
        }
        public void SetPeakMeteringEnabled(bool enabled) => Metering = enabled;
        public void SetFlyoutVisible(bool visible) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeMMDeviceEnumerator : IMMDeviceEnumerator
    {
        private IMMNotificationClient? _registeredClient;

        public List<FakeMMDevice> Devices { get; } = new();
        public Func<int>? RegisterNotificationHandler { get; set; }
        public Func<uint, (int Hr, IMMDevice? Device)>? ItemOverride { get; set; }
        public Action? OnBeforeEnumAudioEndpoints { get; set; }
        public volatile int EnumAudioEndpointsHResult;
        public string? DefaultMultimediaDeviceId { get; set; }
        public string? DefaultCommunicationsDeviceId { get; set; }

        public void NotifyDeviceRemoved(string deviceId)
        {
            Volatile.Read(ref _registeredClient)?.OnDeviceRemoved(deviceId);
        }

        public void NotifyDeviceAdded(string deviceId)
        {
            Volatile.Read(ref _registeredClient)?.OnDeviceAdded(deviceId);
        }

        public int EnumAudioEndpoints(EDataFlow dataFlow, DeviceState dwStateMask, out IMMDeviceCollection ppDevices)
        {
            OnBeforeEnumAudioEndpoints?.Invoke();
            int hr = EnumAudioEndpointsHResult;
            if (hr != 0)
            {
                ppDevices = null!;
                return hr;
            }

            ppDevices = new FakeMMDeviceCollection(Devices.ToArray(), ItemOverride);
            return 0;
        }

        public int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint)
        {
            string? targetId = role == ERole.Communications ? DefaultCommunicationsDeviceId : DefaultMultimediaDeviceId;
            var found = Devices.FirstOrDefault(d => string.Equals(d.DeviceId, targetId, StringComparison.OrdinalIgnoreCase));
            if (found != null)
            {
                ppEndpoint = found;
                return 0;
            }

            ppEndpoint = null!;
            return unchecked((int)0x80070490);
        }

        public int GetDevice(string pwstrId, out IMMDevice ppDevice)
        {
            var found = Devices.FirstOrDefault(d => string.Equals(d.DeviceId, pwstrId, StringComparison.OrdinalIgnoreCase));
            if (found != null)
            {
                ppDevice = found;
                return 0;
            }

            ppDevice = null!;
            return unchecked((int)0x80070490);
        }

        public int RegisterEndpointNotificationCallback(IMMNotificationClient pClient)
        {
            int hr = RegisterNotificationHandler != null ? RegisterNotificationHandler() : 0;
            if (hr == 0)
            {
                Volatile.Write(ref _registeredClient, pClient);
            }
            return hr;
        }

        public int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient)
        {
            if (ReferenceEquals(Volatile.Read(ref _registeredClient), pClient))
            {
                Volatile.Write(ref _registeredClient, null);
            }
            return 0;
        }
    }

    private sealed class FakeMMDeviceCollection(
        FakeMMDevice[] devices,
        Func<uint, (int Hr, IMMDevice? Device)>? itemOverride = null) : IMMDeviceCollection
    {
        public int GetCount(out uint pcDevices)
        {
            pcDevices = (uint)devices.Length;
            return 0;
        }

        public int Item(uint nDevice, out IMMDevice ppDevice)
        {
            if (itemOverride != null)
            {
                var (hr, dev) = itemOverride(nDevice);
                ppDevice = dev!;
                return hr;
            }

            if (nDevice < (uint)devices.Length)
            {
                ppDevice = devices[nDevice];
                return 0;
            }

            ppDevice = null!;
            return unchecked((int)0x80070057);
        }
    }

    private sealed class FakeMMDevice : IMMDevice
    {
        private int _activateSessionManagerCount;

        public string DeviceId { get; }
        public FakeAudioEndpointVolume EndpointVolume { get; }
        public FakeMeter? Meter { get; init; }
        public FakeAudioSessionManager2 SessionManager { get; }
        public Func<IAudioEndpointVolume>? EndpointVolumeFactory { get; set; }
        public Func<(int Hr, IAudioEndpointVolume? Volume)>? EndpointVolumeActivateHandler { get; set; }
        public Func<IAudioSessionManager2>? SessionManagerFactory { get; set; }
        public int ActivateSessionManagerCount => Volatile.Read(ref _activateSessionManagerCount);

        public FakeMMDevice(
            string deviceId,
            FakeAudioEndpointVolume? endpointVolume = null,
            FakeAudioSessionManager2? sessionManager = null)
        {
            DeviceId = deviceId;
            EndpointVolume = endpointVolume ?? new FakeAudioEndpointVolume();
            SessionManager = sessionManager ?? new FakeAudioSessionManager2();
        }

        public int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, out object? ppInterface)
        {
            if (iid == CoreAudioGuids.IidIAudioEndpointVolume)
            {
                if (EndpointVolumeActivateHandler != null)
                {
                    var (hr, vol) = EndpointVolumeActivateHandler();
                    ppInterface = vol;
                    return hr;
                }

                ppInterface = EndpointVolumeFactory != null ? EndpointVolumeFactory() : EndpointVolume;
                return 0;
            }

            if (iid == CoreAudioGuids.IidIAudioMeterInformation && Meter != null)
            {
                ppInterface = Meter;
                return 0;
            }

            if (iid == CoreAudioGuids.IidIAudioSessionManager2)
            {
                Interlocked.Increment(ref _activateSessionManagerCount);
                ppInterface = SessionManagerFactory != null ? SessionManagerFactory() : SessionManager;
                return 0;
            }

            ppInterface = null;
            return unchecked((int)0x80004002);
        }

        public int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties)
        {
            ppProperties = null!;
            return unchecked((int)0x80004001);
        }

        public int GetId(out string ppstrId)
        {
            ppstrId = DeviceId;
            return 0;
        }

        public int GetState(out DeviceState pdwState)
        {
            pdwState = DeviceState.Active;
            return 0;
        }
    }

    private sealed class FakeAudioEndpointVolume : IAudioEndpointVolume
    {
        private readonly HashSet<IAudioEndpointVolumeCallback> _callbacks = new();
        private int _registerCount;

        public volatile float Volume = 0.75f;
        public volatile bool Muted;
        public volatile int GetMasterVolumeLevelScalarHResult;
        public int GetMuteHResult { get; set; }
        public volatile int UnregisterControlChangeNotifyHResult;

        public int RegisterCount => Volatile.Read(ref _registerCount);
        public int ActiveCallbackCount { get { lock (_callbacks) return _callbacks.Count; } }

        public void NotifyExternalChange()
        {
            IAudioEndpointVolumeCallback[] callbacks;
            lock (_callbacks)
            {
                callbacks = _callbacks.ToArray();
            }

            foreach (var callback in callbacks)
            {
                callback.OnNotify(IntPtr.Zero);
            }
        }

        public int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify)
        {
            Interlocked.Increment(ref _registerCount);
            lock (_callbacks)
            {
                _callbacks.Add(pNotify);
            }
            return 0;
        }

        public int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify)
        {
            int hr = UnregisterControlChangeNotifyHResult;
            if (hr != 0)
            {
                return hr;
            }

            lock (_callbacks)
            {
                _callbacks.Remove(pNotify);
            }
            return 0;
        }
        public int GetChannelCount(out uint pnChannelCount) { pnChannelCount = 2; return 0; }
        public int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext) => 0;
        public int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext) { Volume = fLevel; return 0; }
        public int GetMasterVolumeLevel(out float pfLevelDB) { pfLevelDB = 0f; return 0; }
        public int GetMasterVolumeLevelScalar(out float pfLevel) { pfLevel = Volume; return GetMasterVolumeLevelScalarHResult; }
        public int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext) => 0;
        public int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext) => 0;
        public int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB) { pfLevelDB = 0f; return 0; }
        public int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel) { pfLevel = Volume; return 0; }
        public int SetMute(bool bMute, ref Guid pguidEventContext) { Muted = bMute; return 0; }
        public int GetMute(out bool pbMute) { pbMute = Muted; return GetMuteHResult; }
        public int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount) { pnStep = 0; pnStepCount = 100; return 0; }
        public int VolumeStepUp(ref Guid pguidEventContext) => 0;
        public int VolumeStepDown(ref Guid pguidEventContext) => 0;
        public int QueryHardwareSupport(out uint pdwHardwareSupportMask) { pdwHardwareSupportMask = 0; return 0; }
        public int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB)
        {
            pflVolumeMindB = -60f;
            pflVolumeMaxdB = 0f;
            pflVolumeIncrementdB = 1f;
            return 0;
        }
    }

    private sealed class FakeAudioSessionManager2 : IAudioSessionManager2
    {
        private readonly object _sessionsLock = new();
        private FakeAudioSessionControl[] _sessions = Array.Empty<FakeAudioSessionControl>();
        private IAudioSessionNotification? _registeredNotification;
        private int _unregisterCount;

        public IAudioSessionNotification? RegisteredNotification => Volatile.Read(ref _registeredNotification);
        public int UnregisterCount => Volatile.Read(ref _unregisterCount);
        public volatile int GetSessionEnumeratorHResult;
        public volatile int UnregisterSessionNotificationHResult;

        public void SetSessions(params FakeAudioSessionControl[] sessions)
        {
            lock (_sessionsLock)
            {
                _sessions = sessions.ToArray();
            }
        }

        public void NotifySessionCreated(IAudioSessionControl newSession)
        {
            Volatile.Read(ref _registeredNotification)?.OnSessionCreated(newSession);
        }

        public int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl)
        {
            sessionControl = null!;
            return unchecked((int)0x80004001);
        }

        public int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out ISimpleAudioVolume audioVolume)
        {
            audioVolume = null!;
            return unchecked((int)0x80004001);
        }

        public int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum)
        {
            int hr = GetSessionEnumeratorHResult;
            if (hr != 0)
            {
                sessionEnum = null!;
                return hr;
            }

            FakeAudioSessionControl[] snapshot;
            lock (_sessionsLock)
            {
                snapshot = _sessions;
            }
            sessionEnum = new FakeAudioSessionEnumerator(snapshot);
            return 0;
        }

        public int RegisterSessionNotification(IAudioSessionNotification sessionNotification)
        {
            Volatile.Write(ref _registeredNotification, sessionNotification);
            return 0;
        }

        public int UnregisterSessionNotification(IAudioSessionNotification sessionNotification)
        {
            int hr = UnregisterSessionNotificationHResult;
            if (hr != 0)
            {
                return hr;
            }

            Interlocked.Increment(ref _unregisterCount);
            if (ReferenceEquals(Volatile.Read(ref _registeredNotification), sessionNotification))
            {
                Volatile.Write(ref _registeredNotification, null);
            }
            return 0;
        }

        public int RegisterDuckNotification(string sessionId, IntPtr duckNotification) => 0;
        public int UnregisterDuckNotification(IntPtr duckNotification) => 0;
    }

    private sealed class FakeAudioSessionEnumerator(FakeAudioSessionControl[] sessions) : IAudioSessionEnumerator
    {
        public int GetCount(out int sessionCount)
        {
            sessionCount = sessions.Length;
            return 0;
        }

        public int GetSession(int sessionIndex, out IAudioSessionControl session)
        {
            if (sessionIndex >= 0 && sessionIndex < sessions.Length)
            {
                session = sessions[sessionIndex];
                return 0;
            }

            session = null!;
            return unchecked((int)0x80070057);
        }
    }

    private class FakeMeter : IAudioMeterInformation
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public volatile float Peak = 0.5f;

        public int GetPeakValue(out float pfPeak)
        {
            Interlocked.Increment(ref _reads);
            pfPeak = Peak;
            return 0;
        }

        public int GetMeteringChannelCount(out uint pnChannelCount) => throw new NotSupportedException();
        public int GetChannelsPeakValues(uint u32ChannelCount, float[] afPeakValues) => throw new NotSupportedException();
        public int QueryHardwareSupport(out uint pdwHardwareSupportMask) => throw new NotSupportedException();
    }

    private sealed class FakeAudioSessionControl : FakeMeter, IAudioSessionControl, IAudioSessionControl2, ISimpleAudioVolume
    {
        private IAudioSessionEvents? _registeredEvents;
        private int _registerCount;
        private int _unregisterCount;

        public string InstanceId { get; }
        public string SessionId { get; }
        public uint ProcessId { get; }
        public string DisplayName { get; set; }
        public Guid GroupingParam { get; set; }
        public bool IsSystemSounds { get; set; }
        public AudioSessionState State { get; set; } = AudioSessionState.Active;
        public volatile int GetStateHResult;
        public volatile int GetProcessIdHResult;
        public volatile int GetMasterVolumeHResult;
        public volatile int GetMuteHResult;
        public volatile int SetMuteHResult;
        public volatile float Volume;
        public volatile bool Muted;

        public int RegisterCount => Volatile.Read(ref _registerCount);
        public int UnregisterCount => Volatile.Read(ref _unregisterCount);

        public FakeAudioSessionControl(
            string instanceId,
            int pid,
            string displayName,
            Guid groupingParam,
            float volume = 0.5f,
            bool muted = false)
        {
            InstanceId = instanceId;
            SessionId = instanceId;
            ProcessId = unchecked((uint)pid);
            DisplayName = displayName;
            GroupingParam = groupingParam;
            Volume = volume;
            Muted = muted;
        }

        public void NotifyDisconnected(AudioSessionDisconnectReason reason = AudioSessionDisconnectReason.SessionDisconnected)
        {
            Volatile.Read(ref _registeredEvents)?.OnSessionDisconnected(reason);
        }

        public void NotifyStateChanged(AudioSessionState newState)
        {
            Volatile.Read(ref _registeredEvents)?.OnStateChanged(newState);
        }

        public int NotifySimpleVolumeChanged(float newVolume, bool newMute, IntPtr eventContext)
        {
            return Volatile.Read(ref _registeredEvents)?.OnSimpleVolumeChanged(newVolume, newMute, eventContext) ?? -1;
        }

        public int NotifyDisplayNameChanged(string newDisplayName, IntPtr eventContext)
        {
            return Volatile.Read(ref _registeredEvents)?.OnDisplayNameChanged(newDisplayName, eventContext) ?? -1;
        }

        public int NotifyIconPathChanged(string newIconPath, IntPtr eventContext)
        {
            return Volatile.Read(ref _registeredEvents)?.OnIconPathChanged(newIconPath, eventContext) ?? -1;
        }

        public int NotifyChannelVolumeChanged(uint channelCount, IntPtr newChannelVolumeArray, uint changedChannel, IntPtr eventContext)
        {
            return Volatile.Read(ref _registeredEvents)?.OnChannelVolumeChanged(channelCount, newChannelVolumeArray, changedChannel, eventContext) ?? -1;
        }

        public int NotifyGroupingParamChanged(ref Guid newGroupingParam, IntPtr eventContext)
        {
            return Volatile.Read(ref _registeredEvents)?.OnGroupingParamChanged(ref newGroupingParam, eventContext) ?? -1;
        }

        public int GetState(out AudioSessionState pRetVal)
        {
            pRetVal = State;
            return GetStateHResult;
        }

        public int GetDisplayName(out string pRetVal) { pRetVal = DisplayName; return 0; }
        public int SetDisplayName(string value, ref Guid eventContext) { DisplayName = value; return 0; }
        public int GetIconPath(out string pRetVal) { pRetVal = string.Empty; return 0; }
        public int SetIconPath(string value, ref Guid eventContext) => 0;
        public int GetGroupingParam(out Guid pRetVal) { pRetVal = GroupingParam; return 0; }
        public int SetGroupingParam(ref Guid @override, ref Guid eventContext) { GroupingParam = @override; return 0; }

        public int RegisterAudioSessionNotification(IAudioSessionEvents newNotifications)
        {
            Interlocked.Increment(ref _registerCount);
            Volatile.Write(ref _registeredEvents, newNotifications);
            return 0;
        }

        public int UnregisterAudioSessionNotification(IAudioSessionEvents newNotifications)
        {
            Interlocked.Increment(ref _unregisterCount);
            if (ReferenceEquals(Volatile.Read(ref _registeredEvents), newNotifications))
            {
                Volatile.Write(ref _registeredEvents, null);
            }
            return 0;
        }

        public int GetSessionIdentifier(out string pRetVal) { pRetVal = SessionId; return 0; }
        public int GetSessionInstanceIdentifier(out string pRetVal) { pRetVal = InstanceId; return 0; }
        public int GetProcessId(out uint pRetVal) { pRetVal = ProcessId; return GetProcessIdHResult; }
        public int IsSystemSoundsSession() => IsSystemSounds ? 0 : 1;
        public int SetDuckingPreference(bool optOut) => 0;

        public int SetMasterVolume(float fLevel, ref Guid eventContext) { Volume = fLevel; return 0; }
        public int GetMasterVolume(out float pfLevel) { pfLevel = Volume; return GetMasterVolumeHResult; }
        public int SetMute(bool bMute, ref Guid eventContext)
        {
            int hr = SetMuteHResult;
            if (hr != 0)
            {
                return hr;
            }

            Muted = bMute;
            return 0;
        }
        public int GetMute(out bool pbMute) { pbMute = Muted; return GetMuteHResult; }
    }

    private sealed class FakeAudioPolicyConfigBridge : IAudioPolicyConfigBridge
    {
        private readonly ConcurrentQueue<(uint ProcessId, EDataFlow Flow, ERole Role, string? DeviceId)> _setCalls = new();

        public bool IsSupported => true;
        public int InitHResult => 0;

        public int SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, string? mmDeviceId)
        {
            _setCalls.Enqueue((processId, flow, role, mmDeviceId));
            return 0;
        }

        public PersistedRouteQueryResult GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role)
            => new(PersistedRouteState.SystemDefault, null, 0);

        public void Dispose() { }

        public int CountSetCallsForPid(int pid)
        {
            uint target = unchecked((uint)pid);
            return _setCalls.Count(c => c.ProcessId == target);
        }

        public void ClearCalls()
        {
            while (_setCalls.TryDequeue(out _))
            {
            }
        }
    }
}
