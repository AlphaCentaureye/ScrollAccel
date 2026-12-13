using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using ScrollAccel.Models;
using ScrollAccel.Services;
using WpfApplication = System.Windows.Application;

namespace ScrollAccel.Tray;

public sealed unsafe class TrayIconService : IDisposable
{
    private const uint TrayIconId = 1;
    private const int WsExToolWindow = 0x00000080;

    private const uint MenuIdOpenSettings = 1;
    private const uint MenuIdEnabled = 2;
    private const uint MenuIdIgnoreTrackpads = 3;
    private const uint MenuIdSmoothMomentum = 4;
    private const uint MenuIdLaunchAtStartup = 5;
    private const uint MenuIdHideOverflow = 6;
    private const uint MenuIdExit = 7;
    private const uint MenuIdSep1 = 100;
    private const uint MenuIdSep2 = 101;

    private readonly struct MenuItemDef(uint id, string text, bool isSeparator = false, bool isBold = false)
    {
        public readonly uint Id = id;
        public readonly string Text = text;
        public readonly bool IsSeparator = isSeparator;
        public readonly bool IsBold = isBold;
    }

    private static readonly MenuItemDef[] MenuItems =
    [
        new(MenuIdOpenSettings, "Open Settings", isBold: true),
        new(MenuIdSep1, string.Empty, isSeparator: true),
        new(MenuIdEnabled, "Enabled"),
        new(MenuIdIgnoreTrackpads, "Ignore Trackpads"),
        new(MenuIdSmoothMomentum, "Smooth Momentum"),
        new(MenuIdLaunchAtStartup, "Launch at Startup"),
        new(MenuIdHideOverflow, "Hide in Tray Overflow"),
        new(MenuIdSep2, string.Empty, isSeparator: true),
        new(MenuIdExit, "Exit")
    ];

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private readonly IntPtr _hIcon;
    private readonly IntPtr _regularFont;
    private readonly IntPtr _boldFont;

    private IntPtr _bgBrush;
    private IntPtr _hoverBrush;
    private IntPtr _accentBrush;
    private IntPtr _sepPen;
    private IntPtr _checkPen;
    private uint _textColorRef;

    private AppSettings _state;
    private bool _isDarkTheme;
    private bool _iconAdded;
    private bool _disposed;

    public event Action? OpenSettingsRequested;
    public event Action<Action<AppSettings>>? ToggleSettingRequested;
    public event Action? ExitRequested;

    public TrayIconService(AppSettings initialSettings)
    {
        _state = initialSettings.Clone();
        _isDarkTheme = ThemeManager.ResolveIsDark(initialSettings.Theme);
        _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("ScrollAccel.TrayWindow")
        {
            WindowStyle = 0,
            ExtendedWindowStyle = WsExToolWindow,
            Width = 0,
            Height = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _hIcon = LoadSmallAppIcon();

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        int dpiY = screenDc != IntPtr.Zero ? NativeMethods.GetDeviceCaps(screenDc, NativeMethods.LOGPIXELSY) : 96;
        if (screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);

        int fontHeight = -NativeMethods.MulDiv(9, dpiY, 72);
        _regularFont = CreateUiFont(fontHeight, NativeMethods.FW_NORMAL);
        _boldFont = CreateUiFont(fontHeight, NativeMethods.FW_BOLD);

        RebuildThemeGdiObjects(_isDarkTheme);
        AddOrUpdateNotifyIcon(isModify: false);
    }

    public void UpdateState(AppSettings settings)
    {
        if (_disposed) return;

        settings.CopyTo(_state);

        bool dark = ThemeManager.ResolveIsDark(settings.Theme);
        if (dark != _isDarkTheme)
        {
            _isDarkTheme = dark;
            RebuildThemeGdiObjects(dark);
        }

        AddOrUpdateNotifyIcon(isModify: _iconAdded);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_TRAYICON)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg == NativeMethods.WM_LBUTTONUP)
            {
                OpenSettingsRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg is NativeMethods.WM_RBUTTONUP or NativeMethods.WM_CONTEXTMENU)
            {
                ShowLegacyContextMenu();
                handled = true;
            }
        }
        else if (msg == NativeMethods.WM_MEASUREITEM)
        {
            HandleMeasureItem(lParam);
            handled = true;
            return (IntPtr)1;
        }
        else if (msg == NativeMethods.WM_DRAWITEM)
        {
            HandleDrawItem(lParam);
            handled = true;
            return (IntPtr)1;
        }
        else if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _iconAdded = false;
            AddOrUpdateNotifyIcon(isModify: false);
        }

        return IntPtr.Zero;
    }

    private void AddOrUpdateNotifyIcon(bool isModify)
    {
        var data = new NativeMethods.NOTIFYICONDATAW
        {
            CbSize = (uint)sizeof(NativeMethods.NOTIFYICONDATAW),
            HWnd = _hwndSource.Handle,
            UID = TrayIconId,
            UFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            UCallbackMessage = NativeMethods.WM_TRAYICON,
            HIcon = _hIcon
        };

        string tip = _state.Enabled ? "ScrollAccel" : "ScrollAccel (Disabled)";
        int len = Math.Min(tip.Length, 127);
        for (int i = 0; i < len; i++)
            data.SzTip[i] = tip[i];
        data.SzTip[len] = '\0';

        bool ok = NativeMethods.Shell_NotifyIconW(isModify ? NativeMethods.NIM_MODIFY : NativeMethods.NIM_ADD, ref data);
        if (ok && !isModify)
            _iconAdded = true;
    }

    private void ShowLegacyContextMenu()
    {
        IntPtr hMenu = NativeMethods.CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            for (int i = 0; i < MenuItems.Length; i++)
            {
                uint flags = NativeMethods.MF_OWNERDRAW;
                if (MenuItems[i].IsSeparator)
                    flags |= NativeMethods.MF_SEPARATOR;

                NativeMethods.AppendMenuW(hMenu, flags, (UIntPtr)MenuItems[i].Id, (IntPtr)i);
            }

            NativeMethods.GetCursorPos(out var pt);
            NativeMethods.SetForegroundWindow(_hwndSource.Handle);

            uint cmd = NativeMethods.TrackPopupMenuEx(
                hMenu,
                NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD | NativeMethods.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _hwndSource.Handle,
                IntPtr.Zero);

            NativeMethods.PostMessageW(_hwndSource.Handle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            HandleMenuCommand(cmd);
        }
        finally
        {
            NativeMethods.DestroyMenu(hMenu);
        }
    }

    private void HandleMenuCommand(uint cmd)
    {
        switch (cmd)
        {
            case MenuIdOpenSettings:
                OpenSettingsRequested?.Invoke();
                break;
            case MenuIdEnabled:
                ToggleSettingRequested?.Invoke(s => s.Enabled = !s.Enabled);
                break;
            case MenuIdIgnoreTrackpads:
                ToggleSettingRequested?.Invoke(s => s.IgnoreTrackpads = !s.IgnoreTrackpads);
                break;
            case MenuIdSmoothMomentum:
                ToggleSettingRequested?.Invoke(s => s.EnableSmoothMomentum = !s.EnableSmoothMomentum);
                break;
            case MenuIdLaunchAtStartup:
                ToggleSettingRequested?.Invoke(s => s.LaunchAtStartup = !s.LaunchAtStartup);
                break;
            case MenuIdHideOverflow:
                ToggleSettingRequested?.Invoke(s => s.HideIconInTrayOverflow = !s.HideIconInTrayOverflow);
                break;
            case MenuIdExit:
                ExitRequested?.Invoke();
                break;
        }
    }

    private void HandleMeasureItem(IntPtr lParam)
    {
        var mis = (NativeMethods.MEASUREITEMSTRUCT*)lParam;
        int index = (int)mis->ItemData;
        if ((uint)index >= (uint)MenuItems.Length) return;

        ref readonly var item = ref MenuItems[index];
        if (item.IsSeparator)
        {
            mis->ItemWidth = 150;
            mis->ItemHeight = 9;
            return;
        }

        IntPtr hdc = NativeMethods.GetDC(_hwndSource.Handle);
        int textWidth = 110;
        if (hdc != IntPtr.Zero)
        {
            IntPtr font = item.IsBold ? _boldFont : _regularFont;
            IntPtr prevFont = NativeMethods.SelectObject(hdc, font);
            if (NativeMethods.GetTextExtentPoint32W(hdc, item.Text, item.Text.Length, out var sz))
                textWidth = sz.Cx;
            NativeMethods.SelectObject(hdc, prevFont);
            NativeMethods.ReleaseDC(_hwndSource.Handle, hdc);
        }

        mis->ItemWidth = (uint)(textWidth + 46);
        mis->ItemHeight = 25;
    }

    private void HandleDrawItem(IntPtr lParam)
    {
        var dis = (NativeMethods.DRAWITEMSTRUCT*)lParam;
        int index = (int)dis->ItemData;
        if ((uint)index >= (uint)MenuItems.Length) return;

        ref readonly var item = ref MenuItems[index];
        IntPtr hdc = dis->HDC;
        var rc = dis->RcItem;

        bool selected = (dis->ItemState & NativeMethods.ODS_SELECTED) != 0 && !item.IsSeparator;
        IntPtr fillBrush = selected ? _hoverBrush : _bgBrush;
        NativeMethods.FillRect(hdc, ref rc, fillBrush);

        if (item.IsSeparator)
        {
            int y = (rc.Top + rc.Bottom) / 2;
            IntPtr prevPen = NativeMethods.SelectObject(hdc, _sepPen);
            NativeMethods.MoveToEx(hdc, rc.Left + 6, y, IntPtr.Zero);
            NativeMethods.LineTo(hdc, rc.Right - 6, y);
            NativeMethods.SelectObject(hdc, prevPen);
            return;
        }

        if (IsItemChecked(item.Id))
        {
            int boxSize = 14;
            int bx = rc.Left + 6;
            int by = rc.Top + ((rc.Bottom - rc.Top - boxSize) / 2);
            var boxRect = new NativeMethods.RECT
            {
                Left = bx,
                Top = by,
                Right = bx + boxSize,
                Bottom = by + boxSize
            };
            NativeMethods.FillRect(hdc, ref boxRect, _accentBrush);

            IntPtr prevPen = NativeMethods.SelectObject(hdc, _checkPen);
            NativeMethods.MoveToEx(hdc, bx + 3, by + 7, IntPtr.Zero);
            NativeMethods.LineTo(hdc, bx + 6, by + 10);
            NativeMethods.LineTo(hdc, bx + 11, by + 4);
            NativeMethods.SelectObject(hdc, prevPen);
        }

        var textRect = new NativeMethods.RECT
        {
            Left = rc.Left + 28,
            Top = rc.Top,
            Right = rc.Right - 10,
            Bottom = rc.Bottom
        };

        IntPtr font = item.IsBold ? _boldFont : _regularFont;
        IntPtr prevFont = NativeMethods.SelectObject(hdc, font);
        NativeMethods.SetBkMode(hdc, NativeMethods.TRANSPARENT);
        NativeMethods.SetTextColor(hdc, _textColorRef);
        NativeMethods.DrawTextW(hdc, item.Text, item.Text.Length, ref textRect,
            NativeMethods.DT_LEFT | NativeMethods.DT_VCENTER | NativeMethods.DT_SINGLELINE);
        NativeMethods.SelectObject(hdc, prevFont);
    }

    private bool IsItemChecked(uint id) => id switch
    {
        MenuIdEnabled => _state.Enabled,
        MenuIdIgnoreTrackpads => _state.IgnoreTrackpads,
        MenuIdSmoothMomentum => _state.EnableSmoothMomentum,
        MenuIdLaunchAtStartup => _state.LaunchAtStartup,
        MenuIdHideOverflow => _state.HideIconInTrayOverflow,
        _ => false
    };

    private void RebuildThemeGdiObjects(bool isDark)
    {
        ReleaseThemeGdiObjects();

        if (isDark)
        {
            _bgBrush = NativeMethods.CreateSolidBrush(Rgb(32, 32, 32));
            _hoverBrush = NativeMethods.CreateSolidBrush(Rgb(52, 52, 52));
            _accentBrush = NativeMethods.CreateSolidBrush(Rgb(43, 149, 255));
            _sepPen = NativeMethods.CreatePen(0, 1, Rgb(58, 58, 58));
            _textColorRef = Rgb(240, 240, 240);
        }
        else
        {
            _bgBrush = NativeMethods.CreateSolidBrush(Rgb(245, 245, 245));
            _hoverBrush = NativeMethods.CreateSolidBrush(Rgb(224, 236, 248));
            _accentBrush = NativeMethods.CreateSolidBrush(Rgb(0, 120, 212));
            _sepPen = NativeMethods.CreatePen(0, 1, Rgb(216, 216, 216));
            _textColorRef = Rgb(26, 26, 26);
        }

        _checkPen = NativeMethods.CreatePen(0, 2, Rgb(255, 255, 255));
    }

    private void ReleaseThemeGdiObjects()
    {
        DeleteGdiObject(ref _bgBrush);
        DeleteGdiObject(ref _hoverBrush);
        DeleteGdiObject(ref _accentBrush);
        DeleteGdiObject(ref _sepPen);
        DeleteGdiObject(ref _checkPen);
    }

    private static void DeleteGdiObject(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            NativeMethods.DeleteObject(handle);
            handle = IntPtr.Zero;
        }
    }

    private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    private static IntPtr CreateUiFont(int height, int weight) => NativeMethods.CreateFontW(
        height, 0, 0, 0, weight,
        0, 0, 0,
        NativeMethods.DEFAULT_CHARSET,
        0, 0,
        NativeMethods.CLEARTYPE_QUALITY,
        0,
        "Segoe UI");

    private static IntPtr LoadSmallAppIcon()
    {
        int cx = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXSMICON);
        int cy = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYSMICON);
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;

        try
        {
            var streamInfo = WpfApplication.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo?.Stream is not null)
            {
                using var ms = new MemoryStream();
                using (streamInfo.Stream)
                    streamInfo.Stream.CopyTo(ms);

                byte[] bytes = ms.ToArray();
                if (TryCreateIconFromIcoBytes(bytes, cx, cy, out IntPtr hIcon))
                    return hIcon;
            }
        }
        catch
        {
            // Fallback to executable icon resource
        }

        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(procPath))
        {
            IntPtr small = IntPtr.Zero;
            if (NativeMethods.ExtractIconExW(procPath, 0, null, &small, 1) > 0 && small != IntPtr.Zero)
                return small;
        }

        return IntPtr.Zero;
    }

    private static bool TryCreateIconFromIcoBytes(byte[] icoBytes, int targetCx, int targetCy, out IntPtr hIcon)
    {
        hIcon = IntPtr.Zero;
        if (icoBytes.Length < 6) return false;

        ushort type = BitConverter.ToUInt16(icoBytes, 2);
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        if (type != 1 || count == 0 || icoBytes.Length < 6 + count * 16)
            return false;

        int bestIdx = 0;
        int bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int entryOff = 6 + i * 16;
            int w = icoBytes[entryOff] == 0 ? 256 : icoBytes[entryOff];
            int score = w >= targetCx ? (w - targetCx) : (1000 + targetCx - w);
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        int chosenOff = 6 + bestIdx * 16;
        uint imgSize = BitConverter.ToUInt32(icoBytes, chosenOff + 8);
        uint imgOffset = BitConverter.ToUInt32(icoBytes, chosenOff + 12);

        if (imgSize == 0 || (ulong)imgOffset + imgSize > (ulong)icoBytes.Length)
            return false;

        fixed (byte* pData = &icoBytes[imgOffset])
        {
            hIcon = NativeMethods.CreateIconFromResourceEx(pData, imgSize, true, 0x00030000, targetCx, targetCy, 0);
            return hIcon != IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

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

        ReleaseThemeGdiObjects();
        if (_regularFont != IntPtr.Zero) NativeMethods.DeleteObject(_regularFont);
        if (_boldFont != IntPtr.Zero) NativeMethods.DeleteObject(_boldFont);
        if (_hIcon != IntPtr.Zero) NativeMethods.DestroyIcon(_hIcon);
    }
}
