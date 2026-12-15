using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using ScrollAccel.Models;
using ScrollAccel.Services;
using ScrollAccel.Tray;

namespace ScrollAccel;

internal sealed partial class App : Application, IDisposable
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
        if (!TryAcquireSingleInstanceSyncObjects(
                InstanceMutexName,
                ActivateEventName,
                out _instanceMutex,
                out _activateEvent,
                out createdNew))
        {
            // Another instance in a higher-privileged context owns or conflicted on the kernel object; exit cleanly
            Shutdown(0);
            return;
        }
        _ownsMutex = createdNew;

        bool startInTray = IsTrayStartupArgument(e.Args);

        if (!createdNew)
        {
            if (!startInTray)
                _activateEvent?.Set();
            ReleaseInstanceSyncObjects();
            Shutdown(0);
            return;
        }

        try
        {
            _activateWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent!,
                static (state, _) =>
                {
                    if (state is not App app || app._exiting)
                        return;

                    long now = Stopwatch.GetTimestamp();
                    long prev = Volatile.Read(ref app._lastActivateSignalTicks);
                    if (prev != 0 && (ulong)(now - prev) < (ulong)app._activateDebounceTicks)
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

            _deviceClassifier = new DeviceClassifier(
                startRawInputListener: true,
                startActive: MouseHookService.ShouldTrackRawInput(_currentSettings));
            _mouseHook = new MouseHookService(_currentSettings, _deviceClassifier);

            _trayService = new TrayIconService(_currentSettings);
            _trayService.OpenSettingsRequested += (_, _) => ShowSettingsWindow();
            _trayService.ToggleSettingRequested += (_, args) => OnQuickToggleSetting(args.Mutator);
            _trayService.ExitRequested += (_, _) => Shutdown(0);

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
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SessionEnding += OnSessionEnding;

            if (!startInTray)
            {
                ShowSettingsWindow();
            }
        }
        catch
        {
            CleanupResources();
            throw;
        }
    }

    internal static bool IsTrayStartupArgument(string[]? args) =>
        args is not null && args.Any(arg =>
            string.Equals(arg, "--tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "-tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

    internal static bool TryAcquireSingleInstanceSyncObjects(
        string mutexName,
        string eventName,
        out Mutex? mutex,
        out EventWaitHandle? activateEvent,
        out bool createdNew)
    {
        mutex = null;
        activateEvent = null;
        createdNew = false;

        try
        {
            SecurityIdentifier? currentUser = null;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                currentUser = identity.User;
            }
            catch (SecurityException)
            {
                // Fall back to default OS object security if token user query is restricted
            }

            if (currentUser is not null)
            {
                var eventSecurity = new EventWaitHandleSecurity();
                eventSecurity.AddAccessRule(new EventWaitHandleAccessRule(
                    currentUser,
                    EventWaitHandleRights.FullControl,
                    AccessControlType.Allow));

                var mutexSecurity = new MutexSecurity();
                mutexSecurity.AddAccessRule(new MutexAccessRule(
                    currentUser,
                    MutexRights.FullControl,
                    AccessControlType.Allow));

                // Create/open the activation event before acquiring the mutex so the primary instance
                // always holds a valid handle before any secondary instance can observe !createdNew.
                activateEvent = EventWaitHandleAcl.Create(
                    initialState: false,
                    EventResetMode.AutoReset,
                    eventName,
                    out _,
                    eventSecurity);
                mutex = MutexAcl.Create(initiallyOwned: true, mutexName, out createdNew, mutexSecurity);
            }
            else
            {
                activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, eventName);
                mutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException or SecurityException)
        {
            activateEvent?.Dispose();
            activateEvent = null;
            mutex?.Dispose();
            mutex = null;
            createdNew = false;
            return false;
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
        window.Closed += (_, _) =>
        {
            if (_mouseHook is not null)
                _mouseHook.InputObserved -= OnInputObserved;
            Volatile.Write(ref _settingsWindow, null);
        };
        Volatile.Write(ref _settingsWindow, window);
        if (_mouseHook is not null)
            _mouseHook.InputObserved += OnInputObserved;

        try
        {
            window.Show();
            window.Activate();
        }
        catch
        {
            if (_mouseHook is not null)
                _mouseHook.InputObserved -= OnInputObserved;
            Volatile.Write(ref _settingsWindow, null);
            throw;
        }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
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

    private void OnInputObserved(object? sender, ScrollInputObservationEventArgs e)
    {
        if (_exiting)
            return;
        Volatile.Read(ref _settingsWindow)?.UpdateLastInput(e.Observation);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (_exiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_exiting) return;
            _trayService?.RefreshDpi();
        });
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        CleanupResources();
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_exiting || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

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
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SessionEnding -= OnSessionEnding;

        if (_activateWaitRegistration is not null)
        {
            ManualResetEvent? waitUnregistered = new(false);
            try
            {
                if (!_activateWaitRegistration.Unregister(waitUnregistered) || waitUnregistered.WaitOne(250))
                    waitUnregistered.Dispose();
                waitUnregistered = null;
            }
            finally
            {
                waitUnregistered?.Dispose();
            }
            _activateWaitRegistration = null;
        }

        // Tear down tray icon, mouse hook, and raw input before releasing the single-instance mutex
        // so a restarted instance cannot overlap hooks, Raw Input registration, or tray icons.
        var tray = _trayService;
        _trayService = null;
        if (tray is not null)
        {
            if (Dispatcher.CheckAccess())
            {
                tray.Dispose();
            }
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                try
                {
                    Dispatcher.Invoke(tray.Dispose);
                }
                catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException or InvalidOperationException)
                {
                    tray.DisposeNativeHandlesFallback();
                }
            }
            else
            {
                tray.DisposeNativeHandlesFallback();
            }
        }

        _mouseHook?.Dispose();
        _mouseHook = null;
        _deviceClassifier?.Dispose();
        _deviceClassifier = null;

        ReleaseInstanceSyncObjects();
    }

    private void ReleaseInstanceSyncObjects()
    {
        ReleaseSyncObjects(ref _instanceMutex, ref _ownsMutex, ref _activateEvent);
    }

    internal static void ReleaseSyncObjects(ref Mutex? mutex, ref bool ownsMutex, ref EventWaitHandle? activateEvent)
    {
        if (ownsMutex && mutex is not null)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (Exception ex) when (ex is ApplicationException or ObjectDisposedException)
            {
                // Ignore if mutex was already released or disposed
            }
            ownsMutex = false;
        }

        mutex?.Dispose();
        mutex = null;

        activateEvent?.Dispose();
        activateEvent = null;
    }
}
