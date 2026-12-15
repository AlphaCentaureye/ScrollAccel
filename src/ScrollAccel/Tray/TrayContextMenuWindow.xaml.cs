using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScrollAccel.Services;
using WpfPath = System.Windows.Shapes.Path;

namespace ScrollAccel.Tray;

internal sealed class TrayMenuEntry
{
    public string Text { get; init; } = string.Empty;
    public bool IsBold { get; init; }
    public bool IsChecked { get; init; }
    public bool IsSeparator { get; init; }
    public Action? OnClick { get; init; }
    public IReadOnlyList<TrayMenuEntry>? SubmenuItems { get; init; }

    public bool HasSubmenu => SubmenuItems is { Count: > 0 };
}

internal partial class TrayContextMenuWindow : Window
{
    private sealed record MenuRowVisual(
        Border RowBorder,
        TrayMenuEntry Entry,
        int InteractiveIndex);

    private sealed record MenuPalette(
        SolidColorBrush Background,
        SolidColorBrush Border,
        SolidColorBrush Divider,
        SolidColorBrush Hover,
        SolidColorBrush Foreground,
        SolidColorBrush Chevron);

    private static readonly Geometry CheckmarkGeometry = Geometry.Parse("M 0,4.2 L 2.8,7.0 L 8.2,0.8");
    private static readonly Geometry ChevronGeometry = Geometry.Parse("M 0,0 L 4,4 L 0,8");
    private static readonly MenuPalette DarkPalette = new(
        Background: CreateFrozenBrush(38, 38, 38),
        Border: CreateFrozenBrush(62, 62, 62),
        Divider: CreateFrozenBrush(56, 56, 56),
        Hover: CreateFrozenBrush(54, 54, 54),
        Foreground: CreateFrozenBrush(240, 240, 240),
        Chevron: CreateFrozenBrush(184, 184, 184));
    private static readonly MenuPalette LightPalette = new(
        Background: CreateFrozenBrush(242, 242, 242),
        Border: CreateFrozenBrush(198, 198, 198),
        Divider: CreateFrozenBrush(222, 222, 222),
        Hover: CreateFrozenBrush(226, 226, 226),
        Foreground: CreateFrozenBrush(26, 26, 26),
        Chevron: CreateFrozenBrush(85, 85, 85));

    private readonly IReadOnlyList<TrayMenuEntry> _entries;
    private readonly bool _isDark;
    private readonly MenuPalette _palette;
    private readonly List<MenuRowVisual> _interactiveRows = [];
    private readonly DispatcherTimer _submenuTimer;

    private TrayContextMenuWindow? _parentMenu;
    private TrayContextMenuWindow? _childSubmenu;
    private MenuRowVisual? _pendingSubmenuRow;
    private int _highlightedIndex = -1;
    private bool _isClosingTree;
    private bool _openingSubmenu;

    internal TrayContextMenuWindow(
        IReadOnlyList<TrayMenuEntry> entries,
        bool isDark,
        TrayContextMenuWindow? parentMenu = null)
    {
        _entries = entries;
        _isDark = isDark;
        _parentMenu = parentMenu;
        _palette = isDark ? DarkPalette : LightPalette;

        _submenuTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _submenuTimer.Tick += OnSubmenuTimerTick;

        InitializeComponent();
        ApplyPalette();
        BuildMenuRows();

        Deactivated += OnWindowDeactivated;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        MouseLeave += OnWindowMouseLeave;
        Closed += OnWindowClosed;
    }

    public void ShowAtCursor()
    {
        NativeMethods.GetCursorPos(out var cursorPx);
        ShowAtAnchor(cursorPx, parentRectPx: null);
    }

    private void ShowAtAnchor(NativeMethods.POINT screenAnchorPx, NativeMethods.RECT? parentRectPx)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        bool completed = false;
        try
        {
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            PositionWithinMonitorWorkArea(hwnd, screenAnchorPx, parentRectPx, DesiredSize.Width, DesiredSize.Height);

            Show();
            UpdateLayout();
            PositionWithinMonitorWorkArea(hwnd, screenAnchorPx, parentRectPx, ActualWidth, ActualHeight);
            if (hwnd != IntPtr.Zero)
                _ = NativeMethods.SetForegroundWindow(hwnd);
            Activate();
            completed = true;
        }
        finally
        {
            if (!completed)
            {
                try
                {
                    Close();
                }
#pragma warning disable CA1031 // Best-effort cleanup if ShowAtAnchor fails partway through
                catch
                {
                    // Ignore secondary close errors during failure unwinding
                }
#pragma warning restore CA1031
            }
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        int cornerPref = NativeMethods.DWMWCP_DONOTROUND;
        if (NativeMethods.DwmSetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref cornerPref,
                sizeof(int)) < 0)
        {
            // Best-effort Windows 11 DWM corner preference
        }

        int borderColor = NativeMethods.DWMWA_COLOR_NONE;
        if (NativeMethods.DwmSetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_BORDER_COLOR,
                ref borderColor,
                sizeof(int)) < 0)
        {
            // Best-effort Windows 11 DWM border preference
        }
    }

    internal void CloseMenuTree()
    {
        TrayContextMenuWindow root = GetRootMenu();
        root.CloseSubtree();
    }

    private TrayContextMenuWindow GetRootMenu()
    {
        var current = this;
        while (current._parentMenu is not null)
            current = current._parentMenu;
        return current;
    }

    private bool IsAnyMenuActive()
    {
        if (IsActive || _openingSubmenu)
            return true;

        return _childSubmenu is not null && _childSubmenu.IsAnyMenuActive();
    }

    private void CloseSubtree()
    {
        if (_isClosingTree)
            return;

        _isClosingTree = true;
        _submenuTimer.Stop();

        if (_childSubmenu is not null)
        {
            var child = _childSubmenu;
            _childSubmenu = null;
            child.CloseSubtree();
        }

        Close();
    }

    private void CloseChildSubmenuOnly()
    {
        _submenuTimer.Stop();
        if (_childSubmenu is null)
            return;

        var child = _childSubmenu;
        _childSubmenu = null;
        child.CloseSubtree();

        if (!_isClosingTree && IsVisible)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                _ = NativeMethods.SetForegroundWindow(hwnd);
            Activate();
        }
    }

    private void ApplyPalette()
    {
        Background = _palette.Background;
        OuterBorder.Background = _palette.Background;
        OuterBorder.BorderBrush = _palette.Border;
        GutterDivider.Fill = _palette.Divider;
    }

    private void BuildMenuRows()
    {
        foreach (TrayMenuEntry entry in _entries)
        {
            if (entry.IsSeparator)
            {
                ItemsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(32, 3, 4, 3),
                    Background = _palette.Divider,
                    IsHitTestVisible = false
                });
                continue;
            }

            int idx = _interactiveRows.Count;
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            if (entry.IsChecked)
            {
                var check = new WpfPath
                {
                    Data = CheckmarkGeometry,
                    Stroke = _palette.Foreground,
                    StrokeThickness = 1.35,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(check, 0);
                grid.Children.Add(check);
            }

            var label = new TextBlock
            {
                Text = entry.Text,
                Foreground = _palette.Foreground,
                FontWeight = entry.IsBold ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(11, 0, entry.HasSubmenu ? 16 : 24, 0)
            };
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);

            if (entry.HasSubmenu)
            {
                var chevron = new WpfPath
                {
                    Data = ChevronGeometry,
                    Stroke = _palette.Chevron,
                    StrokeThickness = 1.25,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                Grid.SetColumn(chevron, 2);
                grid.Children.Add(chevron);
            }

            var rowBorder = new Border
            {
                Height = 26,
                Background = Brushes.Transparent,
                Child = grid
            };

            var rowVisual = new MenuRowVisual(rowBorder, entry, idx);
            _interactiveRows.Add(rowVisual);

            rowBorder.MouseEnter += (_, _) => OnRowMouseEnter(rowVisual);
            rowBorder.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                InvokeRow(rowVisual);
            };

            ItemsPanel.Children.Add(rowBorder);
        }
    }

    private void OnRowMouseEnter(MenuRowVisual row)
    {
        SetHighlightedIndex(row.InteractiveIndex);
        _parentMenu?._submenuTimer.Stop();

        if (row.Entry.HasSubmenu)
        {
            if (_childSubmenu is not null && ReferenceEquals(_pendingSubmenuRow, row))
                return;

            _pendingSubmenuRow = row;
            _submenuTimer.Stop();
            _submenuTimer.Start();
        }
        else
        {
            _pendingSubmenuRow = null;
            _submenuTimer.Stop();
            if (_childSubmenu is not null)
                _submenuTimer.Start();
        }
    }

    private void OnSubmenuTimerTick(object? sender, EventArgs e)
    {
        _submenuTimer.Stop();
        if (_isClosingTree)
            return;

        if (_pendingSubmenuRow is not null && _pendingSubmenuRow.Entry.HasSubmenu)
        {
            OpenSubmenuForRow(_pendingSubmenuRow);
        }
        else
        {
            CloseChildSubmenuOnly();
            if (!IsMouseOver)
                SetHighlightedIndex(-1);
        }
    }

    private void InvokeRow(MenuRowVisual row)
    {
        if (row.Entry.HasSubmenu)
        {
            OpenSubmenuForRow(row);
            _childSubmenu?.SelectFirstItem();
            return;
        }

        Action? callback = row.Entry.OnClick;
        CloseMenuTree();
        callback?.Invoke();
    }

    private void OpenSubmenuForRow(MenuRowVisual row)
    {
        if (!row.Entry.HasSubmenu || row.Entry.SubmenuItems is null)
            return;

        CancelPendingSubmenuTimer();

        if (_childSubmenu is not null && ReferenceEquals(_childSubmenu._entries, row.Entry.SubmenuItems))
            return;

        CloseChildSubmenuOnly();

        Point rowTopLeftPx = row.RowBorder.PointToScreen(new Point(0, 0));
        var anchorPx = new NativeMethods.POINT
        {
            X = (int)Math.Round(rowTopLeftPx.X),
            Y = (int)Math.Round(rowTopLeftPx.Y)
        };
        Point parentTopLeftPx = PointToScreen(new Point(0, 0));
        Point parentBottomRightPx = PointToScreen(new Point(ActualWidth, ActualHeight));
        var parentRectPx = new NativeMethods.RECT
        {
            Left = (int)Math.Round(parentTopLeftPx.X),
            Top = (int)Math.Round(parentTopLeftPx.Y),
            Right = (int)Math.Round(parentBottomRightPx.X),
            Bottom = (int)Math.Round(parentBottomRightPx.Y)
        };

        _openingSubmenu = true;
        try
        {
            _childSubmenu = new TrayContextMenuWindow(row.Entry.SubmenuItems, _isDark, parentMenu: this)
            {
                Owner = this
            };
            _childSubmenu.ShowAtAnchor(anchorPx, parentRectPx);
        }
        finally
        {
            _openingSubmenu = false;
        }
    }

    internal TrayContextMenuWindow? ChildSubmenuForTest => _childSubmenu;

    internal void CloseChildSubmenuForTest() => CloseChildSubmenuOnly();

    private void SelectFirstItem()
    {
        if (_interactiveRows.Count > 0)
            SetHighlightedIndex(0);
    }

    private void SetHighlightedIndex(int index)
    {
        if (_highlightedIndex == index)
            return;

        if (_highlightedIndex >= 0 && _highlightedIndex < _interactiveRows.Count)
            _interactiveRows[_highlightedIndex].RowBorder.Background = Brushes.Transparent;

        _highlightedIndex = index;

        if (_highlightedIndex >= 0 && _highlightedIndex < _interactiveRows.Count)
            _interactiveRows[_highlightedIndex].RowBorder.Background = _palette.Hover;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isClosingTree || _openingSubmenu)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_isClosingTree)
                return;
            TrayContextMenuWindow root = GetRootMenu();
            if (!root._isClosingTree && !root.IsAnyMenuActive())
                root.CloseSubtree();
        });
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_interactiveRows.Count == 0 && e.Key != Key.Escape)
            return;

        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                if (_parentMenu is not null)
                    _parentMenu.CloseChildSubmenuOnly();
                else
                    CloseMenuTree();
                break;

            case Key.Down:
                e.Handled = true;
                CancelPendingSubmenuTimer();
                SetHighlightedIndex((_highlightedIndex + 1) % _interactiveRows.Count);
                break;

            case Key.Up:
                e.Handled = true;
                CancelPendingSubmenuTimer();
                int prev = _highlightedIndex <= 0 ? _interactiveRows.Count - 1 : _highlightedIndex - 1;
                SetHighlightedIndex(prev);
                break;

            case Key.Right:
                if (_highlightedIndex >= 0 && _interactiveRows[_highlightedIndex].Entry.HasSubmenu)
                {
                    e.Handled = true;
                    CancelPendingSubmenuTimer();
                    OpenSubmenuForRow(_interactiveRows[_highlightedIndex]);
                    if (_childSubmenu is not null)
                    {
                        _childSubmenu.Activate();
                        _childSubmenu.SelectFirstItem();
                    }
                }
                break;

            case Key.Left:
                if (_parentMenu is not null)
                {
                    e.Handled = true;
                    CancelPendingSubmenuTimer();
                    _parentMenu.CloseChildSubmenuOnly();
                }
                break;

            case Key.Enter:
            case Key.Space:
                if (_highlightedIndex >= 0)
                {
                    e.Handled = true;
                    CancelPendingSubmenuTimer();
                    InvokeRow(_interactiveRows[_highlightedIndex]);
                }
                break;
        }
    }

    private void CancelPendingSubmenuTimer()
    {
        _submenuTimer.Stop();
        _pendingSubmenuRow = null;
    }

    private void OnWindowMouseLeave(object? sender, MouseEventArgs e)
    {
        if (_childSubmenu is null)
        {
            _pendingSubmenuRow = null;
            _submenuTimer.Stop();
            SetHighlightedIndex(-1);
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosingTree = true;
        _submenuTimer.Stop();
        _submenuTimer.Tick -= OnSubmenuTimerTick;
        Deactivated -= OnWindowDeactivated;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        MouseLeave -= OnWindowMouseLeave;
        Closed -= OnWindowClosed;

        if (_parentMenu is not null && ReferenceEquals(_parentMenu._childSubmenu, this))
            _parentMenu._childSubmenu = null;

        var child = _childSubmenu;
        _childSubmenu = null;
        if (child is not null && !child._isClosingTree)
            child.CloseSubtree();

        _parentMenu = null;
        _pendingSubmenuRow = null;
        _interactiveRows.Clear();
    }

    private void PositionWithinMonitorWorkArea(
        IntPtr hwnd,
        NativeMethods.POINT screenAnchorPx,
        NativeMethods.RECT? parentRectPx,
        double widthDip,
        double heightDip)
    {
        IntPtr hMonitor = NativeMethods.MonitorFromPoint(screenAnchorPx, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO
        {
            CbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };

        double scale = 1.0;
        if (hMonitor != IntPtr.Zero &&
            NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 &&
            dpiX > 0)
        {
            scale = dpiX / 96.0;
        }
        else
        {
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is not null)
                scale = source.CompositionTarget.TransformToDevice.M11;
        }

        NativeMethods.RECT workAreaPx;
        if (hMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfoW(hMonitor, ref mi))
        {
            workAreaPx = mi.RcWork;
        }
        else
        {
            Rect fallbackWork = SystemParameters.WorkArea;
            workAreaPx = new NativeMethods.RECT
            {
                Left = (int)Math.Round(fallbackWork.Left * scale),
                Top = (int)Math.Round(fallbackWork.Top * scale),
                Right = (int)Math.Round(fallbackWork.Right * scale),
                Bottom = (int)Math.Round(fallbackWork.Bottom * scale)
            };
        }

        int widthPx = Math.Max(1, (int)Math.Ceiling(widthDip * scale));
        int heightPx = Math.Max(1, (int)Math.Ceiling(heightDip * scale));

        var (leftPx, topPx) = ComputePositionPx(screenAnchorPx, parentRectPx, workAreaPx, widthPx, heightPx, scale);

        if (hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                leftPx,
                topPx,
                0,
                0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }
        else
        {
            var currentSource = PresentationSource.FromVisual(this);
            Matrix fromDevice = currentSource?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            Point dipPos = fromDevice.Transform(new Point(leftPx, topPx));
            Left = dipPos.X;
            Top = dipPos.Y;
        }
    }

    internal static (int LeftPx, int TopPx) ComputePositionPx(
        NativeMethods.POINT anchorPx,
        NativeMethods.RECT? parentRectPx,
        NativeMethods.RECT workAreaPx,
        int widthPx,
        int heightPx,
        double scale)
    {
        int overlapX = (int)Math.Round(2.0 * scale);
        int offsetY = (int)Math.Round(4.0 * scale);
        int targetLeft;
        int targetTop;

        if (parentRectPx is NativeMethods.RECT parent)
        {
            int rightSideLeft = parent.Right - overlapX;
            targetLeft = rightSideLeft + widthPx <= workAreaPx.Right
                ? rightSideLeft
                : parent.Left - widthPx + overlapX;
            targetTop = anchorPx.Y - offsetY;
        }
        else
        {
            targetLeft = anchorPx.X + widthPx <= workAreaPx.Right
                ? anchorPx.X
                : anchorPx.X - widthPx;
            targetTop = anchorPx.Y + heightPx <= workAreaPx.Bottom
                ? anchorPx.Y
                : anchorPx.Y - heightPx;
        }

        int maxLeft = Math.Max(workAreaPx.Left, workAreaPx.Right - widthPx);
        int maxTop = Math.Max(workAreaPx.Top, workAreaPx.Bottom - heightPx);

        return (
            Math.Clamp(targetLeft, workAreaPx.Left, maxLeft),
            Math.Clamp(targetTop, workAreaPx.Top, maxTop));
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
