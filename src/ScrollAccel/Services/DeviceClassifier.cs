using System.Diagnostics;
using System.Runtime.InteropServices;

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

    private readonly Dictionary<IntPtr, InputDeviceKind> _deviceCache = new();
    private readonly long _frequency = Stopwatch.Frequency;
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly NativeMethods.WndProcDelegate? _wndProcDelegate;
    private readonly Thread? _rawInputThread;

    private uint _rawInputThreadId;
    private long _lastTouchpadHidTicks;
    private long _lastMouseEventTicks;
    private int _lastMouseKind = (int)InputDeviceKind.Unknown;
    private int _hasTouchpadDevice;
    private int _desiredActive = 1;
    private int _disposedFlag;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public DeviceClassifier()
        : this(startRawInputListener: true, startActive: true)
    {
    }

    internal DeviceClassifier(bool startRawInputListener, bool startActive = true)
    {
        _desiredActive = startActive ? 1 : 0;

        if (!startRawInputListener)
        {
            _readyEvent.Set();
            return;
        }

        _wndProcDelegate = WndProc;
        _rawInputThread = new Thread(RawInputLoop)
        {
            IsBackground = true,
            Name = "ScrollAccel.RawInput",
            Priority = ThreadPriority.Normal
        };
        _rawInputThread.Start();
        _readyEvent.Wait(2000);
    }

    public InputDeviceKind LastMouseKind => (InputDeviceKind)Volatile.Read(ref _lastMouseKind);

    public void SetActive(bool active)
    {
        if (IsDisposed)
            return;

        int target = active ? 1 : 0;
        if (Interlocked.Exchange(ref _desiredActive, target) == target)
            return;

        uint threadId = Volatile.Read(ref _rawInputThreadId);
        if (threadId != 0)
            NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_APP_SYNC_STATE, IntPtr.Zero, IntPtr.Zero);
    }

    public bool IsLikelyTrackpadWheelEvent(int rawWheelDelta) =>
        IsLikelyTrackpadWheelEvent(rawWheelDelta, Stopwatch.GetTimestamp());

    public bool IsLikelyTrackpadWheelEvent(int rawWheelDelta, long timestampTicks)
    {
        long tpTicks = Volatile.Read(ref _lastTouchpadHidTicks);

        if (tpTicks != 0)
        {
            double tpElapsedMs = (timestampTicks - tpTicks) * 1000.0 / _frequency;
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
                double mouseElapsedMs = (timestampTicks - mouseTicks) * 1000.0 / _frequency;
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

    private static bool RegisterDevices(IntPtr hwnd)
    {
        NativeMethods.RAWINPUTDEVICE* devices = stackalloc NativeMethods.RAWINPUTDEVICE[2];
        devices[0] = new NativeMethods.RAWINPUTDEVICE
        {
            UsUsagePage = NativeMethods.HID_USAGE_PAGE_GENERIC,
            UsUsage = NativeMethods.HID_USAGE_GENERIC_MOUSE,
            DwFlags = NativeMethods.RIDEV_INPUTSINK | NativeMethods.RIDEV_DEVNOTIFY,
            HwndTarget = hwnd
        };
        devices[1] = new NativeMethods.RAWINPUTDEVICE
        {
            UsUsagePage = NativeMethods.HID_USAGE_PAGE_DIGITIZER,
            UsUsage = NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD,
            DwFlags = NativeMethods.RIDEV_INPUTSINK | NativeMethods.RIDEV_DEVNOTIFY,
            HwndTarget = hwnd
        };

        return NativeMethods.RegisterRawInputDevices(devices, 2, (uint)sizeof(NativeMethods.RAWINPUTDEVICE));
    }

    private static void UnregisterDevices()
    {
        NativeMethods.RAWINPUTDEVICE* devices = stackalloc NativeMethods.RAWINPUTDEVICE[2];
        devices[0] = new NativeMethods.RAWINPUTDEVICE
        {
            UsUsagePage = NativeMethods.HID_USAGE_PAGE_GENERIC,
            UsUsage = NativeMethods.HID_USAGE_GENERIC_MOUSE,
            DwFlags = NativeMethods.RIDEV_REMOVE,
            HwndTarget = IntPtr.Zero
        };
        devices[1] = new NativeMethods.RAWINPUTDEVICE
        {
            UsUsagePage = NativeMethods.HID_USAGE_PAGE_DIGITIZER,
            UsUsage = NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD,
            DwFlags = NativeMethods.RIDEV_REMOVE,
            HwndTarget = IntPtr.Zero
        };

        NativeMethods.RegisterRawInputDevices(devices, 2, (uint)sizeof(NativeMethods.RAWINPUTDEVICE));
    }

    private void SyncRawInputRegistration(IntPtr hwnd, ref bool isRegistered)
    {
        bool wantActive = !IsDisposed && Volatile.Read(ref _desiredActive) != 0;
        if (wantActive == isRegistered)
            return;

        if (wantActive)
        {
            if (RegisterDevices(hwnd))
                isRegistered = true;
        }
        else
        {
            UnregisterDevices();
            isRegistered = false;
            Volatile.Write(ref _lastTouchpadHidTicks, 0);
            Volatile.Write(ref _lastMouseEventTicks, 0);
            Volatile.Write(ref _lastMouseKind, (int)InputDeviceKind.Unknown);
        }
    }

    private void RawInputLoop()
    {
        string className = $"ScrollAccel.RawInput.{Guid.NewGuid():N}";
        IntPtr hInstance = NativeMethods.GetModuleHandleW(null);
        IntPtr hwnd = IntPtr.Zero;
        ushort classAtom = 0;
        bool isRegistered = false;

        try
        {
            Volatile.Write(ref _rawInputThreadId, NativeMethods.GetCurrentThreadId());

            IntPtr wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate!);
            fixed (char* pClassName = className)
            {
                var wc = new NativeMethods.WNDCLASSEXW
                {
                    CbSize = (uint)sizeof(NativeMethods.WNDCLASSEXW),
                    LpfnWndProc = wndProcPtr,
                    HInstance = hInstance,
                    LpszClassName = pClassName
                };
                classAtom = NativeMethods.RegisterClassExW(&wc);
            }

            if (classAtom != 0)
            {
                hwnd = NativeMethods.CreateWindowExW(
                    0,
                    className,
                    "ScrollAccel.RawInput",
                    0,
                    0, 0, 0, 0,
                    NativeMethods.HWND_MESSAGE,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (hwnd != IntPtr.Zero && Volatile.Read(ref _desiredActive) != 0)
                {
                    isRegistered = RegisterDevices(hwnd);
                }
            }
        }
        finally
        {
            _readyEvent.Set();
        }

        try
        {
            if (hwnd != IntPtr.Zero)
            {
                while (!IsDisposed && NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.Hwnd == IntPtr.Zero && msg.Message == NativeMethods.WM_APP_SYNC_STATE)
                    {
                        SyncRawInputRegistration(hwnd, ref isRegistered);
                        continue;
                    }

                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessageW(ref msg);
                }
            }
        }
        finally
        {
            if (isRegistered)
                UnregisterDevices();
            if (hwnd != IntPtr.Zero)
                NativeMethods.DestroyWindow(hwnd);
            if (classAtom != 0)
                NativeMethods.UnregisterClassW(className, hInstance);
            GC.KeepAlive(_wndProcDelegate);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (IsDisposed)
                return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);

            if (msg == NativeMethods.WM_INPUT)
            {
                ProcessRawInput(lParam);
            }
            else if (msg == NativeMethods.WM_INPUT_DEVICE_CHANGE)
            {
                _deviceCache.Clear();
                Volatile.Write(ref _hasTouchpadDevice, 0);
            }
        }
        catch
        {
            // Never let exceptions unwind across Win32 message dispatch
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ProcessRawInput(IntPtr hRawInput)
    {
        if (IsDisposed || hRawInput == IntPtr.Zero)
            return;

        NativeMethods.RAWINPUTHEADER header;
        uint headerSize = (uint)sizeof(NativeMethods.RAWINPUTHEADER);
        uint size = headerSize;
        if (NativeMethods.GetRawInputData(hRawInput, NativeMethods.RID_HEADER, &header, ref size, headerSize) != headerSize)
            return;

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
            RecordMouseHeader(header.HDevice);
        }
    }

    internal void RecordMouseHeader(IntPtr hDevice, InputDeviceKind? simulatedDeviceKind = null)
    {
        // Software-injected input (e.g. SendInput from SmoothScrollWorker) always has HDevice == IntPtr.Zero.
        // Ignore it so injected scroll frames never overwrite physical mouse classification as BuiltInTrackpad.
        if (hDevice == IntPtr.Zero)
            return;

        var kind = simulatedDeviceKind ?? GetOrClassifyDevice(hDevice, isHidQuery: false);
        Volatile.Write(ref _lastMouseKind, (int)kind);
        Volatile.Write(ref _lastMouseEventTicks, Stopwatch.GetTimestamp());
    }

    private InputDeviceKind GetOrClassifyDevice(IntPtr hDevice, bool isHidQuery)
    {
        if (hDevice == IntPtr.Zero)
            return InputDeviceKind.Unknown;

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

        uint allocCount = charCount;
        char* nameBuf = stackalloc char[(int)allocCount];
        uint resultCount = NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICENAME, nameBuf, ref charCount);
        if (resultCount == unchecked((uint)-1) || resultCount == 0)
            return InputDeviceKind.ExternalMouse;

        int safeLength = (int)Math.Min(resultCount, allocCount);
        string deviceName = new string(nameBuf, 0, safeLength).TrimEnd('\0');
        return ClassifyDeviceStrings(deviceName);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;

        _readyEvent.Wait(500);
        uint threadId = Volatile.Read(ref _rawInputThreadId);
        if (threadId != 0)
        {
            NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (_rawInputThread is { IsAlive: true })
            _rawInputThread.Join(1000);

        if (_rawInputThread is null || !_rawInputThread.IsAlive)
            _readyEvent.Dispose();
    }
}
