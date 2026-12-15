using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ScrollAccel.Models;

namespace ScrollAccel.Services;

public sealed unsafe class MouseHookService : IDisposable
{
    private const int ErrorAccessDenied = 5;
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
    private readonly SmoothScrollWorker _smoothWorker = new();
    private readonly NativeMethods.LowLevelMouseProc _hookProc;
    private readonly ManualResetEventSlim _hookReadyEvent = new(false);
    private readonly Thread _hookThread;
    private readonly PidAccessCacheEntry[] _pidAccessCache = new PidAccessCacheEntry[PidCacheCapacity];
    private readonly long _frequency = Stopwatch.Frequency;
    private readonly uint _currentPid = (uint)Environment.ProcessId;
    private readonly uint _currentIntegrityRid;

    private IntPtr _hookHandle;
    private uint _hookThreadId;
    private AppSettings _settings;
    private int _desiredEnabled;
    private int _systemWheelScrollLines = 3;
    private int _engineResetPending;
    private int _pidCacheNextIndex;
    private IntPtr _cachedTargetHwnd;
    private long _cachedTargetTicks;
    private bool _cachedTargetAccessible = true;
    private int _disposedFlag;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public bool IsHookActive => Volatile.Read(ref _hookHandle) != IntPtr.Zero;

    public event Action<string>? InputObserved;

    public MouseHookService(AppSettings initialSettings, DeviceClassifier deviceClassifier)
    {
        _settings = initialSettings.Clone();
        _desiredEnabled = _settings.Enabled ? 1 : 0;
        _deviceClassifier = deviceClassifier;
        _deviceClassifier.SetActive(_settings.Enabled);
        _hookProc = HookCallback;
        _currentIntegrityRid = TryGetProcessIntegrityRid(NativeMethods.GetCurrentProcess(), out uint selfRid, out _)
            ? selfRid
            : NativeMethods.SECURITY_MANDATORY_MEDIUM_RID;

        RefreshSystemWheelScrollLines();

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
        bool wasEnabled = Volatile.Read(ref _desiredEnabled) != 0;
        Volatile.Write(ref _settings, newSettings.Clone());
        Volatile.Write(ref _desiredEnabled, newSettings.Enabled ? 1 : 0);
        _deviceClassifier.SetActive(newSettings.Enabled);

        if (!newSettings.Enabled)
        {
            Volatile.Write(ref _engineResetPending, 1);
            _smoothWorker.CancelPending();
        }
        else if (!wasEnabled)
        {
            Volatile.Write(ref _engineResetPending, 1);
        }

        if (wasEnabled != newSettings.Enabled)
        {
            uint threadId = Volatile.Read(ref _hookThreadId);
            if (threadId != 0)
                NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_APP_SYNC_STATE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void RefreshSystemWheelScrollLines()
    {
        if (NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETWHEELSCROLLLINES, 0, out uint lines, 0) && lines is > 0 and <= 50)
            Volatile.Write(ref _systemWheelScrollLines, (int)lines);
        else
            Volatile.Write(ref _systemWheelScrollLines, 3);
    }

    private void HookLoop()
    {
        try
        {
            Volatile.Write(ref _hookThreadId, NativeMethods.GetCurrentThreadId());

            // Ensure a Win32 message queue exists on this thread before installing WH_MOUSE_LL
            NativeMethods.PeekMessageW(out _, IntPtr.Zero, 0, 0, NativeMethods.PM_NOREMOVE);
            if (Volatile.Read(ref _desiredEnabled) != 0)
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
        IntPtr hMod = NativeMethods.GetModuleHandleW(null);
        IntPtr handle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _hookProc, hMod, 0);
        if (handle == IntPtr.Zero)
        {
            // Retry with IntPtr.Zero module handle as fallback
            handle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _hookProc, IntPtr.Zero, 0);
        }
        Volatile.Write(ref _hookHandle, handle);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        IntPtr hookHandle = Volatile.Read(ref _hookHandle);
        if (IsDisposed || nCode < 0 || wParam != NativeMethods.WM_MOUSEWHEEL)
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

            AppSettings settings = Volatile.Read(ref _settings);
            if (!settings.Enabled)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            short wheelDelta = unchecked((short)(hookData->MouseData >> 16));
            if (wheelDelta == 0)
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

            long now = Stopwatch.GetTimestamp();

            // UIPI blocks non-elevated SendInput to elevated windows; pass through instead of swallowing input
            if (!CanSendInputToCursorTarget(hookData->Pt, now))
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);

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
                if (InputObserved is { } ignoredHandler)
                {
                    double rawLines = (Math.Abs((int)wheelDelta) / (double)AccelerationEngine.StandardWheelDelta) * effectiveSysLines;
                    ignoredHandler(string.Create(CultureInfo.InvariantCulture, $"Trackpad (ignored, {rawLines:0.0} lines)"));
                }
                return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
            }

            if (Interlocked.Exchange(ref _engineResetPending, 0) != 0)
                _accelerationEngine.Reset();

            var result = _accelerationEngine.ProcessWheelTick(wheelDelta, now, _frequency, settings, effectiveSysLines);

            _smoothWorker.Submit(
                result.TargetDelta,
                settings.EnableSmoothMomentum,
                settings.GlideDurationMs,
                result.SpeedClicksPerSec);

            if (InputObserved is { } observedHandler)
            {
                string label = isTrackpad
                    ? string.Create(CultureInfo.InvariantCulture, $"Trackpad ({result.Multiplier:0.0}x, {result.LinesScrolled:0.0} lines)")
                    : string.Create(CultureInfo.InvariantCulture, $"External mouse ({result.Multiplier:0.0}x, {result.LinesScrolled:0.0} lines)");
                observedHandler(label);
            }

            // Consume raw wheel event; SmoothScrollWorker emits accelerated delta(s)
            return (IntPtr)1;
        }
        catch
        {
            return NativeMethods.CallNextHookEx(hookHandle, nCode, wParam, lParam);
        }
    }

    private bool CanSendInputToCursorTarget(NativeMethods.POINT pt, long now)
    {
        IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
        if (hwnd == IntPtr.Zero)
            return true;

        if (hwnd == _cachedTargetHwnd &&
            (now - _cachedTargetTicks) * 1000.0 / _frequency < TargetAccessCacheMs)
        {
            return _cachedTargetAccessible;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint targetPid);
        bool accessible;
        if (targetPid == 0 || targetPid == _currentPid)
        {
            accessible = true;
        }
        else if (!TryGetCachedPidAccess(targetPid, now, out accessible))
        {
            accessible = IsProcessAccessibleToCurrentProcess(targetPid);
            StorePidAccessCache(targetPid, now, accessible);
        }

        _cachedTargetHwnd = hwnd;
        _cachedTargetTicks = now;
        _cachedTargetAccessible = accessible;
        return accessible;
    }

    private bool TryGetCachedPidAccess(uint targetPid, long now, out bool accessible)
    {
        for (int i = 0; i < _pidAccessCache.Length; i++)
        {
            ref readonly var entry = ref _pidAccessCache[i];
            if (entry.Pid == targetPid &&
                (now - entry.Ticks) * 1000.0 / _frequency < PidAccessCacheMs)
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
        for (int i = 0; i < _pidAccessCache.Length; i++)
        {
            if (_pidAccessCache[i].Pid == targetPid)
            {
                _pidAccessCache[i].Ticks = now;
                _pidAccessCache[i].Accessible = accessible;
                return;
            }
        }

        int slot = _pidCacheNextIndex;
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
            return Marshal.GetLastWin32Error() != ErrorAccessDenied;

        try
        {
            if (TryGetProcessIntegrityRid(hProc, out uint targetRid, out int win32Error))
                return targetRid <= _currentIntegrityRid;

            return win32Error != ErrorAccessDenied;
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    private static bool TryGetProcessIntegrityRid(IntPtr processHandle, out uint rid, out int win32Error)
    {
        rid = NativeMethods.SECURITY_MANDATORY_MEDIUM_RID;
        win32Error = 0;

        if (!NativeMethods.OpenProcessToken(processHandle, NativeMethods.TOKEN_QUERY, out IntPtr hToken))
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            byte* buffer = stackalloc byte[128];
            if (!NativeMethods.GetTokenInformation(hToken, NativeMethods.TokenIntegrityLevel, buffer, 128, out uint len) ||
                len < (uint)sizeof(NativeMethods.TOKEN_MANDATORY_LABEL))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            var label = (NativeMethods.TOKEN_MANDATORY_LABEL*)buffer;
            if (label->Label.Sid == IntPtr.Zero)
                return false;

            byte* countPtr = NativeMethods.GetSidSubAuthorityCount(label->Label.Sid);
            if (countPtr == null || *countPtr == 0)
                return false;

            uint* ridPtr = NativeMethods.GetSidSubAuthority(label->Label.Sid, (uint)(*countPtr - 1));
            if (ridPtr == null)
                return false;

            rid = *ridPtr;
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

        _hookReadyEvent.Wait(500);
        uint threadId = Volatile.Read(ref _hookThreadId);
        if (threadId != 0)
        {
            NativeMethods.PostThreadMessageW(threadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }

        if (_hookThread.IsAlive)
            _hookThread.Join(1000);

        // Fallback unhook if the hook thread did not exit within timeout
        IntPtr remainingHandle = Interlocked.Exchange(ref _hookHandle, IntPtr.Zero);
        if (remainingHandle != IntPtr.Zero)
            NativeMethods.UnhookWindowsHookEx(remainingHandle);

        _smoothWorker.Dispose();
        if (!_hookThread.IsAlive)
            _hookReadyEvent.Dispose();
    }
}
