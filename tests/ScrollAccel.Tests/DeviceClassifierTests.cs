using System.Diagnostics;
using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class DeviceClassifierTests
{
    [Theory]
    [InlineData(@"\\?\HID#VID_046D&PID_C548#7&123456&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", nameof(InputDeviceKind.ExternalMouse))]
    [InlineData(@"\\?\HID#{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&02046d_PID&b034#8&abc", nameof(InputDeviceKind.ExternalMouse))]
    [InlineData(@"\\?\HID#MSFT0001&Col02#5&12345&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", nameof(InputDeviceKind.BuiltInTrackpad))]
    [InlineData(@"\\?\ACPI#SYN1234#4&1234&0#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", nameof(InputDeviceKind.BuiltInTrackpad))]
    [InlineData(@"\\?\HID#ELAN0678&Col01#5&1234&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", nameof(InputDeviceKind.BuiltInTrackpad))]
    [InlineData(@"\\?\ACPI#PNP0F13#4&1234&0#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", nameof(InputDeviceKind.BuiltInTrackpad))]
    public void ClassifyDeviceStrings_DistinguishesExternalMiceAndTrackpads(string deviceName, string expectedKindName)
    {
        var expected = Enum.Parse<InputDeviceKind>(expectedKindName);
        var actual = DeviceClassifier.ClassifyDeviceStrings(deviceName);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void RecordMouseHeader_ZeroHandleInjectedInput_DoesNotPoisonExternalMouseState()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false);

        classifier.RecordMouseHeader(new IntPtr(1234), InputDeviceKind.ExternalMouse);
        Assert.Equal(InputDeviceKind.ExternalMouse, classifier.LastMouseKind);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120));

        // Software-injected SendInput events arrive in WM_INPUT with HDevice == IntPtr.Zero
        classifier.RecordMouseHeader(IntPtr.Zero);

        Assert.Equal(InputDeviceKind.ExternalMouse, classifier.LastMouseKind);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120));
    }

    [Fact]
    public void IsLikelyTrackpadWheelEvent_ExplicitTimestamp_DetectsRecentTrackpad()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
        classifier.SetActive(true);
        classifier.RecordMouseHeader(new IntPtr(5678), InputDeviceKind.BuiltInTrackpad);

        Assert.True(classifier.IsLikelyTrackpadWheelEvent(120, Stopwatch.GetTimestamp()));
        classifier.SetActive(false);
    }

    [Fact]
    public void ClassifyDeviceStrings_WhitespaceOrNull_ReturnsUnknown()
    {
        Assert.Equal(InputDeviceKind.Unknown, DeviceClassifier.ClassifyDeviceStrings(null));
        Assert.Equal(InputDeviceKind.Unknown, DeviceClassifier.ClassifyDeviceStrings("   ", "\t"));
    }

    [Fact]
    public void SetActive_AfterDispose_DoesNotThrow()
    {
        var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        classifier.Dispose();
        classifier.SetActive(false);
        classifier.SetActive(true);
    }

    [Fact]
    public void RecordMouseHeader_TrackpadToRepeatedExternalMouse_UpdatesClassification()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        long now = Stopwatch.GetTimestamp();

        classifier.RecordMouseHeader(new IntPtr(100), InputDeviceKind.BuiltInTrackpad);
        Assert.Equal(InputDeviceKind.BuiltInTrackpad, classifier.LastMouseKind);
        Assert.True(classifier.IsLikelyTrackpadWheelEvent(120, now));

        classifier.RecordMouseHeader(new IntPtr(200), InputDeviceKind.ExternalMouse);
        classifier.RecordMouseHeader(new IntPtr(200), InputDeviceKind.ExternalMouse);
        Assert.Equal(InputDeviceKind.ExternalMouse, classifier.LastMouseKind);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120, now));
    }

    [Fact]
    public void LiveRawInputListener_StartToggleAndDispose_IsRepeatable()
    {
        for (int i = 0; i < 3; i++)
        {
            using var classifier = new DeviceClassifier(startRawInputListener: true, startActive: i % 2 == 0);
            classifier.SetActive(true);
            classifier.SetActive(false);
            classifier.SetActive(true);
        }
    }

    [Fact]
    public void IsLikelyTrackpadWheelEvent_RejectsLargeNegativeTimestampSkew_AndHonorsLegacyExpiry()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        long now = Stopwatch.GetTimestamp();

        classifier.RecordMouseHeader(new IntPtr(300), InputDeviceKind.BuiltInTrackpad);

        // Timestamp well in the past (>10ms before _lastMouseEventTicks) must not match as recent trackpad
        long farPast = now - (Stopwatch.Frequency * 2);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120, farPast));

        // Timestamp >1500ms in the future expires legacy trackpad window
        long farFuture = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 2);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120, farFuture));
    }

    [Fact]
    public void HandleDeviceChange_LastTrackpadRemoved_ClearsStaleTrackpadClassification()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        var handle = new IntPtr(4242);

        classifier.RecordMouseHeader(handle, InputDeviceKind.BuiltInTrackpad);
        Assert.Equal(InputDeviceKind.BuiltInTrackpad, classifier.LastMouseKind);
        Assert.True(classifier.IsLikelyTrackpadWheelEvent(120, Stopwatch.GetTimestamp()));

        // GIDC_REMOVAL (wParam = 2) without cached entry vs zero handle reset: zero handle resets entire state
        classifier.HandleDeviceChange(IntPtr.Zero, IntPtr.Zero);
        Assert.Equal(InputDeviceKind.Unknown, classifier.LastMouseKind);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120, Stopwatch.GetTimestamp()));
    }

    [Fact]
    public void RecordMouseHeader_OverCacheCapacity_EvictsSafelyWithoutThrowing()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);

        for (int i = 1; i <= 81; i++)
        {
            classifier.RecordMouseHeader(new IntPtr(i), i % 2 == 0 ? InputDeviceKind.ExternalMouse : InputDeviceKind.BuiltInTrackpad);
        }

        Assert.Equal(InputDeviceKind.BuiltInTrackpad, classifier.LastMouseKind);
    }

    [Fact]
    public void ClassifyDeviceStrings_AcpiEnumeratorAndHardwareIds_DetectedAsTrackpad()
    {
        Assert.Equal(
            InputDeviceKind.BuiltInTrackpad,
            DeviceClassifier.ClassifyDeviceStrings("UnknownDevice", hardwareIds: @"HID\VEN_SYNA&DEV_0001"));
        Assert.Equal(
            InputDeviceKind.BuiltInTrackpad,
            DeviceClassifier.ClassifyDeviceStrings("Device", enumerator: "ACPI"));
    }

    [Fact]
    public void HandleDeviceChange_CachedTrackpadRemoval_TracksRemainingAndClearsLast()
    {
        const nint gidcRemoval = 2;
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        var tp1 = new IntPtr(1001);
        var tp2 = new IntPtr(1002);

        classifier.SeedCachedDeviceForTest(tp1, InputDeviceKind.BuiltInTrackpad, recordTouchpadHid: true);
        classifier.SeedCachedDeviceForTest(tp2, InputDeviceKind.BuiltInTrackpad, recordTouchpadHid: false);
        Assert.True(classifier.HasTouchpadDeviceForTest);

        // Removing one of two cached trackpads keeps _hasTouchpadDevice == true
        classifier.HandleDeviceChange((IntPtr)gidcRemoval, tp1);
        Assert.True(classifier.HasTouchpadDeviceForTest);

        // Removing the final trackpad clears _hasTouchpadDevice and resets BuiltInTrackpad state
        classifier.HandleDeviceChange((IntPtr)gidcRemoval, tp2);
        Assert.False(classifier.HasTouchpadDeviceForTest);
        Assert.Equal(InputDeviceKind.Unknown, classifier.LastMouseKind);
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120, Stopwatch.GetTimestamp()));
    }

    [Fact]
    public void EvictionAtCapacity_PrefersNonTrackpad_SoRemainingTrackpadStillRemovesCleanly()
    {
        const nint gidcRemoval = 2;
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        var tp = new IntPtr(5000);
        classifier.SeedCachedDeviceForTest(tp, InputDeviceKind.BuiltInTrackpad, recordTouchpadHid: true);

        for (int i = 1; i <= 70; i++)
            classifier.SeedCachedDeviceForTest(new IntPtr(6000 + i), InputDeviceKind.ExternalMouse);

        Assert.Equal(64, classifier.CachedDeviceCountForTest);
        Assert.True(classifier.HasTouchpadDeviceForTest);

        // Because eviction preferred ExternalMouse entries, tp is still tracked and removes cleanly
        classifier.HandleDeviceChange((IntPtr)gidcRemoval, tp);
        Assert.False(classifier.HasTouchpadDeviceForTest);
    }

    [Fact]
    public void IsLikelyTrackpadWheelEvent_RecentVsSubDetentWindows_RespectBoundaries()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        long freq = Stopwatch.Frequency;
        long t0 = 100 * freq;

        classifier.SeedCachedDeviceForTest(new IntPtr(777), InputDeviceKind.BuiltInTrackpad, recordTouchpadHid: true, timestampTicks: t0);

        // Within 180ms: standard 120 detent matches
        Assert.True(classifier.IsLikelyTrackpadWheelEvent(120, t0 + (long)(0.10 * freq)));

        // At 250ms (> 180ms, <= 400ms): sub-detent delta matches when touchpad device exists, 120 detent does not
        Assert.True(classifier.IsLikelyTrackpadWheelEvent(30, t0 + (long)(0.25 * freq)));
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(120, t0 + (long)(0.25 * freq)));

        // Past 400ms: even sub-detent delta expires
        Assert.False(classifier.IsLikelyTrackpadWheelEvent(30, t0 + (long)(0.45 * freq)));
    }

    [Fact]
    public void LiveRawInputListener_SetActiveFalse_UnregistersWithoutConcurrentCacheRace()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: true, startActive: true);
        Assert.True(classifier.IsRawInputRegisteredForTest);

        classifier.SetActive(false);
        Assert.True(SpinWait.SpinUntil(() => !classifier.IsRawInputRegisteredForTest, 1000));
        Assert.Equal(InputDeviceKind.Unknown, classifier.LastMouseKind);
        Assert.False(classifier.HasTouchpadDeviceForTest);
    }

    [Fact]
    public void Concurrency_RecordAndQuery_DoesNotThrow()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);

        Parallel.For(0, 8, workerId =>
        {
            for (int i = 0; i < 200; i++)
            {
                classifier.RecordMouseHeader(new IntPtr((workerId * 10) + (i % 5) + 1),
                    i % 2 == 0 ? InputDeviceKind.ExternalMouse : InputDeviceKind.BuiltInTrackpad);
                _ = classifier.IsLikelyTrackpadWheelEvent(i % 2 == 0 ? 120 : 30, Stopwatch.GetTimestamp());
            }
        });
    }

    [Fact]
    public void Concurrency_SeedHandleDeviceChangeAndRecord_MaintainsBoundedConsistentCache()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);

        Parallel.For(0, 6, workerId =>
        {
            for (int i = 0; i < 250; i++)
            {
                var handle = new IntPtr(((workerId * 32) + (i % 40)) + 1);
                if (i % 5 == 0)
                {
                    classifier.SeedCachedDeviceForTest(
                        handle,
                        i % 2 == 0 ? InputDeviceKind.BuiltInTrackpad : InputDeviceKind.ExternalMouse,
                        recordTouchpadHid: i % 10 == 0);
                }
                else if (i % 5 == 1)
                {
                    classifier.HandleDeviceChange(new IntPtr(2), handle);
                }
                else
                {
                    classifier.RecordMouseHeader(
                        handle,
                        i % 2 == 0 ? InputDeviceKind.ExternalMouse : InputDeviceKind.BuiltInTrackpad);
                }

                _ = classifier.IsLikelyTrackpadWheelEvent(i % 2 == 0 ? 120 : 30, Stopwatch.GetTimestamp());
            }
        });

        Assert.InRange(classifier.CachedDeviceCountForTest, 0, 64);

        classifier.HandleDeviceChange(IntPtr.Zero, IntPtr.Zero);
        Assert.Equal(0, classifier.CachedDeviceCountForTest);
        Assert.Equal(InputDeviceKind.Unknown, classifier.LastMouseKind);
        Assert.False(classifier.HasTouchpadDeviceForTest);
    }

    [Fact]
    public void RecordMouseHeader_TransientQueryFailure_IsNotCached()
    {
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        var deviceHandle = new IntPtr(9001);
        int queryCount = 0;

        classifier.QueryDeviceKindOverrideForTest = (_, _) =>
        {
            queryCount++;
            return queryCount == 1
                ? (false, InputDeviceKind.ExternalMouse)
                : (true, InputDeviceKind.BuiltInTrackpad);
        };

        classifier.RecordMouseHeader(deviceHandle);
        Assert.Equal(InputDeviceKind.ExternalMouse, classifier.LastMouseKind);
        Assert.Equal(0, classifier.CachedDeviceCountForTest);

        // Second call must re-query instead of using a cached transient failure
        classifier.RecordMouseHeader(deviceHandle);
        Assert.Equal(InputDeviceKind.BuiltInTrackpad, classifier.LastMouseKind);
        Assert.Equal(1, classifier.CachedDeviceCountForTest);
        Assert.True(classifier.HasTouchpadDeviceForTest);
    }

    [Fact]
    public void EvictionAtCapacity_EvictedTrackpadRemoval_StillClearsTouchpadPresence()
    {
        const nint gidcRemoval = 2;
        using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: true);
        var evictedTrackpad = new IntPtr(7000);
        classifier.SeedCachedDeviceForTest(evictedTrackpad, InputDeviceKind.BuiltInTrackpad, recordTouchpadHid: true);

        // Fill cache with 64 other trackpads so evictedTrackpad is forced out of _deviceCache
        for (int i = 1; i <= 65; i++)
        {
            classifier.SeedCachedDeviceForTest(new IntPtr(8000 + i), InputDeviceKind.BuiltInTrackpad, recordTouchpadHid: false);
        }

        Assert.Equal(64, classifier.CachedDeviceCountForTest);
        Assert.True(classifier.HasTouchpadDeviceForTest);

        // Remove all 65 newer trackpads and also the originally evicted trackpad handle
        for (int i = 1; i <= 65; i++)
        {
            classifier.HandleDeviceChange((IntPtr)gidcRemoval, new IntPtr(8000 + i));
        }
        classifier.HandleDeviceChange((IntPtr)gidcRemoval, evictedTrackpad);

        Assert.False(classifier.HasTouchpadDeviceForTest);
    }
}
