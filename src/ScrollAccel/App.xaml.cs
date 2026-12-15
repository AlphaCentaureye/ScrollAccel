using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using ScrollAccel.Models;
using ScrollAccel.Services;
using ScrollAccel.Tray;

namespace ScrollAccel;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\ScrollAccel.SingleInstance.Mutex";
    private const string ActivateEventName = @"Local\ScrollAccel.ShowSettings.Event";

    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitRegistration;
    private volatile bool _exiting;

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
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool createdNew);
        _ownsMutex = createdNew;
        _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, ActivateEventName);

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
                if (state is App app && !app._exiting)
                    app.Dispatcher.BeginInvoke(app.ShowSettingsWindow);
            },
            this,
            Timeout.Infinite,
            executeOnlyOnce: false);

        bool settingsFileExists = File.Exists(SettingsStore.DefaultFilePath);
        _currentSettings = SettingsStore.Load();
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
                if (_exiting) return;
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

        if (_settingsWindow is not null)
        {
            if (!_settingsWindow.IsVisible)
                _settingsWindow.Show();
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new MainWindow(_currentSettings, ApplySettings);
        if (_mouseHook is not null)
            _mouseHook.InputObserved += OnInputObserved;

        _settingsWindow.Closed += (_, _) =>
        {
            if (_mouseHook is not null)
                _mouseHook.InputObserved -= OnInputObserved;
            _settingsWindow = null;
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void OnQuickToggleSetting(Action<AppSettings> mutator)
    {
        var updated = _currentSettings.Clone();
        mutator(updated);
        ApplySettings(updated);
        _settingsWindow?.SyncAppliedSettings(updated);
    }

    private void ApplySettings(AppSettings updated)
    {
        updated.Normalize();
        updated.CopyTo(_currentSettings);

        try
        {
            SettingsStore.Save(_currentSettings);
        }
        catch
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

    private void OnInputObserved(string status)
    {
        _settingsWindow?.UpdateLastInput(status);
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
        _exiting = true;
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;

        if (_activateWaitRegistration is not null)
        {
            using var waitUnregistered = new ManualResetEvent(false);
            if (_activateWaitRegistration.Unregister(waitUnregistered))
                waitUnregistered.WaitOne(250);
            _activateWaitRegistration = null;
        }

        _activateEvent?.Dispose();
        if (_ownsMutex && _instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
        }
        _instanceMutex?.Dispose();

        _trayService?.Dispose();
        _mouseHook?.Dispose();
        _deviceClassifier?.Dispose();

        base.OnExit(e);
    }
}
