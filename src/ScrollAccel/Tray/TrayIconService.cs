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
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMsg;
    private readonly long _frequency = Stopwatch.Frequency;
    private readonly Action _openSettingsAction;

    private readonly AppSettings _state;
    private IntPtr _enabledIcon;
    private IntPtr _disabledIcon;
    private uint _iconDpi;
    private TrayContextMenuWindow? _activeMenu;
    private long _lastMenuRequestTicks;
    private bool _isDarkTheme;
    private int _iconAddedFlag;
    private int _leftClickPending;
    private int _disposedFlag;
    private int _hwndDisposedFlag;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;
    private bool IsIconAdded => Volatile.Read(ref _iconAddedFlag) != 0;

    public event EventHandler? OpenSettingsRequested;
    public event EventHandler<ToggleSettingEventArgs>? ToggleSettingRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService(AppSettings initialSettings)
    {
        ArgumentNullException.ThrowIfNull(initialSettings);

        _state = initialSettings.Clone();
        _isDarkTheme = ThemeManager.ResolveIsDark(initialSettings.Theme);
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
        _openSettingsAction = OnLeftClickOpenSettings;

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
            _hwnd = _hwndSource.Handle;
            _hwndSource.AddHook(WndProc);

            _iconDpi = NativeMethods.GetDpiForWindow(_hwnd);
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
            DestroyCachedIcons();
            throw;
        }
    }

    public void UpdateState(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (IsDisposed) return;

        bool enabledChanged = _state.Enabled != settings.Enabled;
        bool themeNeedsResolve = _state.Theme != settings.Theme || settings.Theme == AppThemeMode.System;
        settings.CopyTo(_state);
        if (themeNeedsResolve)
            _isDarkTheme = ThemeManager.ResolveIsDark(settings.Theme);

        bool iconAdded = IsIconAdded;
        if (!iconAdded || enabledChanged)
            AddOrUpdateNotifyIcon(isModify: iconAdded);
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
                    var op = _hwndSource.Dispatcher.BeginInvoke(DispatcherPriority.Input, _openSettingsAction);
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
            Volatile.Write(ref _iconAddedFlag, 0);
            AddOrUpdateNotifyIcon(isModify: false);
        }

        return IntPtr.Zero;
    }

    private void OnLeftClickOpenSettings()
    {
        Volatile.Write(ref _leftClickPending, 0);
        if (IsDisposed) return;
        CloseActiveMenu();
        OpenSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshTrayIconsForDpi(uint newDpi)
    {
        if (IsDisposed)
            return;

        IntPtr newEnabled = AppIconHelper.CreateSmallTrayIcon(enabled: true, newDpi);
        IntPtr newDisabled = AppIconHelper.CreateSmallTrayIcon(enabled: false, newDpi);

        if (IsDisposed)
        {
            if (newEnabled != IntPtr.Zero) NativeMethods.DestroyIcon(newEnabled);
            if (newDisabled != IntPtr.Zero) NativeMethods.DestroyIcon(newDisabled);
            return;
        }

        IntPtr oldEnabled = newEnabled != IntPtr.Zero
            ? Interlocked.Exchange(ref _enabledIcon, newEnabled)
            : IntPtr.Zero;
        IntPtr oldDisabled = newDisabled != IntPtr.Zero
            ? Interlocked.Exchange(ref _disabledIcon, newDisabled)
            : IntPtr.Zero;
        if (newEnabled != IntPtr.Zero || newDisabled != IntPtr.Zero)
            _iconDpi = newDpi;

        if (oldEnabled != IntPtr.Zero && oldEnabled != newEnabled)
            NativeMethods.DestroyIcon(oldEnabled);
        if (oldDisabled != IntPtr.Zero && oldDisabled != newDisabled)
            NativeMethods.DestroyIcon(oldDisabled);

        if (IsDisposed)
        {
            DeleteNotifyIconSafe();
            DestroyCachedIcons();
            return;
        }

        AddOrUpdateNotifyIcon(isModify: IsIconAdded);
    }

    private void AddOrUpdateNotifyIcon(bool isModify)
    {
        if (IsDisposed)
            return;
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
            Volatile.Write(ref _iconAddedFlag, 0);
            ok = NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
        }
        if (ok)
            Volatile.Write(ref _iconAddedFlag, 1);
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
        if (Interlocked.Exchange(ref _disposedFlag, 1) == 0)
        {
            OpenSettingsRequested = null;
            ToggleSettingRequested = null;
            ExitRequested = null;

            DeleteNotifyIconSafe();
            DestroyCachedIcons();
        }

        if (Interlocked.Exchange(ref _hwndDisposedFlag, 1) == 0)
        {
            CloseActiveMenu();
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
        }
    }

    internal void DisposeNativeHandlesFallback()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;

        OpenSettingsRequested = null;
        ToggleSettingRequested = null;
        ExitRequested = null;

        DeleteNotifyIconSafe();
        DestroyCachedIcons();
    }

    private void DeleteNotifyIconSafe()
    {
        if (Interlocked.Exchange(ref _iconAddedFlag, 0) != 0 && _hwnd != IntPtr.Zero)
        {
            var data = new NativeMethods.NOTIFYICONDATAW
            {
                CbSize = (uint)sizeof(NativeMethods.NOTIFYICONDATAW),
                HWnd = _hwnd,
                UID = TrayIconId
            };
            NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
        }
    }

    private void DestroyCachedIcons()
    {
        IntPtr enabledIcon = Interlocked.Exchange(ref _enabledIcon, IntPtr.Zero);
        if (enabledIcon != IntPtr.Zero)
            NativeMethods.DestroyIcon(enabledIcon);

        IntPtr disabledIcon = Interlocked.Exchange(ref _disabledIcon, IntPtr.Zero);
        if (disabledIcon != IntPtr.Zero)
            NativeMethods.DestroyIcon(disabledIcon);
    }
}
