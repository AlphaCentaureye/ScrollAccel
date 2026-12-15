using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ScrollAccel.Services;

internal enum InputDeviceKind
{
    Unknown = 0,
    ExternalMouse = 1,
    BuiltInTrackpad = 2
}

internal sealed unsafe class DeviceClassifier : IDisposable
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

    private readonly Dictionary<IntPtr, InputDeviceKind> _deviceCache = new();
    private readonly HashSet<IntPtr> _knownTouchpadHandles = new();
    private readonly object _cacheLock = new();
    private readonly long _touchpadRecentTicks = Stopwatch.Frequency * TouchpadRecentWindowMs / 1000;
    private readonly long _touchpadSubDetentTicks = Stopwatch.Frequency * TouchpadSubDetentWindowMs / 1000;
    private readonly long _legacyTrackpadActiveTicks = Stopwatch.Frequency * LegacyTrackpadActiveWindowMs / 1000;
    private readonly long _maxCrossThreadSkewTicks = Math.Max(1, Stopwatch.Frequency * 10 / 1000);
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly NativeMethods.WndProcDelegate? _wndProcDelegate;
    private readonly Thread? _rawInputThread;

    private uint _rawInputThreadId;
    private IntPtr _lastRawDeviceHandle;
    private InputDeviceKind _lastRawDeviceKind;
    private InputDeviceKind _publishedMouseKind = InputDeviceKind.Unknown;
    private long _lastTouchpadHidTicks;
    private long _lastMouseEventTicks;
    private int _lastMouseKind = (int)InputDeviceKind.Unknown;
    private int _hasTouchpadDevice;
    private int _desiredActive = 1;
    private volatile bool _isRegistered;
    private volatile Func<IntPtr, bool, (bool Success, InputDeviceKind Kind)>? _queryDeviceKindOverrideForTest;
    private int _disposedFlag;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;
    internal bool IsRawInputRegisteredForTest => _isRegistered;
    internal Func<IntPtr, bool, (bool Success, InputDeviceKind Kind)>? QueryDeviceKindOverrideForTest
    {
        get => _queryDeviceKindOverrideForTest;
        set => _queryDeviceKindOverrideForTest = value;
    }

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
            Priority = ThreadPriority.AboveNormal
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
        int prev = Interlocked.Exchange(ref _desiredActive, target);
        if (prev == target && (!active || _isRegistered))
            return;

        uint threadId = Volatile.Read(ref _rawInputThreadId);
        if (threadId != 0 && !IsDisposed)
            NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_APP_SYNC_STATE, IntPtr.Zero, IntPtr.Zero);
    }

    public bool IsLikelyTrackpadWheelEvent(int rawWheelDelta) =>
        IsLikelyTrackpadWheelEvent(rawWheelDelta, Stopwatch.GetTimestamp());

    public bool IsLikelyTrackpadWheelEvent(int rawWheelDelta, long timestampTicks)
    {
        long tpTicks = Volatile.Read(ref _lastTouchpadHidTicks);

        if (tpTicks != 0)
        {
            long tpElapsedTicks = timestampTicks - tpTicks;
            if (tpElapsedTicks >= -_maxCrossThreadSkewTicks)
            {
                if (tpElapsedTicks <= _touchpadRecentTicks)
                    return true;

                if (rawWheelDelta % AccelerationEngine.StandardWheelDelta != 0 &&
                    tpElapsedTicks <= _touchpadSubDetentTicks &&
                    Volatile.Read(ref _hasTouchpadDevice) != 0)
                {
                    return true;
                }
            }
        }

        var lastKind = (InputDeviceKind)Volatile.Read(ref _lastMouseKind);
        if (lastKind == InputDeviceKind.BuiltInTrackpad)
        {
            long mouseTicks = Volatile.Read(ref _lastMouseEventTicks);
            if (mouseTicks != 0)
            {
                long mouseElapsedTicks = timestampTicks - mouseTicks;
                if (mouseElapsedTicks >= -_maxCrossThreadSkewTicks && mouseElapsedTicks <= _legacyTrackpadActiveTicks)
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
        return ClassifyDeviceSpans(deviceName, description, hardwareIds, enumerator);
    }

    private static InputDeviceKind ClassifyDeviceSpans(
        ReadOnlySpan<char> deviceName,
        ReadOnlySpan<char> description = default,
        ReadOnlySpan<char> hardwareIds = default,
        ReadOnlySpan<char> enumerator = default)
    {
        if (deviceName.IsWhiteSpace() &&
            description.IsWhiteSpace() &&
            hardwareIds.IsWhiteSpace() &&
            enumerator.IsWhiteSpace())
        {
            return InputDeviceKind.Unknown;
        }

        // Explicit touchpad / trackpad identifiers (Precision Touchpads, Synaptics, ELAN, Alps, Goodix, PS/2)
        if (MatchesAny(deviceName, description, hardwareIds, enumerator, TrackpadTokens))
            return InputDeviceKind.BuiltInTrackpad;

        // Internal ACPI-attached pointing devices are built-in trackpads/trackpoints
        if (MatchesAny(deviceName, description, hardwareIds, enumerator, AcpiPrefixes) ||
            enumerator.Equals("ACPI", StringComparison.OrdinalIgnoreCase))
        {
            return InputDeviceKind.BuiltInTrackpad;
        }

        return InputDeviceKind.ExternalMouse;
    }

    private static bool MatchesAny(
        ReadOnlySpan<char> s1,
        ReadOnlySpan<char> s2,
        ReadOnlySpan<char> s3,
        ReadOnlySpan<char> s4,
        string[] tokens)
    {
        foreach (string token in tokens)
        {
            if ((!s1.IsEmpty && s1.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (!s2.IsEmpty && s2.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (!s3.IsEmpty && s3.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                (!s4.IsEmpty && s4.Contains(token, StringComparison.OrdinalIgnoreCase)))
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
            {
                isRegistered = true;
                _isRegistered = true;
            }
        }
        else
        {
            UnregisterDevices();
            isRegistered = false;
            lock (_cacheLock)
                ResetDeviceCacheLocked(clearTouchpadPresence: true);
            _isRegistered = false;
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
            // Ensure the thread message queue exists before publishing the thread ID
            NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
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

                if (hwnd != IntPtr.Zero && !IsDisposed && Volatile.Read(ref _desiredActive) != 0)
                {
                    isRegistered = RegisterDevices(hwnd);
                    _isRegistered = isRegistered;
                    if (isRegistered && IsDisposed)
                    {
                        UnregisterDevices();
                        isRegistered = false;
                        _isRegistered = false;
                    }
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
            Volatile.Write(ref _rawInputThreadId, 0);
            if (isRegistered)
            {
                UnregisterDevices();
                _isRegistered = false;
            }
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
                HandleDeviceChange(wParam, lParam);
            }
        }
#pragma warning disable CA1031 // Win32 window procedure must not unwind managed exceptions across native boundaries
        catch
        {
            // Never let exceptions unwind across Win32 message dispatch
        }
#pragma warning restore CA1031

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    internal void HandleDeviceChange(IntPtr wParam, IntPtr hDevice)
    {
        const nint GidcArrival = 1;

        lock (_cacheLock)
        {
            if (hDevice == IntPtr.Zero)
            {
                ResetDeviceCacheLocked(clearTouchpadPresence: true);
                return;
            }

            if (_lastRawDeviceHandle == hDevice)
            {
                _lastRawDeviceHandle = IntPtr.Zero;
                _lastRawDeviceKind = InputDeviceKind.Unknown;
            }

            bool removedFromCache = _deviceCache.Remove(hDevice, out var removedKind);
            if (wParam != (IntPtr)GidcArrival)
            {
                bool removedKnownTouchpad = _knownTouchpadHandles.Remove(hDevice);
                if (removedKnownTouchpad || (removedFromCache && removedKind == InputDeviceKind.BuiltInTrackpad))
                {
                    bool anyTouchpadRemaining = _knownTouchpadHandles.Count > 0;
                    if (!anyTouchpadRemaining)
                    {
                        foreach (var kind in _deviceCache.Values)
                        {
                            if (kind == InputDeviceKind.BuiltInTrackpad)
                            {
                                anyTouchpadRemaining = true;
                                break;
                            }
                        }
                    }
                    Volatile.Write(ref _hasTouchpadDevice, anyTouchpadRemaining ? 1 : 0);
                    if (!anyTouchpadRemaining)
                    {
                        Volatile.Write(ref _lastTouchpadHidTicks, 0);
                        if (_publishedMouseKind == InputDeviceKind.BuiltInTrackpad)
                        {
                            _publishedMouseKind = InputDeviceKind.Unknown;
                            Volatile.Write(ref _lastMouseKind, (int)InputDeviceKind.Unknown);
                            Volatile.Write(ref _lastMouseEventTicks, 0);
                        }
                    }
                }
            }
        }
    }

    private void ResetDeviceCacheLocked(bool clearTouchpadPresence)
    {
        _deviceCache.Clear();
        _lastRawDeviceHandle = IntPtr.Zero;
        _lastRawDeviceKind = InputDeviceKind.Unknown;
        _publishedMouseKind = InputDeviceKind.Unknown;
        Volatile.Write(ref _lastMouseEventTicks, 0);
        Volatile.Write(ref _lastMouseKind, (int)InputDeviceKind.Unknown);
        if (clearTouchpadPresence)
        {
            _knownTouchpadHandles.Clear();
            Volatile.Write(ref _hasTouchpadDevice, 0);
            Volatile.Write(ref _lastTouchpadHidTicks, 0);
        }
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
            InputDeviceKind kind;
            lock (_cacheLock)
                kind = GetOrClassifyDeviceLocked(header.HDevice, isHidQuery: true);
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

        lock (_cacheLock)
        {
            var kind = simulatedDeviceKind ?? GetOrClassifyDeviceLocked(hDevice, isHidQuery: false);
            if (kind == InputDeviceKind.BuiltInTrackpad)
            {
                TrackTouchpadHandleLocked(hDevice);
                Volatile.Write(ref _lastMouseEventTicks, Stopwatch.GetTimestamp());
            }

            if (_publishedMouseKind != kind)
            {
                _publishedMouseKind = kind;
                Volatile.Write(ref _lastMouseKind, (int)kind);
            }
        }
    }

    internal void SeedCachedDeviceForTest(IntPtr hDevice, InputDeviceKind kind, bool recordTouchpadHid = false, long? timestampTicks = null)
    {
        if (hDevice == IntPtr.Zero)
            return;

        lock (_cacheLock)
        {
            if (!_deviceCache.ContainsKey(hDevice) && _deviceCache.Count >= MaxDeviceCacheEntries)
                EvictOneCacheEntryLocked();

            _deviceCache[hDevice] = kind;
            _lastRawDeviceHandle = hDevice;
            _lastRawDeviceKind = kind;

            long now = timestampTicks ?? Stopwatch.GetTimestamp();
            if (kind == InputDeviceKind.BuiltInTrackpad)
            {
                TrackTouchpadHandleLocked(hDevice);
                if (recordTouchpadHid)
                {
                    Volatile.Write(ref _lastTouchpadHidTicks, now);
                    return;
                }
                Volatile.Write(ref _lastMouseEventTicks, now);
            }

            if (_publishedMouseKind != kind)
            {
                _publishedMouseKind = kind;
                Volatile.Write(ref _lastMouseKind, (int)kind);
            }
        }
    }

    internal int CachedDeviceCountForTest
    {
        get
        {
            lock (_cacheLock)
                return _deviceCache.Count;
        }
    }
    internal bool HasTouchpadDeviceForTest => Volatile.Read(ref _hasTouchpadDevice) != 0;

    private void TrackTouchpadHandleLocked(IntPtr hDevice)
    {
        if (hDevice != IntPtr.Zero && _knownTouchpadHandles.Count < MaxDeviceCacheEntries)
            _knownTouchpadHandles.Add(hDevice);
        Volatile.Write(ref _hasTouchpadDevice, 1);
    }

    private InputDeviceKind GetOrClassifyDeviceLocked(IntPtr hDevice, bool isHidQuery)
    {
        if (hDevice == IntPtr.Zero)
            return InputDeviceKind.Unknown;

        if (hDevice == _lastRawDeviceHandle)
            return _lastRawDeviceKind;

        if (!_deviceCache.TryGetValue(hDevice, out var kind))
        {
            bool querySucceeded = TryQueryDeviceKind(hDevice, isHidQuery, out kind);
            if (!querySucceeded)
                return kind;

            if (_deviceCache.Count >= MaxDeviceCacheEntries)
                EvictOneCacheEntryLocked();

            _deviceCache[hDevice] = kind;
            if (kind == InputDeviceKind.BuiltInTrackpad)
                TrackTouchpadHandleLocked(hDevice);
        }

        _lastRawDeviceHandle = hDevice;
        _lastRawDeviceKind = kind;
        return kind;
    }

    private void EvictOneCacheEntryLocked()
    {
        IntPtr candidate = IntPtr.Zero;
        bool foundCandidate = false;

        foreach (var kvp in _deviceCache)
        {
            if (kvp.Key == _lastRawDeviceHandle)
                continue;

            if (kvp.Value != InputDeviceKind.BuiltInTrackpad)
            {
                candidate = kvp.Key;
                foundCandidate = true;
                break;
            }

            if (!foundCandidate)
            {
                candidate = kvp.Key;
                foundCandidate = true;
            }
        }

        if (!foundCandidate)
        {
            foreach (var kvp in _deviceCache)
            {
                candidate = kvp.Key;
                foundCandidate = true;
                break;
            }
        }

        if (foundCandidate)
            _deviceCache.Remove(candidate);
    }

    private bool TryQueryDeviceKind(IntPtr hDevice, bool isHidQuery, out InputDeviceKind kind)
    {
        if (_queryDeviceKindOverrideForTest is { } overrideQuery)
        {
            var result = overrideQuery(hDevice, isHidQuery);
            kind = result.Kind;
            return result.Success;
        }

        if (isHidQuery)
        {
            var info = new NativeMethods.RID_DEVICE_INFO
            {
                CbSize = (uint)sizeof(NativeMethods.RID_DEVICE_INFO)
            };
            uint infoSize = info.CbSize;
            if (NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICEINFO, &info, ref infoSize) == unchecked((uint)-1) ||
                infoSize < (uint)sizeof(NativeMethods.RID_DEVICE_INFO))
            {
                kind = InputDeviceKind.Unknown;
                return false;
            }

            kind = info.DwType == NativeMethods.RIM_TYPEHID &&
                   info.Hid.UsUsagePage == NativeMethods.HID_USAGE_PAGE_DIGITIZER &&
                   info.Hid.UsUsage == NativeMethods.HID_USAGE_DIGITIZER_TOUCH_PAD
                ? InputDeviceKind.BuiltInTrackpad
                : InputDeviceKind.Unknown;
            return true;
        }

        uint charCount = 0;
        if (NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICENAME, null, ref charCount) == unchecked((uint)-1) ||
            charCount == 0 ||
            charCount > 1024)
        {
            kind = InputDeviceKind.ExternalMouse;
            return false;
        }

        int allocCount = (int)charCount;
        Span<char> nameBuf = stackalloc char[allocCount];
        nameBuf.Clear();
        uint resultCount;
        fixed (char* pNameBuf = nameBuf)
        {
            resultCount = NativeMethods.GetRawInputDeviceInfoW(hDevice, NativeMethods.RIDI_DEVICENAME, pNameBuf, ref charCount);
        }
        if (resultCount == unchecked((uint)-1) || resultCount == 0)
        {
            kind = InputDeviceKind.ExternalMouse;
            return false;
        }

        int safeLength = (int)Math.Min(resultCount, (uint)allocCount);
        ReadOnlySpan<char> nameSpan = nameBuf[..safeLength];
        int nullIndex = nameSpan.IndexOf('\0');
        if (nullIndex >= 0)
            nameSpan = nameSpan[..nullIndex];

        if (nameSpan.IsEmpty)
        {
            kind = InputDeviceKind.ExternalMouse;
            return false;
        }

        kind = ClassifyDeviceSpans(nameSpan);
        return true;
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
