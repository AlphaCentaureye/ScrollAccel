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
}
