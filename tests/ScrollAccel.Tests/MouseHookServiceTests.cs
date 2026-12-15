using System.Diagnostics;
using System.Runtime.InteropServices;
using ScrollAccel.Models;
using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class MouseHookServiceTests
{
    private const uint MediumRid = 0x2000;
    private const uint HighRid = 0x3000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;

    [Fact]
    public void EvaluateProcessAccess_EnforcesUiAccessAndFailClosedRules()
    {
        // Same or lower IL without UIAccess -> accessible
        Assert.True(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, MediumRid, false));
        Assert.True(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, 0x1000, false));

        // Higher IL -> inaccessible
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, HighRid, false));

        // Same IL with UIAccess=true against non-UIAccess current process -> inaccessible
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, true, MediumRid, true));

        // Token query failure after OpenProcess succeeded -> fail closed
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, true, 0, false, MediumRid, false));

        // OpenProcess failed with ERROR_ACCESS_DENIED or unknown error -> fail closed
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, false, ErrorAccessDenied, false, 0, false));
        Assert.False(MouseHookService.EvaluateProcessAccess(MediumRid, false, false, 0, false, 0, false));

        // OpenProcess failed because PID exited (ERROR_INVALID_PARAMETER) -> allow passthrough check
        Assert.True(MouseHookService.EvaluateProcessAccess(MediumRid, false, false, ErrorInvalidParameter, false, 0, false));
    }

    [Fact]
    public void ShouldPassThroughForUipi_HonorsWheelRoutingAndModes()
    {
        Assert.True(MouseHookService.ShouldPassThroughForUipi(false, true, NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS, TestInputMode.ForceExternalMouse, false));
        Assert.True(MouseHookService.ShouldPassThroughForUipi(true, false, NativeMethods.MOUSEWHEEL_ROUTING_FOCUS, TestInputMode.ForceExternalMouse, false));
        Assert.True(MouseHookService.ShouldPassThroughForUipi(true, false, NativeMethods.MOUSEWHEEL_ROUTING_HYBRID, TestInputMode.ForceExternalMouse, false));
        Assert.True(MouseHookService.ShouldPassThroughForUipi(true, false, NativeMethods.MOUSEWHEEL_ROUTING_HYBRID, TestInputMode.AutoDetect, false));
        Assert.False(MouseHookService.ShouldPassThroughForUipi(true, false, NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS, TestInputMode.ForceExternalMouse, false));
        Assert.True(MouseHookService.ShouldPassThroughForUipi(true, false, NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS, TestInputMode.AutoDetect, true));
        Assert.False(MouseHookService.ShouldPassThroughForUipi(true, false, NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS, TestInputMode.AutoDetect, false));
    }

    [Fact]
    public void ShouldTrackRawInput_GatesOnEnabledIgnoreTrackpadsAndAutoDetect()
    {
        var s = AppSettings.CreateDefaults();
        Assert.True(MouseHookService.ShouldTrackRawInput(s));

        s.IgnoreTrackpads = false;
        Assert.False(MouseHookService.ShouldTrackRawInput(s));

        s.IgnoreTrackpads = true;
        s.TestInputMode = TestInputMode.ForceExternalMouse;
        Assert.False(MouseHookService.ShouldTrackRawInput(s));

        s.TestInputMode = TestInputMode.AutoDetect;
        s.Enabled = false;
        Assert.False(MouseHookService.ShouldTrackRawInput(s));
    }

    [Fact]
    public void TryGetCurrentProcessSecurityInfo_ReturnsValidIntegrityAndUiAccess()
    {
        Assert.True(MouseHookService.TryGetCurrentProcessSecurityInfoForTest(out uint rid, out _));
        Assert.True(rid >= 0x1000);
    }

    [Fact]
    public unsafe void InvokeHookForTest_LowerIlInjectedFlag_PassesThrough()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        int injected = 0;
        var settings = new AppSettings
        {
            Enabled = true,
            TestInputMode = TestInputMode.ForceExternalMouse
        };
        using var hook = new MouseHookService(settings, classifier, d => Interlocked.Add(ref injected, d), startHookThread: false);

        var lowerIlInjected = new NativeMethods.MSLLHOOKSTRUCT
        {
            Flags = NativeMethods.LLMHF_LOWER_IL_INJECTED,
            MouseData = unchecked((uint)(120 << 16))
        };
        _ = hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&lowerIlInjected));
        Thread.Sleep(25);
        Assert.Equal(0, Volatile.Read(ref injected));
    }

    [Fact]
    public unsafe void NativeMethods_StructLayouts_MatchWin32X64Sizes()
    {
        Assert.Equal(8, sizeof(NativeMethods.POINT));
        Assert.Equal(16, sizeof(NativeMethods.RECT));
        Assert.Equal(40, sizeof(NativeMethods.MONITORINFO));
        Assert.Equal(32, sizeof(NativeMethods.MSLLHOOKSTRUCT));
        Assert.Equal(32, sizeof(NativeMethods.MOUSEINPUT));
        Assert.Equal(40, sizeof(NativeMethods.INPUT));
        Assert.Equal(16, sizeof(NativeMethods.RAWINPUTDEVICE));
        Assert.Equal(24, sizeof(NativeMethods.RAWINPUTHEADER));
        Assert.Equal(32, sizeof(NativeMethods.RID_DEVICE_INFO));
        Assert.Equal(48, sizeof(NativeMethods.MSG));
        Assert.Equal(80, sizeof(NativeMethods.WNDCLASSEXW));
        Assert.Equal(976, sizeof(NativeMethods.NOTIFYICONDATAW));
    }

    [Fact]
    public void ConstructorAndDispose_RapidLifecycle_DoesNotThrow()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);

        for (int i = 0; i < 3; i++)
        {
            var settings = AppSettings.CreateDefaults();
            settings.Enabled = i % 2 == 0;
            using var hook = new MouseHookService(settings, classifier);
        }
    }

    [Fact]
    public void UpdateSettings_TogglesAndNormalizesUnboundedSettingsSafely()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var initial = new AppSettings
        {
            Enabled = false,
            LinesPerWheelTick = double.NaN
        };

        using var hook = new MouseHookService(initial, classifier);
        Assert.False(hook.IsHookActive);

        var updated = new AppSettings
        {
            Enabled = true,
            EnableSmoothMomentum = false,
            GlideDurationMs = 0,
            LinesPerWheelTick = 500.0
        };
        hook.UpdateSettings(updated);
        Assert.True(SpinWait.SpinUntil(() => hook.IsHookActive, 1000));
        hook.RefreshSystemWheelScrollLines();

        var disabled = updated.Clone();
        disabled.Enabled = false;
        hook.UpdateSettings(disabled);
        Assert.True(SpinWait.SpinUntil(() => !hook.IsHookActive, 1000));
    }

    [Fact]
    public unsafe void InvokeHookForTest_FiltersInjectedZeroAndProcessesWheelTicks()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        int injectedTotal = 0;
        var settings = new AppSettings
        {
            Enabled = true,
            EnableSmoothMomentum = false,
            GlideDurationMs = 0,
            LinesPerWheelTick = 1.0,
            TestInputMode = TestInputMode.ForceExternalMouse,
            IgnoreTrackpads = true
        };

        using var hook = new MouseHookService(
            settings,
            classifier,
            delta => Interlocked.Add(ref injectedTotal, delta),
            startHookThread: false);
        hook.SetMouseWheelRoutingForTest(NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS);

        var observed = new List<ScrollInputObservation>();
        using var observedSignal = new ManualResetEventSlim(false);
        hook.InputObserved += (_, e) =>
        {
            lock (observed)
                observed.Add(e.Observation);
            observedSignal.Set();
        };

        // Pass-through cases: nCode < 0, non-wheel message, lParam == 0
        Assert.Equal(IntPtr.Zero, hook.InvokeHookForTest(-1, NativeMethods.WM_MOUSEWHEEL, IntPtr.Zero));
        Assert.Equal(IntPtr.Zero, hook.InvokeHookForTest(0, 0x0200, IntPtr.Zero));
        Assert.Equal(IntPtr.Zero, hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, IntPtr.Zero));

        // Self-injected tag and LLMHF_INJECTED must pass through untouched
        var selfInjected = new NativeMethods.MSLLHOOKSTRUCT
        {
            MouseData = unchecked((uint)(120 << 16)),
            DwExtraInfo = NativeMethods.InjectedEventTag
        };
        Assert.Equal(IntPtr.Zero, hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&selfInjected)));

        var externalInjected = new NativeMethods.MSLLHOOKSTRUCT
        {
            MouseData = unchecked((uint)(120 << 16)),
            Flags = NativeMethods.LLMHF_INJECTED
        };
        Assert.Equal(IntPtr.Zero, hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&externalInjected)));

        // Zero delta passes through
        var zeroDelta = new NativeMethods.MSLLHOOKSTRUCT { MouseData = 0 };
        Assert.Equal(IntPtr.Zero, hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&zeroDelta)));

        // Valid external mouse tick at off-screen / empty point (WindowFromPoint == 0 -> accessible) is consumed
        var validTick = new NativeMethods.MSLLHOOKSTRUCT
        {
            Pt = new NativeMethods.POINT { X = -99999, Y = -99999 },
            MouseData = unchecked((uint)(120 << 16))
        };
        IntPtr hookResult = hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&validTick));
        Assert.Equal((IntPtr)1, hookResult);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref injectedTotal) != 0, 3000));
        Assert.True(observedSignal.Wait(5000));

        // ForceTrackpad + IgnoreTrackpads passes through and records IsIgnored
        settings.TestInputMode = TestInputMode.ForceTrackpad;
        hook.UpdateSettings(settings);
        IntPtr trackpadResult = hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&validTick));
        Assert.Equal(IntPtr.Zero, trackpadResult);
        Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (observed)
                return observed.Count >= 2;
        }, 5000));

        lock (observed)
        {
            Assert.Contains(observed, o => !o.IsTrackpad && !o.IsIgnored);
            Assert.Contains(observed, o => o.IsTrackpad && o.IsIgnored);
        }
    }

    [Fact]
    public void PidAccessCache_HandlesExpiryEvictionAndNegativeClockSkew()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var settings = AppSettings.CreateDefaults();
        settings.Enabled = false;
        using var hook = new MouseHookService(settings, classifier, _ => { }, startHookThread: false);

        long t0 = 100 * Stopwatch.Frequency;
        hook.SeedPidCacheForTest(1001, t0, accessible: false);

        Assert.True(hook.TryGetPidCacheForTest(1001, t0 + Stopwatch.Frequency, out bool accWithinTtl));
        Assert.False(accWithinTtl);

        // Negative clock delta (now < cachedTicks) must NOT be treated as a cache hit
        Assert.False(hook.TryGetPidCacheForTest(1001, t0 - Stopwatch.Frequency, out _));

        // Beyond 2000ms TTL expires
        Assert.False(hook.TryGetPidCacheForTest(1001, t0 + (3 * Stopwatch.Frequency), out _));

        // Capacity (8 slots): adding 8 more fresh entries evicts oldest once full
        for (uint pid = 2000; pid < 2008; pid++)
            hook.SeedPidCacheForTest(pid, t0 + (4 * Stopwatch.Frequency), accessible: true);

        hook.SeedPidCacheForTest(2008, t0 + (4 * Stopwatch.Frequency), accessible: true);
        Assert.True(hook.TryGetPidCacheForTest(2008, t0 + (4 * Stopwatch.Frequency) + 100, out bool accLatest));
        Assert.True(accLatest);
    }

    [Fact]
    public void Dispose_IsIdempotent_AndPostDisposeUpdateIsNoOp()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var settings = AppSettings.CreateDefaults();
        settings.Enabled = false;

        using var hook = new MouseHookService(settings, classifier);
        Parallel.For(0, 4, _ => hook.Dispose());

        // Must not throw after disposal
        hook.UpdateSettings(settings);
    }

    [Fact]
    public void NullArguments_ThrowArgumentNullException()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var settings = AppSettings.CreateDefaults();
        settings.Enabled = false;

        Assert.Throws<ArgumentNullException>(() => new MouseHookService(null!, classifier));
        Assert.Throws<ArgumentNullException>(() => new MouseHookService(settings, null!));

        using var hook = new MouseHookService(settings, classifier);
        Assert.Throws<ArgumentNullException>(() => hook.UpdateSettings(null!));
    }

    [Fact]
    public void UpdateSettings_ConcurrentToggles_NeverDesyncsHookAndClassifierState()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: true, startActive: false);
        var initial = AppSettings.CreateDefaults();
        initial.Enabled = false;

        using var hook = new MouseHookService(initial, classifier);

        Parallel.For(0, 6, workerId =>
        {
            for (int i = 0; i < 40; i++)
            {
                var next = AppSettings.CreateDefaults();
                next.Enabled = ((workerId + i) & 1) == 0;
                hook.UpdateSettings(next);
            }
        });

        var finalOff = AppSettings.CreateDefaults();
        finalOff.Enabled = false;
        hook.UpdateSettings(finalOff);
        Assert.True(SpinWait.SpinUntil(() => !hook.IsHookActive && !classifier.IsRawInputRegisteredForTest, 2000));

        var finalOn = AppSettings.CreateDefaults();
        finalOn.Enabled = true;
        hook.UpdateSettings(finalOn);
        Assert.True(SpinWait.SpinUntil(() => hook.IsHookActive && classifier.IsRawInputRegisteredForTest, 2000));
    }

    [Fact]
    public unsafe void InvokeHookForTest_InvertScroll_EmitsInvertedDeltaAndUpdatesCleanly()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        int injectedTotal = 0;
        var settings = new AppSettings
        {
            Enabled = true,
            EnableSmoothMomentum = false,
            GlideDurationMs = 0,
            LinesPerWheelTick = 1.0,
            InvertScroll = true,
            TestInputMode = TestInputMode.ForceExternalMouse,
            IgnoreTrackpads = true
        };

        using var hook = new MouseHookService(
            settings,
            classifier,
            delta => Interlocked.Add(ref injectedTotal, delta),
            startHookThread: false);
        hook.SetMouseWheelRoutingForTest(NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS);

        var tick = new NativeMethods.MSLLHOOKSTRUCT
        {
            Pt = new NativeMethods.POINT { X = -99999, Y = -99999 },
            MouseData = unchecked((uint)(120 << 16))
        };

        Assert.Equal((IntPtr)1, hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&tick)));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref injectedTotal) < 0, 3000));

        Interlocked.Exchange(ref injectedTotal, 0);
        settings.InvertScroll = false;
        hook.UpdateSettings(settings);

        Assert.Equal((IntPtr)1, hook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&tick)));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref injectedTotal) > 0, 3000));
    }

    [Fact]
    public void IsWindowAccessible_InvalidWindowHandle_DoesNotPopulateTargetCache()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        var settings = AppSettings.CreateDefaults();
        settings.Enabled = false;

        using var hook = new MouseHookService(settings, classifier, _ => { }, startHookThread: false);

        var invalidHwnd = new IntPtr(-12345);
        Assert.True(hook.IsWindowAccessibleForTest(invalidHwnd, Stopwatch.GetTimestamp()));
        Assert.Equal(IntPtr.Zero, hook.CachedTargetHwndForTest);
    }

    [Fact]
    public async Task UpdateSettings_ConcurrentDisableAndInvertDuringHook_LeavesNoPendingMomentumWhenDisabled()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        var settings = new AppSettings
        {
            Enabled = true,
            EnableSmoothMomentum = true,
            GlideDurationMs = 200,
            LinesPerWheelTick = 2.0,
            TestInputMode = TestInputMode.ForceExternalMouse
        };

        using var hook = new MouseHookService(settings, classifier, _ => { }, startHookThread: false);
        hook.SetMouseWheelRoutingForTest(NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS);

        using var stop = new CancellationTokenSource();
        var toggleTask = Task.Run(() =>
        {
            bool enabled = true;
            bool invert = false;
            while (!stop.IsCancellationRequested)
            {
                enabled = !enabled;
                invert = !invert;
                var next = settings.Clone();
                next.Enabled = enabled;
                next.InvertScroll = invert;
                hook.UpdateSettings(next);
                Thread.Yield();
            }
        });

        try
        {
            RunHookLoop(hook);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(true);
            await toggleTask.ConfigureAwait(true);
        }

        static unsafe void RunHookLoop(MouseHookService targetHook)
        {
            var tick = new NativeMethods.MSLLHOOKSTRUCT
            {
                Pt = new NativeMethods.POINT { X = -99999, Y = -99999 },
                MouseData = unchecked((uint)(120 << 16))
            };

            for (int i = 0; i < 200; i++)
            {
                _ = targetHook.InvokeHookForTest(0, NativeMethods.WM_MOUSEWHEEL, (IntPtr)(&tick));
            }
        }

        var finalOff = settings.Clone();
        finalOff.Enabled = false;
        hook.UpdateSettings(finalOff);

        Assert.True(SpinWait.SpinUntil(() => hook.IsSmoothWorkerIdleForTest, 2000));
    }
}
