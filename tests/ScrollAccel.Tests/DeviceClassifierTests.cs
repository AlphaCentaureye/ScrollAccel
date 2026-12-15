using System.Diagnostics;
using ScrollAccel.Services;
using Xunit;

namespace ScrollAccel.Tests;

public sealed class DeviceClassifierTests
{
    [Theory]
    [InlineData(@"\\?\HID#VID_046D&PID_C548#7&123456&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", InputDeviceKind.ExternalMouse)]
    [InlineData(@"\\?\HID#{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&02046d_PID&b034#8&abc", InputDeviceKind.ExternalMouse)]
    [InlineData(@"\\?\HID#MSFT0001&Col02#5&12345&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", InputDeviceKind.BuiltInTrackpad)]
    [InlineData(@"\\?\ACPI#SYN1234#4&1234&0#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", InputDeviceKind.BuiltInTrackpad)]
    [InlineData(@"\\?\HID#ELAN0678&Col01#5&1234&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", InputDeviceKind.BuiltInTrackpad)]
    [InlineData(@"\\?\ACPI#PNP0F13#4&1234&0#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", InputDeviceKind.BuiltInTrackpad)]
    public void ClassifyDeviceStrings_DistinguishesExternalMiceAndTrackpads(string deviceName, InputDeviceKind expected)
    {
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
}
