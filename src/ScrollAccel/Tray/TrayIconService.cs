using System.Diagnostics;
using System.Windows.Interop;
using System.Windows.Threading;
using ScrollAccel.Models;
using ScrollAccel.Services;

namespace ScrollAccel.Tray;

internal sealed class ToggleSettingEventArgs(Action<AppSettings> mutator) : EventArgs
{
    public Action<AppSettings> Mutator { get; } = mutator;
}

internal sealed unsafe class TrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const int WsExToolWindow = 0x00000080;
    private const long MenuOpenDebounceMs = 80;
    private const uint MinValidDpi = 48;
    private const uint MaxValidDpi = 960;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private readonly long _frequency = Stopwatch.Frequency;

    private readonly AppSettings _state;
    private IntPtr _enabledIcon;
    private IntPtr _disabledIcon;
    private uint _iconDpi;
    private TrayContextMenuWindow? _activeMenu;
    private long _lastMenuRequestTicks;
    private bool _isDarkTheme;
    private bool _iconAdded;
    private int _leftClickPending;
    private int _disposedFlag;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public event EventHandler? OpenSettingsRequested;
    public event EventHandler<ToggleSettingEventArgs>? ToggleSettingRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService(AppSettings initialSettings)
    {
        ArgumentNullException.ThrowIfNull(initialSettings);

        _state = initialSettings.Clone();
        _isDarkTheme = ThemeManager.ResolveIsDark(initialSettings.Theme);
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

        try
        {
            var parameters = new HwndSourceParameters("ScrollAccel.TrayWindow")
            {
                WindowStyle = 0,
                ExtendedWindowStyle = WsExToolWindow,
                Width = 0,
                Height = 0
            };
            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);

            _iconDpi = NativeMethods.GetDpiForWindow(_hwndSource.Handle);
            _enabledIcon = AppIconHelper.CreateSmallTrayIcon(enabled: true, _iconDpi);
            _disabledIcon = AppIconHelper.CreateSmallTrayIcon(enabled: false, _iconDpi);

            AddOrUpdateNotifyIcon(isModify: false);
        }
        catch
        {
            if (_hwndSource is not null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource.Dispose();
            }
            if (_enabledIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_enabledIcon);
            if (_disabledIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_disabledIcon);
            throw;
        }
    }

    public void UpdateState(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (IsDisposed) return;

        bool enabledChanged = _state.Enabled != settings.Enabled;
        settings.CopyTo(_state);
        _isDarkTheme = ThemeManager.ResolveIsDark(settings.Theme);

        if (!_iconAdded || enabledChanged)
            AddOrUpdateNotifyIcon(isModify: _iconAdded);
    }

    public void RefreshDpi()
    {
        if (IsDisposed)
            return;

        uint currentDpi = NativeMethods.GetDpiForWindow(_hwndSource.Handle);
        if (currentDpi is >= MinValidDpi and <= MaxValidDpi && currentDpi != _iconDpi)
            RefreshTrayIconsForDpi(currentDpi);
    }

    internal IntPtr InvokeWndProcForTest(int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        WndProc(_hwndSource.Handle, msg, wParam, lParam, ref handled);

    internal uint CurrentIconDpi => _iconDpi;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (IsDisposed)
            return IntPtr.Zero;

        if (msg == NativeMethods.WM_TRAYICON)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg == NativeMethods.WM_LBUTTONUP)
            {
                if (Interlocked.Exchange(ref _leftClickPending, 1) == 0)
                {
                    var op = _hwndSource.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                    {
                        Volatile.Write(ref _leftClickPending, 0);
                        if (IsDisposed) return;
                        CloseActiveMenu();
                        OpenSettingsRequested?.Invoke(this, EventArgs.Empty);
                    });
                    if (op.Status == DispatcherOperationStatus.Aborted)
                        Volatile.Write(ref _leftClickPending, 0);
                }
                handled = true;
            }
            else if (mouseMsg is NativeMethods.WM_RBUTTONUP or NativeMethods.WM_CONTEXTMENU)
            {
                long now = Stopwatch.GetTimestamp();
                if (_lastMenuRequestTicks == 0 ||
                    (now - _lastMenuRequestTicks) * 1000.0 / _frequency >= MenuOpenDebounceMs)
                {
                    _lastMenuRequestTicks = now;
                    _hwndSource.Dispatcher.BeginInvoke(DispatcherPriority.Input, ShowContextMenu);
                }
                handled = true;
            }
        }
        else if (msg == NativeMethods.WM_DPICHANGED)
        {
            uint newDpi = (uint)(wParam.ToInt64() & 0xFFFF);
            if (newDpi is >= MinValidDpi and <= MaxValidDpi && newDpi != _iconDpi)
                RefreshTrayIconsForDpi(newDpi);
        }
        else if (msg == NativeMethods.WM_DISPLAYCHANGE)
        {
            RefreshDpi();
        }
        else if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _iconAdded = false;
            AddOrUpdateNotifyIcon(isModify: false);
        }

        return IntPtr.Zero;
    }

    private void RefreshTrayIconsForDpi(uint newDpi)
    {
        if (IsDisposed)
            return;

        IntPtr newEnabled = AppIconHelper.CreateSmallTrayIcon(enabled: true, newDpi);
        IntPtr newDisabled = AppIconHelper.CreateSmallTrayIcon(enabled: false, newDpi);

        IntPtr oldEnabled = _enabledIcon;
        IntPtr oldDisabled = _disabledIcon;

        if (newEnabled != IntPtr.Zero)
            _enabledIcon = newEnabled;
        if (newDisabled != IntPtr.Zero)
            _disabledIcon = newDisabled;
        if (newEnabled != IntPtr.Zero || newDisabled != IntPtr.Zero)
            _iconDpi = newDpi;

        AddOrUpdateNotifyIcon(isModify: _iconAdded);

        if (newEnabled != IntPtr.Zero && oldEnabled != IntPtr.Zero && oldEnabled != newEnabled)
            NativeMethods.DestroyIcon(oldEnabled);
        if (newDisabled != IntPtr.Zero && oldDisabled != IntPtr.Zero && oldDisabled != newDisabled)
            NativeMethods.DestroyIcon(oldDisabled);
    }

    private void AddOrUpdateNotifyIcon(bool isModify)
    {
        IntPtr icon = _state.Enabled
            ? _enabledIcon
            : (_disabledIcon != IntPtr.Zero ? _disabledIcon : _enabledIcon);

        uint flags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_TIP;
        if (icon != IntPtr.Zero)
            flags |= NativeMethods.NIF_ICON;

        var data = new NativeMethods.NOTIFYICONDATAW
        {
            CbSize = (uint)sizeof(NativeMethods.NOTIFYICONDATAW),
            HWnd = _hwndSource.Handle,
            UID = TrayIconId,
            UFlags = flags,
            UCallbackMessage = NativeMethods.WM_TRAYICON,
            HIcon = icon
        };

        string tip = _state.Enabled ? "ScrollAccel" : "ScrollAccel (Disabled)";
        int len = Math.Min(tip.Length, 127);
        for (int i = 0; i < len; i++)
            data.SzTip[i] = tip[i];
        data.SzTip[len] = '\0';

        bool ok = NativeMethods.Shell_NotifyIconW(isModify ? NativeMethods.NIM_MODIFY : NativeMethods.NIM_ADD, ref data);
        if (!ok && isModify)
        {
            _iconAdded = false;
            ok = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
        }
        if (ok)
            _iconAdded = true;
    }

    private void ShowContextMenu()
    {
        if (IsDisposed)
            return;

        CloseActiveMenu();

        TrayMenuEntry[] entries = BuildContextMenuEntries();

        var menu = new TrayContextMenuWindow(entries, _isDarkTheme);
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeMenu, menu))
                _activeMenu = null;
        };
        _activeMenu = menu;
        menu.ShowAtCursor();
    }

    internal TrayMenuEntry[] BuildContextMenuEntries()
    {
        var themeSubmenu = new TrayMenuEntry[]
        {
            new()
            {
                Text = "System",
                IsChecked = _state.Theme == AppThemeMode.System,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.Theme = AppThemeMode.System))
            },
            new()
            {
                Text = "Dark",
                IsChecked = _state.Theme == AppThemeMode.Dark,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.Theme = AppThemeMode.Dark))
            },
            new()
            {
                Text = "Light",
                IsChecked = _state.Theme == AppThemeMode.Light,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.Theme = AppThemeMode.Light))
            }
        };

        return
        [
            new()
            {
                Text = "Settings...",
                IsBold = true,
                OnClick = () => OpenSettingsRequested?.Invoke(this, EventArgs.Empty)
            },
            new() { IsSeparator = true },
            new()
            {
                Text = "Enabled",
                IsChecked = _state.Enabled,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.Enabled = !s.Enabled))
            },
            new()
            {
                Text = "Smooth scroll momentum",
                IsChecked = _state.EnableSmoothMomentum,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.EnableSmoothMomentum = !s.EnableSmoothMomentum))
            },
            new()
            {
                Text = "Invert scroll direction",
                IsChecked = _state.InvertScroll,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.InvertScroll = !s.InvertScroll))
            },
            new()
            {
                Text = "Launch at Windows startup",
                IsChecked = _state.LaunchAtStartup,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.LaunchAtStartup = !s.LaunchAtStartup))
            },
            new()
            {
                Text = "Hide in tray overflow",
                IsChecked = _state.HideIconInTrayOverflow,
                OnClick = () => ToggleSettingRequested?.Invoke(this, new ToggleSettingEventArgs(s => s.HideIconInTrayOverflow = !s.HideIconInTrayOverflow))
            },
            new() { IsSeparator = true },
            new()
            {
                Text = "Theme",
                SubmenuItems = themeSubmenu
            },
            new() { IsSeparator = true },
            new()
            {
                Text = "Exit ScrollAccel",
                OnClick = () => ExitRequested?.Invoke(this, EventArgs.Empty)
            }
        ];
    }

    private void CloseActiveMenu()
    {
        if (_activeMenu is null)
            return;

        var existing = _activeMenu;
        _activeMenu = null;
        existing.CloseMenuTree();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;

        OpenSettingsRequested = null;
        ToggleSettingRequested = null;
        ExitRequested = null;

        CloseActiveMenu();

        if (_iconAdded)
        {
            var data = new NativeMethods.NOTIFYICONDATAW
            {
                CbSize = (uint)sizeof(NativeMethods.NOTIFYICONDATAW),
                HWnd = _hwndSource.Handle,
                UID = TrayIconId
            };
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
            _iconAdded = false;
        }

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();

        if (_enabledIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_enabledIcon);
            _enabledIcon = IntPtr.Zero;
        }
        if (_disabledIcon != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_disabledIcon);
            _disabledIcon = IntPtr.Zero;
        }
    }
}
