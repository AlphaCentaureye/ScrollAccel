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

public partial class TrayContextMenuWindow : Window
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
        Closed += OnWindowClosed;
    }

    public void ShowAtCursor()
    {
        NativeMethods.GetCursorPos(out var cursorPx);
        ShowAtAnchor(cursorPx, parentAnchorDip: null);
    }

    private void ShowAtAnchor(NativeMethods.POINT screenAnchorPx, Rect? parentAnchorDip)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        new WindowInteropHelper(this).EnsureHandle();

        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        PositionWithinMonitorWorkArea(screenAnchorPx, parentAnchorDip, DesiredSize.Width, DesiredSize.Height);

        Show();
        UpdateLayout();
        PositionWithinMonitorWorkArea(screenAnchorPx, parentAnchorDip, ActualWidth, ActualHeight);
        Activate();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        int cornerPref = NativeMethods.DWMWCP_DONOTROUND;
        NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
            ref cornerPref,
            sizeof(int));

        int borderColor = NativeMethods.DWMWA_COLOR_NONE;
        NativeMethods.DwmSetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_BORDER_COLOR,
            ref borderColor,
            sizeof(int));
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
        else if (_childSubmenu is not null)
        {
            _pendingSubmenuRow = null;
            _submenuTimer.Stop();
            _submenuTimer.Start();
        }
    }

    private void OnSubmenuTimerTick(object? sender, EventArgs e)
    {
        _submenuTimer.Stop();
        if (_isClosingTree)
            return;

        if (_pendingSubmenuRow is not null && _pendingSubmenuRow.Entry.HasSubmenu)
            OpenSubmenuForRow(_pendingSubmenuRow);
        else
            CloseChildSubmenuOnly();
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

        if (_childSubmenu is not null && ReferenceEquals(_childSubmenu._entries, row.Entry.SubmenuItems))
            return;

        CloseChildSubmenuOnly();

        Point rowTopLeftPx = row.RowBorder.PointToScreen(new Point(0, 0));
        var anchorPx = new NativeMethods.POINT
        {
            X = (int)Math.Round(rowTopLeftPx.X),
            Y = (int)Math.Round(rowTopLeftPx.Y)
        };
        var parentBoundsDip = new Rect(Left, Top, ActualWidth, ActualHeight);

        _openingSubmenu = true;
        try
        {
            _childSubmenu = new TrayContextMenuWindow(row.Entry.SubmenuItems, _isDark, parentMenu: this);
            _childSubmenu.ShowAtAnchor(anchorPx, parentBoundsDip);
        }
        finally
        {
            _openingSubmenu = false;
        }
    }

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
                {
                    _parentMenu.CloseChildSubmenuOnly();
                    _parentMenu.Activate();
                }
                else
                {
                    CloseMenuTree();
                }
                break;

            case Key.Down:
                e.Handled = true;
                SetHighlightedIndex((_highlightedIndex + 1) % _interactiveRows.Count);
                break;

            case Key.Up:
                e.Handled = true;
                int prev = _highlightedIndex <= 0 ? _interactiveRows.Count - 1 : _highlightedIndex - 1;
                SetHighlightedIndex(prev);
                break;

            case Key.Right:
                if (_highlightedIndex >= 0 && _interactiveRows[_highlightedIndex].Entry.HasSubmenu)
                {
                    e.Handled = true;
                    OpenSubmenuForRow(_interactiveRows[_highlightedIndex]);
                    _childSubmenu?.SelectFirstItem();
                }
                break;

            case Key.Left:
                if (_parentMenu is not null)
                {
                    e.Handled = true;
                    _parentMenu.CloseChildSubmenuOnly();
                    _parentMenu.Activate();
                }
                break;

            case Key.Enter:
            case Key.Space:
                if (_highlightedIndex >= 0)
                {
                    e.Handled = true;
                    InvokeRow(_interactiveRows[_highlightedIndex]);
                }
                break;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _submenuTimer.Stop();
        _submenuTimer.Tick -= OnSubmenuTimerTick;
        Deactivated -= OnWindowDeactivated;
        PreviewKeyDown -= OnWindowPreviewKeyDown;
        Closed -= OnWindowClosed;

        if (_parentMenu is not null && ReferenceEquals(_parentMenu._childSubmenu, this))
            _parentMenu._childSubmenu = null;

        _parentMenu = null;
        _childSubmenu = null;
        _pendingSubmenuRow = null;
        _interactiveRows.Clear();
    }

    private void PositionWithinMonitorWorkArea(
        NativeMethods.POINT screenAnchorPx,
        Rect? parentBoundsDip,
        double width,
        double height)
    {
        var source = PresentationSource.FromVisual(this);
        Matrix fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

        Point anchorDip = fromDevice.Transform(new Point(screenAnchorPx.X, screenAnchorPx.Y));

        IntPtr hMonitor = NativeMethods.MonitorFromPoint(screenAnchorPx, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var mi = new NativeMethods.MONITORINFO { CbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };

        Rect workDip;
        if (hMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfoW(hMonitor, ref mi))
        {
            Point topLeft = fromDevice.Transform(new Point(mi.RcWork.Left, mi.RcWork.Top));
            Point bottomRight = fromDevice.Transform(new Point(mi.RcWork.Right, mi.RcWork.Bottom));
            workDip = new Rect(topLeft, bottomRight);
        }
        else
        {
            workDip = SystemParameters.WorkArea;
        }

        double targetLeft;
        double targetTop;

        if (parentBoundsDip is Rect parent)
        {
            double rightSideLeft = parent.Right - 2;
            targetLeft = rightSideLeft + width <= workDip.Right
                ? rightSideLeft
                : parent.Left - width + 2;
            targetTop = anchorDip.Y - 4;
        }
        else
        {
            targetLeft = anchorDip.X + width <= workDip.Right
                ? anchorDip.X
                : anchorDip.X - width;
            targetTop = anchorDip.Y + height <= workDip.Bottom
                ? anchorDip.Y
                : anchorDip.Y - height;
        }

        double maxLeft = Math.Max(workDip.Left, workDip.Right - width);
        double maxTop = Math.Max(workDip.Top, workDip.Bottom - height);

        Left = Math.Clamp(targetLeft, workDip.Left, maxLeft);
        Top = Math.Clamp(targetTop, workDip.Top, maxTop);
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
