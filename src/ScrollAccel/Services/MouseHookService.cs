using System.Diagnostics;
using ScrollAccel.Models;

namespace ScrollAccel.Services;

public sealed unsafe class MouseHookService : IDisposable
{
    private readonly DeviceClassifier _deviceClassifier;
    private readonly AccelerationEngine _accelerationEngine = new();
    private readonly SmoothScrollWorker _smoothWorker = new();
    private readonly NativeMethods.LowLevelMouseProc _hookProc;
    private readonly long _frequency = Stopwatch.Frequency;

    private IntPtr _hookHandle;
    private AppSettings _settings;
    private int _systemWheelScrollLines = 3;
    private long _lastUiNotifyTicks;
    private bool _disposed;

    public bool IsHookActive => _hookHandle != IntPtr.Zero;

    public event Action<string>? InputObserved;

    public MouseHookService(AppSettings initialSettings, DeviceClassifier deviceClassifier)
    {
        _settings = initialSettings.Clone();
        _deviceClassifier = deviceClassifier;
        _hookProc = HookCallback;

        RefreshSystemWheelScrollLines();
        InstallHook();
    }

    public void UpdateSettings(AppSettings newSettings)
    {
        Volatile.Write(ref _settings, newSettings.Clone());
        if (!newSettings.Enabled)
        {
            _accelerationEngine.Reset();
            _smoothWorker.CancelPending();
        }
    }

    public void RefreshSystemWheelScrollLines()
    {
        if (NativeMethods.SystemParametersInfoW(NativeMethods.SPI_GETWHEELSCROLLLINES, 0, out uint lines, 0) && lines is > 0 and <= 50)
            Volatile.Write(ref _systemWheelScrollLines, (int)lines);
        else
            Volatile.Write(ref _systemWheelScrollLines, 3);
    }

    private void InstallHook()
    {
        using var module = Process.GetCurrentProcess().MainModule;
        IntPtr hMod = NativeMethods.GetModuleHandleW(module?.ModuleName);
        _hookHandle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _hookProc, hMod, 0);
        if (_hookHandle == IntPtr.Zero)
        {
            // Retry with IntPtr.Zero module handle as fallback
            _hookHandle = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _hookProc, IntPtr.Zero, 0);
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || wParam != NativeMethods.WM_MOUSEWHEEL)
            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        var hookData = (NativeMethods.MSLLHOOKSTRUCT*)lParam;

        // Ignore our own injected scroll events
        if (hookData->DwExtraInfo == NativeMethods.InjectedEventTag)
            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        // Pass through events injected by other tools or Windows touch/PTP synthesis
        if ((hookData->Flags & (NativeMethods.LLMHF_INJECTED | NativeMethods.LLMHF_LOWER_IL_INJECTED)) != 0)
            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        AppSettings settings = Volatile.Read(ref _settings);
        if (!settings.Enabled)
            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        short wheelDelta = unchecked((short)(hookData->MouseData >> 16));
        if (wheelDelta == 0)
            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        bool isTrackpad = settings.TestInputMode switch
        {
            TestInputMode.ForceTrackpad => true,
            TestInputMode.ForceExternalMouse => false,
            _ => _deviceClassifier.IsLikelyTrackpadWheelEvent(wheelDelta)
        };

        if (isTrackpad && settings.IgnoreTrackpads)
        {
            if (CanNotifyUiNow())
                InputObserved?.Invoke("Trackpad (ignored)");
            return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        long now = Stopwatch.GetTimestamp();
        int sysLines = Volatile.Read(ref _systemWheelScrollLines);
        var result = _accelerationEngine.ProcessWheelTick(wheelDelta, now, _frequency, settings, sysLines);

        _smoothWorker.Submit(result.TargetDelta, settings.EnableSmoothMomentum, settings.GlideDurationMs);

        if (CanNotifyUiNow())
        {
            string label = isTrackpad
                ? $"Trackpad ({result.Multiplier:0.0}x)"
                : $"External mouse ({result.Multiplier:0.0}x)";
            InputObserved?.Invoke(label);
        }

        // Consume raw wheel event; SmoothScrollWorker emits accelerated delta(s)
        return (IntPtr)1;
    }

    private bool CanNotifyUiNow()
    {
        if (InputObserved is null)
            return false;

        long now = Stopwatch.GetTimestamp();
        long prev = Volatile.Read(ref _lastUiNotifyTicks);
        if ((now - prev) * 1000.0 / _frequency < 50.0)
            return false;

        Volatile.Write(ref _lastUiNotifyTicks, now);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hookHandle != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }

        _smoothWorker.Dispose();
    }
}
