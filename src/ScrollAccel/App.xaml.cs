using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using ScrollAccel.Models;
using ScrollAccel.Services;
using ScrollAccel.Tray;

namespace ScrollAccel;

public sealed partial class App : Application, IDisposable
{
    private const string InstanceMutexName = @"Local\ScrollAccel.SingleInstance.Mutex";
    private const string ActivateEventName = @"Local\ScrollAccel.ShowSettings.Event";
    private const long ActivateDebounceMs = 150;

    private readonly long _activateDebounceTicks = Stopwatch.Frequency * ActivateDebounceMs / 1000;
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitRegistration;
    private long _lastActivateSignalTicks;
    private volatile bool _exiting;
    private int _disposedFlag;

    private AppSettings _currentSettings = AppSettings.CreateDefaults();
    private DeviceClassifier? _deviceClassifier;
    private MouseHookService? _mouseHook;
    private TrayIconService? _trayService;
    private MainWindow? _settingsWindow;
    private bool _hasAppliedRegistrySettings;
    private bool _lastAppliedStartup;
    private bool _lastAppliedHideOverflow;

    protected override void OnStartup(StartupEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnStartup(e);

        bool createdNew;
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out createdNew);
            _ownsMutex = createdNew;
            _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, ActivateEventName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            ReleaseInstanceSyncObjects();
            // Another instance in a higher-privileged context owns or conflicted on the kernel object; exit cleanly
            Shutdown(0);
            return;
        }

        bool startInTray = e.Args.Any(arg =>
            string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "-tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

        if (!createdNew)
        {
            if (!startInTray)
                _activateEvent.Set();
            Shutdown(0);
            return;
        }

        _activateWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            static (state, _) =>
            {
                if (state is not App app || app._exiting)
                    return;

                long now = Stopwatch.GetTimestamp();
                long prev = Volatile.Read(ref app._lastActivateSignalTicks);
                if (prev != 0 && (now - prev) < app._activateDebounceTicks)
                    return;

                if (Interlocked.CompareExchange(ref app._lastActivateSignalTicks, now, prev) == prev)
                    app.Dispatcher.BeginInvoke(app.ShowSettingsWindow);
            },
            this,
            Timeout.Infinite,
            executeOnlyOnce: false);

        _currentSettings = SettingsStore.Load(SettingsStore.DefaultFilePath, out bool settingsFileExists);
        if (!settingsFileExists)
        {
            _currentSettings.LaunchAtStartup = StartupService.IsLaunchAtStartupEnabled();
        }

        ThemeManager.ApplyWpfTheme(_currentSettings.Theme);

        _deviceClassifier = new DeviceClassifier(startRawInputListener: true, startActive: _currentSettings.Enabled);
        _mouseHook = new MouseHookService(_currentSettings, _deviceClassifier);

        _trayService = new TrayIconService(_currentSettings);
        _trayService.OpenSettingsRequested += ShowSettingsWindow;
        _trayService.ToggleSettingRequested += OnQuickToggleSetting;
        _trayService.ExitRequested += () => Shutdown(0);

        // Apply startup/tray overflow preferences once NotifyIcon registration is created by Shell
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () =>
            {
                if (_exiting || _hasAppliedRegistrySettings) return;
                if (_currentSettings.LaunchAtStartup)
                    StartupService.SetLaunchAtStartup(true);
                StartupService.ApplyTrayOverflowPreference(_currentSettings.HideIconInTrayOverflow);
                _lastAppliedStartup = _currentSettings.LaunchAtStartup;
                _lastAppliedHideOverflow = _currentSettings.HideIconInTrayOverflow;
                _hasAppliedRegistrySettings = true;
            });

        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        if (!startInTray)
        {
            ShowSettingsWindow();
        }
    }

    private void ShowSettingsWindow()
    {
        if (_exiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        MainWindow? existing = Volatile.Read(ref _settingsWindow);
        if (existing is not null)
        {
            if (!existing.IsVisible)
                existing.Show();
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new MainWindow(_currentSettings, ApplySettings);
        Volatile.Write(ref _settingsWindow, window);
        if (_mouseHook is not null)
            _mouseHook.InputObserved += OnInputObserved;

        window.Closed += (_, _) =>
        {
            if (_mouseHook is not null)
                _mouseHook.InputObserved -= OnInputObserved;
            Volatile.Write(ref _settingsWindow, null);
        };
        window.Show();
        window.Activate();
    }

    private void OnQuickToggleSetting(Action<AppSettings> mutator)
    {
        var updated = _currentSettings.Clone();
        mutator(updated);
        ApplySettings(updated);
        Volatile.Read(ref _settingsWindow)?.SyncAppliedSettings(updated);
    }

    private void ApplySettings(AppSettings updated)
    {
        updated.Normalize();
        updated.CopyTo(_currentSettings);

        try
        {
            SettingsStore.Save(_currentSettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Best-effort save shouldn't crash the tray application
        }

        if (!_hasAppliedRegistrySettings || _lastAppliedStartup != _currentSettings.LaunchAtStartup)
        {
            StartupService.SetLaunchAtStartup(_currentSettings.LaunchAtStartup);
            _lastAppliedStartup = _currentSettings.LaunchAtStartup;
        }

        if (!_hasAppliedRegistrySettings || _lastAppliedHideOverflow != _currentSettings.HideIconInTrayOverflow)
        {
            StartupService.ApplyTrayOverflowPreference(_currentSettings.HideIconInTrayOverflow);
            _lastAppliedHideOverflow = _currentSettings.HideIconInTrayOverflow;
        }
        _hasAppliedRegistrySettings = true;

        ThemeManager.ApplyWpfTheme(_currentSettings.Theme);

        _mouseHook?.UpdateSettings(_currentSettings);
        _trayService?.UpdateState(_currentSettings);
    }

    private void OnInputObserved(ScrollInputObservation observation)
    {
        if (_exiting)
            return;
        Volatile.Read(ref _settingsWindow)?.UpdateLastInput(observation);
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Mouse or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_exiting) return;
                _mouseHook?.RefreshSystemWheelScrollLines();
                if (_currentSettings.Theme == AppThemeMode.System)
                {
                    ThemeManager.ApplyWpfTheme(_currentSettings.Theme);
                    _trayService?.UpdateState(_currentSettings);
                }
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupResources();
        base.OnExit(e);
    }

    public void Dispose()
    {
        CleanupResources();
        GC.SuppressFinalize(this);
    }

    private void CleanupResources()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;

        _exiting = true;
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;

        if (_activateWaitRegistration is not null)
        {
            using var waitUnregistered = new ManualResetEvent(false);
            if (_activateWaitRegistration.Unregister(waitUnregistered))
                waitUnregistered.WaitOne(250);
            _activateWaitRegistration = null;
        }

        // Tear down tray icon, mouse hook, and raw input before releasing the single-instance mutex
        // so a restarted instance cannot overlap hooks, Raw Input registration, or tray icons.
        _trayService?.Dispose();
        _trayService = null;
        _mouseHook?.Dispose();
        _mouseHook = null;
        _deviceClassifier?.Dispose();
        _deviceClassifier = null;

        ReleaseInstanceSyncObjects();
    }

    private void ReleaseInstanceSyncObjects()
    {
        _activateEvent?.Dispose();
        _activateEvent = null;

        if (_ownsMutex && _instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (Exception ex) when (ex is ApplicationException or ObjectDisposedException)
            {
                // Ignore if mutex was already released or disposed
            }
            _ownsMutex = false;
        }

        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }
}
