using System.Diagnostics;
using System.Runtime.InteropServices;
using ScrollAccel.Models;

namespace ScrollAccel.Services;

internal readonly record struct ScrollInputObservation(
    bool IsTrackpad,
    bool IsIgnored,
    double Multiplier,
    double LinesScrolled);

internal sealed class ScrollInputObservationEventArgs(ScrollInputObservation observation) : EventArgs
{
    public ScrollInputObservation Observation { get; } = observation;
}

internal sealed unsafe class MouseHookService : IDisposable
{
    private const int ErrorInvalidParameter = 87;
    private const long TargetAccessCacheMs = 500;
    private const long PidAccessCacheMs = 2000;
    private const int PidCacheCapacity = 8;

    private struct PidAccessCacheEntry
    {
        public uint Pid;
        public long Ticks;
        public bool Accessible;
    }

    private readonly DeviceClassifier _deviceClassifier;
    private readonly AccelerationEngine _accelerationEngine = new();
    private readonly SmoothScrollWorker _smoothWorker;
    private readonly NativeMethods.LowLevelMouseProc _hookProc;
    private readonly ManualResetEventSlim _hookReadyEvent = new(false);
    private readonly Thread? _hookThread;
    private readonly PidAccessCacheEntry[] _pidAccessCache = new PidAccessCacheEntry[PidCacheCapacity];
    private readonly long _frequency = Stopwatch.Frequency;
    private readonly long _targetAccessCacheTicks = Stopwatch.Frequency * TargetAccessCacheMs / 1000;
    private readonly long _pidAccessCacheTicks = Stopwatch.Frequency * PidAccessCacheMs / 1000;
    private readonly uint _currentPid = (uint)Environment.ProcessId;
    private readonly uint _currentIntegrityRid;
    private readonly bool _currentHasUiAccess;
    private readonly object _observationLock = new();
    private readonly object _settingsUpdateLock = new();
    private readonly WaitCallback _dispatchObservationCallback;

    private IntPtr _hookHandle;
    private uint _hookThreadId;
    private AppSettings _settings;
    private long _settingsGeneration;
    private int _desiredEnabled;
    private int _systemWheelScrollLines = 3;
    private int _mouseWheelRouting = (int)NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS;
    private int _engineResetPending;
    private int _pidCacheNextIndex;
    private IntPtr _cachedTargetHwnd;
    private long _cachedTargetTicks;
    private bool _cachedTargetAccessible = true;
    private IntPtr _cachedForegroundHwnd;
    private long _cachedForegroundTicks;
    private bool _cachedForegroundAccessible = true;
    private ScrollInputObservation _pendingObservation;
    private bool _observationDispatchQueued;
    private int _disposedFlag;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public bool IsHookActive => Volatile.Read(ref _hookHandle) != IntPtr.Zero;

    public event EventHandler<ScrollInputObservationEventArgs>? InputObserved;

    public MouseHookService(AppSettings initialSettings, DeviceClassifier deviceClassifier)
        : this(initialSettings, deviceClassifier, injectWheelDelta: null, startHookThread: true)
    {
    }

    internal MouseHookService(
        AppSettings initialSettings,
        DeviceClassifier deviceClassifier,
        Action<int>? injectWheelDelta,
        bool startHookThread = true)
    {
        ArgumentNullException.ThrowIfNull(initialSettings);
        ArgumentNullException.ThrowIfNull(deviceClassifier);

        _smoothWorker = new SmoothScrollWorker(injectWheelDelta);
        _settings = CloneAndNormalize(initialSettings);
        _desiredEnabled = _settings.Enabled ? 1 : 0;
        _deviceClassifier = deviceClassifier;
        _deviceClassifier.SetActive(ShouldTrackRawInput(_settings));
        _hookProc = HookCallback;
        _dispatchObservationCallback = DispatchPendingObservation;
        if (TryGetProcessSecurityInfo(NativeMethods.GetCurrentProcess(), out uint selfRid, out bool selfUiAccess))
        {
            _currentIntegrityRid = selfRid;
            _currentHasUiAccess = selfUiAccess;
        }
        else
        {
            _currentIntegrityRid = NativeMethods.SECURITY_MANDATORY_MEDIUM_RID;
            _currentHasUiAccess = false;
        }

        RefreshSystemWheelScrollLines();

        if (!startHookThread)
        {
            _hookReadyEvent.Set();
            return;
        }

        _hookThread = new Thread(HookLoop)
        {
            IsBackground = true,
            Name = "ScrollAccel.MouseHook",
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.Start();
        _hookReadyEvent.Wait(2000);
    }

    public void UpdateSettings(AppSettings newSettings)
    {
        ArgumentNullException.ThrowIfNull(newSettings);

        if (IsDisposed)
            return;

        AppSettings normalized = CloneAndNormalize(newSettings);
        bool sendSyncMessage;
        lock (_settingsUpdateLock)
        {
            if (IsDisposed)
                return;

            bool wasInvertScroll = Volatile.Read(ref _settings).InvertScroll;
            int targetEnabled = normalized.Enabled ? 1 : 0;
            Volatile.Write(ref _settings, normalized);
            bool wasEnabled = Interlocked.Exchange(ref _desiredEnabled, targetEnabled) != 0;
            Interlocked.Increment(ref _settingsGeneration);
            _deviceClassifier.SetActive(ShouldTrackRawInput(normalized));

            if (!normalized.Enabled)
            {
                Volatile.Write(ref _engineResetPending, 1);
                _smoothWorker.CancelPending();
            }
            else
            {
                bool invertChanged = wasInvertScroll != normalized.InvertScroll;
                if (!wasEnabled || invertChanged)
                    Volatile.Write(ref _engineResetPending, 1);
                if (!normalized.EnableSmoothMomentum || normalized.GlideDurationMs <= 0 || invertChanged)
                    _smoothWorker.CancelPending();
            }

            sendSyncMessage = (wasEnabled != normalized.Enabled || (normalized.Enabled && !IsHookActive)) && !IsDisposed;
        }

        if (sendSyncMessage)
        {
            uint threadId = Volatile.Read(ref _hookThreadId);
            if (threadId != 0)
                NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_APP_SYNC_STATE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static AppSettings CloneAndNormalize(AppSettings source)
    {
        AppSettings copy = source.Clone();
        copy.Normalize();
        return copy;
    }

    public void RefreshSystemWheelScrollLines()
    {
        if (NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETWHEELSCROLLLINES, 0, out uint lines, 0) && lines is > 0 and <= 50)
            Volatile.Write(ref _systemWheelScrollLines, (int)lines);
        else
            Volatile.Write(ref _systemWheelScrollLines, 3);

        if (NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETMOUSEWHEELROUTING, 0, out uint routing, 0))
            Volatile.Write(ref _mouseWheelRouting, unchecked((int)routing));
        else
            Volatile.Write(ref _mouseWheelRouting, (int)NativeMethods.MOUSEWHEEL_ROUTING_MOUSE_POS);
    }

    private void HookLoop()
    {
        try
        {
            // Ensure a Win32 message queue exists on this thread before publishing _hookThreadId or installing WH_MOUSE_LL
            NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
            Volatile.Write(ref _hookThreadId, NativeMethods.GetCurrentThreadId());

            if (!IsDisposed && Volatile.Read(ref _desiredEnabled) != 0)
                InstallHook();
        }
        finally
        {
            _hookReadyEvent.Set();
        }

        try
        {
            while (!IsDisposed && NativeMethods.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.Hwnd == IntPtr.Zero && msg.Message == NativeMethods.WM_APP_SYNC_STATE)
                {
                    SyncHookState();
                    continue;
                }

                NativeMethods.TranslateMessage(ref msg);
                NativeMethods.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            Volatile.Write(ref _hookThreadId, 0);
            IntPtr handle = Interlocked.Exchange(ref _hookHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
                NativeMethods.UnhookWindowsHookEx(handle);
            GC.KeepAlive(_hookProc);
        }
    }

    private void SyncHookState()
    {
        bool wantHook = !IsDisposed && Volatile.Read(ref _desiredEnabled) != 0;
        IntPtr current = Volatile.Read(ref _hookHandle);

        if (wantHook && current == IntPtr.Zero)
        {
            InstallHook();
        }
        else if (!wantHook && current != IntPtr.Zero)
        {
            IntPtr handle = Interlocked.Exchange(ref _hookHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
                NativeMethods.UnhookWindowsHookEx(handle);
        }
    }

    private void InstallHook()
    {
        if (IsDisposed)
            return;

        IntPtr hMod = NativeMethods.GetModuleHandleW(null);
        IntPtr handle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _hookProc, hMod, 0);
        if (handle == IntPtr.Zero)
        {
            // Retry with IntPtr.Zero module handle as fallback
            handle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _hookProc, IntPtr.Zero, 0);
        }

        if (IsDisposed)
        {
            if (handle != IntPtr.Zero)
                NativeMethods.UnhookWindowsHookEx(handle);
            return;
        }

        Volatile.Write(ref _hookHandle, handle);
    }

    internal void SetMouseWheelRoutingForTest(uint routing) =>
        Volatile.Write(ref _mouseWheelRouting, unchecked((int)routing));

    internal IntPtr InvokeHookForTest(int nCode, IntPtr wParam, IntPtr lParam) =>
        HookCallback(nCode, wParam, lParam);

    internal static bool ShouldTrackRawInput(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Enabled && settings.IgnoreTrackpads && settings.TestInputMode == TestInputMode.AutoDetect;
    }

    internal static bool ShouldPassThroughForUipi(
        bool cursorAccessible,
        bool foregroundAccessible,
        uint mouseWheelRouting,
        TestInputMode testInputMode,
        bool ignoreTrackpads)
    {
        if (!cursorAccessible)
            return true;

        if (mouseWheelRouting is NativeMethods.MOUSEWHEEL_ROUTING_FOCUS or NativeMethods.MOUSEWHEEL_ROUTING_HYBRID &&
            !foregroundAccessible)
        {
            return true;
        }

        return testInputMode == TestInputMode.AutoDetect && ignoreTrackpads && !foregroundAccessible;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || wParam != NativeMethods.WM_MOUSEWHEEL || IsDisposed)
            return NativeMethods.CallNextHookEx(Volatile.Read(ref _hookHandle), nCode, wParam, lParam);

        IntPtr hookHandle = Volatile.Read(ref _hookHandle);
        if (lParam == IntPtr.Zero)
            return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

        try
        {
            var hookData = (NativeMethods.MSLLHOOKSTRUCT*)lParam;

            // Ignore our own injected scroll events
            if (hookData->DwExtraInfo == NativeMethods.InjectedEventTag)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            // Pass through events injected by other tools or Windows touch/PTP synthesis
            if ((hookData->Flags & (NativeMethods.LLMHF_INJECTED | NativeMethods.LLMHF_LOWER_IL_INJECTED)) != 0)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            long genBefore = Volatile.Read(ref _settingsGeneration);
            AppSettings settings = Volatile.Read(ref _settings);
            if (!settings.Enabled)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            short wheelDelta = unchecked((short)(hookData->MouseData >> 16));
            if (wheelDelta == 0)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            long now = Stopwatch.GetTimestamp();

            // UIPI blocks non-elevated SendInput to elevated windows; pass through instead of swallowing input.
            if (!CanSendInputToCursorTarget(hookData->Pt, now))
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            // When hover-scrolling is disabled (focus routing), Windows sends WM_MOUSEWHEEL to the foreground window.
            // Also, UIPI blocks background WM_INPUT (RIDEV_INPUTSINK) while an elevated/UIAccess window holds foreground
            // focus, so pass through in AutoDetect + IgnoreTrackpads mode as well.
            uint wheelRouting = (uint)Volatile.Read(ref _mouseWheelRouting);
            bool needForegroundCheck = wheelRouting is NativeMethods.MOUSEWHEEL_ROUTING_FOCUS or NativeMethods.MOUSEWHEEL_ROUTING_HYBRID ||
                                       (settings.TestInputMode == TestInputMode.AutoDetect && settings.IgnoreTrackpads);
            if (needForegroundCheck && !CanSendInputToForegroundWindow(now))
            {
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            bool isTrackpad = settings.TestInputMode switch
            {
                TestInputMode.ForceTrackpad => true,
                TestInputMode.ForceExternalMouse => false,
                _ => _deviceClassifier.IsLikelyTrackpadWheelEvent(wheelDelta, now)
            };

            int sysLines = Volatile.Read(ref _systemWheelScrollLines);
            int effectiveSysLines = sysLines > 0 ? sysLines : 3;

            if (isTrackpad && settings.IgnoreTrackpads)
            {
                if (InputObserved is not null)
                {
                    double rawLines = (Math.Abs((int)wheelDelta) / (double)AccelerationEngine.StandardWheelDelta) * effectiveSysLines;
                    PublishObservation(new ScrollInputObservation(
                        IsTrackpad: true,
                        IsIgnored: true,
                        Multiplier: 1.0,
                        LinesScrolled: rawLines));
                }
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            if (Interlocked.Exchange(ref _engineResetPending, 0) != 0)
                _accelerationEngine.Reset();

            var result = _accelerationEngine.ProcessWheelTick(wheelDelta, now, _frequency, settings, effectiveSysLines);
            if (!double.IsFinite(result.TargetDelta) || Math.Abs(result.TargetDelta) < 0.001)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            if (IsDisposed || Volatile.Read(ref _desiredEnabled) == 0)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            bool effectiveInvert = settings.InvertScroll;
            double targetDelta = result.TargetDelta;
            bool enableSmoothMomentum = settings.EnableSmoothMomentum;
            int glideDurationMs = settings.GlideDurationMs;
            if (Volatile.Read(ref _settingsGeneration) != genBefore)
            {
                AppSettings latest = Volatile.Read(ref _settings);
                if (!latest.Enabled)
                    return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
                if (latest.InvertScroll != effectiveInvert)
                {
                    targetDelta = -targetDelta;
                    effectiveInvert = latest.InvertScroll;
                }
                enableSmoothMomentum = latest.EnableSmoothMomentum;
                glideDurationMs = latest.GlideDurationMs;
            }

            bool submittedSmooth = enableSmoothMomentum && glideDurationMs > 0;
            _smoothWorker.Submit(
                targetDelta,
                enableSmoothMomentum,
                glideDurationMs,
                result.SpeedClicksPerSec);

            if (IsDisposed || Volatile.Read(ref _desiredEnabled) == 0)
            {
                _smoothWorker.CancelPending();
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            if (Volatile.Read(ref _settingsGeneration) != genBefore)
            {
                AppSettings postSubmitSettings = Volatile.Read(ref _settings);
                if (!postSubmitSettings.Enabled ||
                    postSubmitSettings.InvertScroll != effectiveInvert ||
                    (submittedSmooth && (!postSubmitSettings.EnableSmoothMomentum || postSubmitSettings.GlideDurationMs <= 0)))
                {
                    _smoothWorker.CancelPending();
                }
            }

            if (!IsDisposed && Volatile.Read(ref _desiredEnabled) != 0 && InputObserved is not null)
            {
                PublishObservation(new ScrollInputObservation(
                    IsTrackpad: isTrackpad,
                    IsIgnored: false,
                    Multiplier: result.Multiplier,
                    LinesScrolled: result.LinesScrolled));
            }

            // Consume raw wheel event; SmoothScrollWorker emits accelerated delta(s)
            return (IntPtr)1;
        }
#pragma warning disable CA1031 // Low-level mouse hook callback must never unwind managed exceptions across Win32 boundaries
        catch
        {
            return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
        }
#pragma warning restore CA1031
    }

    private void PublishObservation(ScrollInputObservation observation)
    {
        if (IsDisposed)
            return;

        lock (_observationLock)
        {
            _pendingObservation = observation;
            if (_observationDispatchQueued)
                return;
            _observationDispatchQueued = true;
        }

        ThreadPool.QueueUserWorkItem(_dispatchObservationCallback, this);
    }

    private void DispatchPendingObservation(object? state)
    {
        ScrollInputObservation observation;
        lock (_observationLock)
        {
            _observationDispatchQueued = false;
            observation = _pendingObservation;
        }

        if (!IsDisposed)
            InputObserved?.Invoke(this, new ScrollInputObservationEventArgs(observation));
    }

    private bool CanSendInputToCursorTarget(NativeMethods.POINT pt, long now)
    {
        IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
        return IsWindowAccessible(hwnd, now, ref _cachedTargetHwnd, ref _cachedTargetTicks, ref _cachedTargetAccessible);
    }

    private bool CanSendInputToForegroundWindow(long now)
    {
        IntPtr hwnd = NativeMethods.GetForegroundWindow();
        return IsWindowAccessible(hwnd, now, ref _cachedForegroundHwnd, ref _cachedForegroundTicks, ref _cachedForegroundAccessible);
    }

    private bool IsWindowAccessible(
        IntPtr hwnd,
        long now,
        ref IntPtr cachedHwnd,
        ref long cachedTicks,
        ref bool cachedAccessible)
    {
        if (hwnd == IntPtr.Zero)
            return true;

        if (hwnd == cachedHwnd &&
            (ulong)(now - cachedTicks) < (ulong)_targetAccessCacheTicks)
        {
            return cachedAccessible;
        }

        if (NativeMethods.GetWindowThreadProcessId(hwnd, out uint targetPid) == 0)
            return true;

        bool accessible;
        if (targetPid == _currentPid)
        {
            accessible = true;
        }
        else if (!TryGetCachedPidAccess(targetPid, now, out accessible))
        {
            accessible = IsProcessAccessibleToCurrentProcess(targetPid);
            StorePidAccessCache(targetPid, now, accessible);
        }

        cachedHwnd = hwnd;
        cachedTicks = now;
        cachedAccessible = accessible;
        return accessible;
    }

    internal bool IsSmoothWorkerIdleForTest => _smoothWorker.IsIdleForTest;

    internal bool IsWindowAccessibleForTest(IntPtr hwnd, long now) =>
        IsWindowAccessible(hwnd, now, ref _cachedTargetHwnd, ref _cachedTargetTicks, ref _cachedTargetAccessible);

    internal IntPtr CachedTargetHwndForTest => _cachedTargetHwnd;

    internal void SeedPidCacheForTest(uint targetPid, long ticks, bool accessible) =>
        StorePidAccessCache(targetPid, ticks, accessible);

    internal static bool TryGetCurrentProcessSecurityInfoForTest(out uint rid, out bool hasUiAccess) =>
        TryGetProcessSecurityInfo(NativeMethods.GetCurrentProcess(), out rid, out hasUiAccess);

    internal bool TryGetPidCacheForTest(uint targetPid, long now, out bool accessible) =>
        TryGetCachedPidAccess(targetPid, now, out accessible);

    private bool TryGetCachedPidAccess(uint targetPid, long now, out bool accessible)
    {
        for (int i = 0; i < _pidAccessCache.Length; i++)
        {
            ref readonly var entry = ref _pidAccessCache[i];
            if (entry.Pid == targetPid &&
                (ulong)(now - entry.Ticks) < (ulong)_pidAccessCacheTicks)
            {
                accessible = entry.Accessible;
                return true;
            }
        }

        accessible = true;
        return false;
    }

    private void StorePidAccessCache(uint targetPid, long now, bool accessible)
    {
        int reusableSlot = -1;
        for (int i = 0; i < _pidAccessCache.Length; i++)
        {
            ref var entry = ref _pidAccessCache[i];
            if (entry.Pid == targetPid)
            {
                entry.Ticks = now;
                entry.Accessible = accessible;
                return;
            }

            if (reusableSlot < 0 &&
                (entry.Pid == 0 || (ulong)(now - entry.Ticks) >= (ulong)_pidAccessCacheTicks))
            {
                reusableSlot = i;
            }
        }

        int slot = reusableSlot >= 0 ? reusableSlot : _pidCacheNextIndex;
        if (reusableSlot < 0)
            _pidCacheNextIndex = (slot + 1) % _pidAccessCache.Length;

        _pidAccessCache[slot] = new PidAccessCacheEntry
        {
            Pid = targetPid,
            Ticks = now,
            Accessible = accessible
        };
    }

    private bool IsProcessAccessibleToCurrentProcess(uint targetPid)
    {
        IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, targetPid);
        if (hProc == IntPtr.Zero)
        {
            int openError = Marshal.GetLastWin32Error();
            return EvaluateProcessAccess(
                _currentIntegrityRid,
                _currentHasUiAccess,
                openProcessSucceeded: false,
                openError,
                tokenQuerySucceeded: false,
                targetIntegrityRid: 0,
                targetHasUiAccess: false);
        }

        try
        {
            bool tokenOk = TryGetProcessSecurityInfo(hProc, out uint targetRid, out bool targetUiAccess);
            return EvaluateProcessAccess(
                _currentIntegrityRid,
                _currentHasUiAccess,
                openProcessSucceeded: true,
                openProcessError: 0,
                tokenOk,
                targetRid,
                targetUiAccess);
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    internal static bool EvaluateProcessAccess(
        uint currentIntegrityRid,
        bool currentHasUiAccess,
        bool openProcessSucceeded,
        int openProcessError,
        bool tokenQuerySucceeded,
        uint targetIntegrityRid,
        bool targetHasUiAccess)
    {
        if (!openProcessSucceeded)
            return openProcessError == ErrorInvalidParameter;

        if (!tokenQuerySucceeded)
            return false;

        if (targetHasUiAccess && !currentHasUiAccess)
            return false;

        return targetIntegrityRid <= currentIntegrityRid;
    }

    private static bool TryGetProcessSecurityInfo(IntPtr processHandle, out uint rid, out bool hasUiAccess)
    {
        rid = NativeMethods.SECURITY_MANDATORY_MEDIUM_RID;
        hasUiAccess = false;

        if (!NativeMethods.OpenProcessToken(processHandle, NativeMethods.TOKEN_QUERY, out IntPtr hToken))
            return false;

        try
        {
            ulong* buffer = stackalloc ulong[16];
            if (!NativeMethods.GetTokenInformation(hToken, NativeMethods.TokenIntegrityLevel, buffer, 128, out uint len) ||
                len < (uint)sizeof(NativeMethods.TOKEN_MANDATORY_LABEL))
            {
                return false;
            }

            var label = (NativeMethods.TOKEN_MANDATORY_LABEL*)buffer;
            if (label->Label.Sid == IntPtr.Zero)
                return false;

            byte* countPtr = NativeMethods.GetSidSubAuthorityCount(label->Label.Sid);
            if (countPtr == null || *countPtr == 0 || *countPtr > 15)
                return false;

            uint* ridPtr = NativeMethods.GetSidSubAuthority(label->Label.Sid, (uint)(*countPtr - 1));
            if (ridPtr == null)
                return false;

            uint extractedRid = *ridPtr;
            uint* uiAccessPtr = stackalloc uint[1];
            *uiAccessPtr = 0;
            if (!NativeMethods.GetTokenInformation(hToken, NativeMethods.TokenUIAccess, uiAccessPtr, sizeof(uint), out uint uiAccessLen) ||
                uiAccessLen < sizeof(uint))
            {
                return false;
            }

            rid = extractedRid;
            hasUiAccess = *uiAccessPtr != 0;
            return true;
        }
        finally
        {
            NativeMethods.CloseHandle(hToken);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;

        InputObserved = null;
        _hookReadyEvent.Wait(500);
        uint threadId = Volatile.Read(ref _hookThreadId);
        if (threadId != 0)
        {
            NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (_hookThread is { IsAlive: true })
            _hookThread.Join(1000);

        // Fallback unhook if the hook thread did not exit within timeout
        IntPtr remainingHandle = Interlocked.Exchange(ref _hookHandle, IntPtr.Zero);
        if (remainingHandle != IntPtr.Zero)
            NativeMethods.UnhookWindowsHookEx(remainingHandle);

        _smoothWorker.Dispose();
        if (_hookThread is null || !_hookThread.IsAlive)
            _hookReadyEvent.Dispose();
    }
}
