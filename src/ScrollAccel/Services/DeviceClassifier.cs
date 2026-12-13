using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ScrollAccel.Services;

public enum InputDeviceKind
{
    Unknown = 0,
    ExternalMouse = 1,
    BuiltInTrackpad = 2
}

public sealed unsafe class DeviceClassifier : IDisposable
{
    private const long TouchpadRecentWindowMs = 180;
    private const long TouchpadSubDetentWindowMs = 400;
    private const long LegacyTrackpadActiveWindowMs = 1500;
    private const int MaxDeviceCacheEntries = 64;

    private static readonly string[] TrackpadTokens =
    [
        "TOUCHPAD", "TRACKPAD", "CLICKPAD", "SYNAPTICS", "SYNA",
        "ACPI\\SYN", "ACPI#SYN", "HID\\SYN", "HID#SYN",
        "ELAN", "ETD", "ALPS", "GXTP", "TPAD", "MSFT0001", "MSFT0002",
        "PNP0F13", "I2C", "PS2", "SERENUM"
    ];

    private static readonly string[] AcpiPrefixes = ["ACPI\\", "ACPI#"];
    private static readonly string[] ExternalMousePrefixes = ["HID\\VID_", "HID#VID_", "BTHENUM", "BTHLEDEVICE", "USB\\VID_", "USB#VID_"];

    private readonly ConcurrentDictionary<IntPtr, InputDeviceKind> _deviceCache = new();
    private readonly HwndSource _hwndSource;
    private readonly long _frequency = Stopwatch.Frequency;

    private long _lastTouchpadHidTicks;
    private long _lastMouseEventTicks;
    private int _lastMouseKind = (int)InputDeviceKind.Unknown;
    private int _hasTouchpadDevice;
    private bool _disposed;

    public DeviceClassifier()
    {
        var parameters = new HwndSourceParameters("ScrollAccel.RawInput")
        {
            ParentWindow = NativeMethods.HWND_MESSAGE,
            Width = 0,
            Height = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        RegisterDevices(_hwndSource.Handle);
    }

    public InputDeviceKind LastMouseKind => (InputDeviceKind)Volatile.Read(ref _lastMouseKind);

    public bool IsLikelyTrackpadWheelEvent(int rawWheelDelta)
    {
        long now = Stopwatch.GetTimestamp();
        long tpTicks = Volatile.Read(ref _lastTouchpadHidTicks);

        if (tpTicks != 0)
        {
            double tpElapsedMs = (now - tpTicks) * 1000.0 / _frequency;
            if (tpElapsedMs <= TouchpadRecentWindowMs)
                return true;

            if (rawWheelDelta % AccelerationEngine.StandardWheelDelta != 0 &&
                tpElapsedMs <= TouchpadSubDetentWindowMs &&
                Volatile.Read(ref _hasTouchpadDevice) != 0)
            {
                return true;
            }
        }

        var lastKind = (InputDeviceKind)Volatile.Read(ref _lastMouseKind);
        if (lastKind == InputDeviceKind.BuiltInTrackpad)
        {
            long mouseTicks = Volatile.Read(ref _lastMouseEventTicks);
            if (mouseTicks != 0)
            {
                double mouseElapsedMs = (now - mouseTicks) * 1000.0 / _frequency;
                if (mouseElapsedMs <= LegacyTrackpadActiveWindowMs)
                    return true;
            }
        }

        return false;
    }

    public static InputDeviceKind ClassifyDeviceStrings(
        string? deviceName,
        string? description = null,
        string? hardwareIds = null,
        string? enumerator = null)
    {
        if (string.IsNullOrWhiteSpace(deviceName) &&
            string.IsNullOrWhiteSpace(description) &&
            string.IsNullOrWhiteSpace(hardwareIds) &&
            string.IsNullOrWhiteSpace(enumerator))
        {
            return InputDeviceKind.Unknown;
        }

        // Explicit touchpad / trackpad identifiers (Precision Touchpads, Synaptics, ELAN, Alps, Goodix, PS/2)
        if (MatchesAny(deviceName, description, hardwareIds, enumerator, TrackpadTokens))
            return InputDeviceKind.BuiltInTrackpad;

        // Internal ACPI-attached pointing devices are built-in trackpads/trackpoints
        if (MatchesAny(deviceName, description, hardwareIds, enumerator, AcpiPrefixes) ||
            string.Equals(enumerator, "ACPI", StringComparison.OrdinalIgnoreCase))
        {
            return InputDeviceKind.BuiltInTrackpad;
        }

        // Standard external USB / Bluetooth / Wireless receiver mice
        if (MatchesAny(deviceName, description, hardwareIds, enumerator, ExternalMousePrefixes))
            return InputDeviceKind.ExternalMouse;

        return InputDeviceKind.ExternalMouse;
    }

    private static bool MatchesAny(string? s1, string? s2, string? s3, string? s4, string[] tokens)
    {
        foreach (string token in tokens)
        {
            if ((s1 is not null && s1.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (s2 is not null && s2.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (s3 is not null && s3.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (s4 is not null && s4.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private static void RegisterDevices(IntPtr hwnd)
    {
        var devices = new NativeMethods.RAWINPUTDEVICE[]
        {
            new()
            {
                UsUsagePage = NativeMethods.HID_USAGE_PAGE_GENERIC,
                UsUsage = NativeMethods.HID_USAGE_GENERIC_MOUSE,
                DwFlags = NativeMethods.RIDEV_INPUTSINK | NativeMethods.RIDEV_DEVNOTIFY,
                HwndTarget = hwnd
            },
            new()
            {
                UsUsagePage = NativeMethods.HID_USAGE_PAGE_DIGITIZER,
                UsUsage = NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD,
                DwFlags = NativeMethods.RIDEV_INPUTSINK | NativeMethods.RIDEV_DEVNOTIFY,
                HwndTarget = hwnd
            }
        };

        NativeMethods.RegisterRawInputDevices(devices, (uint)devices.Length, (uint)sizeof(NativeMethods.RAWINPUTDEVICE));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_INPUT)
        {
            ProcessRawInput(lParam);
        }
        else if (msg == NativeMethods.WM_INPUT_DEVICE_CHANGE)
        {
            _deviceCache.Clear();
        }
        return IntPtr.Zero;
    }

    private void ProcessRawInput(IntPtr hRawInput)
    {
        uint size = 0;
        uint headerSize = (uint)sizeof(NativeMethods.RAWINPUTHEADER);
        if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, null, ref size, headerSize) != 0 || size == 0)
            return;

        if (size <= 256)
        {
            byte* stackBuf = stackalloc byte[256];
            HandleRawInputBuffer(hRawInput, stackBuf, size, headerSize);
        }
        else
        {
            byte* heapBuf = (byte*)NativeMemory.Alloc(size);
            try
            {
                HandleRawInputBuffer(hRawInput, heapBuf, size, headerSize);
            }
            finally
            {
                NativeMemory.Free(heapBuf);
            }
        }
    }

    private void HandleRawInputBuffer(IntPtr hRawInput, byte* buffer, uint size, uint headerSize)
    {
        uint actual = size;
        if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_INPUT, buffer, ref actual, headerSize) == unchecked((uint)-1))
            return;

        var header = *(NativeMethods.RAWINPUTHEADER*)buffer;
        if (header.DwType == NativeMethods.RIM_TYPEHID)
        {
            var kind = GetOrClassifyDevice(header.HDevice, isHidQuery: true);
            if (kind == InputDeviceKind.BuiltInTrackpad)
            {
                Volatile.Write(ref _hasTouchpadDevice, 1);
                Volatile.Write(ref _lastTouchpadHidTicks, Stopwatch.GetTimestamp());
            }
            return;
        }

        if (header.DwType == NativeMethods.RIM_TYPEMOUSE)
        {
            var kind = header.HDevice == IntPtr.Zero
                ? InputDeviceKind.BuiltInTrackpad
                : GetOrClassifyDevice(header.HDevice, isHidQuery: false);

            Volatile.Write(ref _lastMouseKind, (int)kind);
            Volatile.Write(ref _lastMouseEventTicks, Stopwatch.GetTimestamp());
        }
    }

    private InputDeviceKind GetOrClassifyDevice(IntPtr hDevice, bool isHidQuery)
    {
        if (hDevice == IntPtr.Zero)
            return InputDeviceKind.BuiltInTrackpad;

        if (_deviceCache.TryGetValue(hDevice, out var cached))
            return cached;

        if (_deviceCache.Count >= MaxDeviceCacheEntries)
            _deviceCache.Clear();

        InputDeviceKind kind = QueryDeviceKind(hDevice, isHidQuery);
        _deviceCache[hDevice] = kind;
        return kind;
    }

    private static InputDeviceKind QueryDeviceKind(IntPtr hDevice, bool isHidQuery)
    {
        var info = new NativeMethods.RID_DEVICE_INFO
        {
            CbSize = (uint)sizeof(NativeMethods.RID_DEVICE_INFO)
        };
        uint infoSize = info.CbSize;
        if (NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICEINFO, &info, ref infoSize) != unchecked((uint)-1))
        {
            if (info.DwType == NativeMethods.RIM_TYPEHID &&
                info.Hid.UsUsagePage == NativeMethods.HID_USAGE_PAGE_DIGITIZER &&
                info.Hid.UsUsage == NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD)
            {
                return InputDeviceKind.BuiltInTrackpad;
            }
        }

        if (isHidQuery)
            return InputDeviceKind.Unknown;

        uint charCount = 0;
        NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICENAME, null, ref charCount);
        if (charCount == 0 || charCount > 1024)
            return InputDeviceKind.ExternalMouse;

        char* nameBuf = stackalloc char[(int)charCount];
        if (NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICENAME, nameBuf, ref charCount) == unchecked((uint)-1))
            return InputDeviceKind.ExternalMouse;

        string deviceName = new(nameBuf);
        return ClassifyDeviceStrings(deviceName);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
