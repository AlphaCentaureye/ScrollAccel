using System.Windows;
using System.Windows.Interop;
using ScrollAccel.Services;

namespace ScrollAccel;

internal partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmButtonText)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmButtonText;
        Loaded += OnDialogLoaded;
    }

    public static bool Show(Window owner, string title, string message, string confirmButtonText)
    {
        ArgumentNullException.ThrowIfNull(owner);

        var dialog = new ConfirmDialog(title, message, confirmButtonText)
        {
            Owner = owner
        };
        return dialog.ShowDialog() == true;
    }

    private void OnDialogLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnDialogLoaded;
        CenterOverOwnerAcrossDpi();
    }

    internal void CenterOverOwnerAcrossDpi()
    {
        if (Owner is null)
            return;

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        IntPtr ownerHwnd = new WindowInteropHelper(Owner).Handle;
        if (hwnd == IntPtr.Zero || ownerHwnd == IntPtr.Zero)
            return;

        if (!NativeMethods.GetWindowRect(ownerHwnd, out var ownerRectPx))
            return;

        IntPtr hMonitor = NativeMethods.MonitorFromWindow(ownerHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var source = PresentationSource.FromVisual(this);
        double fallbackScale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        NativeMethods.GetMonitorWorkAreaAndScale(hMonitor, fallbackScale, out var workAreaPx, out double scale);

        double widthDip = ActualWidth > 0 ? ActualWidth : (double.IsFinite(Width) ? Width : 380.0);
        double heightDip = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        if (heightDip <= 0)
            heightDip = 180.0;

        int widthPx = Math.Max(1, (int)Math.Ceiling(widthDip * scale));
        int heightPx = Math.Max(1, (int)Math.Ceiling(heightDip * scale));

        var (leftPx, topPx) = ComputeCenteredPositionPx(ownerRectPx, workAreaPx, widthPx, heightPx);
        _ = NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            leftPx,
            topPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    internal static (int LeftPx, int TopPx) ComputeCenteredPositionPx(
        NativeMethods.RECT ownerRectPx,
        NativeMethods.RECT workAreaPx,
        int widthPx,
        int heightPx)
    {
        int ownerCenterX = ownerRectPx.Left + (ownerRectPx.Right - ownerRectPx.Left) / 2;
        int ownerCenterY = ownerRectPx.Top + (ownerRectPx.Bottom - ownerRectPx.Top) / 2;
        int targetLeft = ownerCenterX - widthPx / 2;
        int targetTop = ownerCenterY - heightPx / 2;

        int maxLeft = Math.Max(workAreaPx.Left, workAreaPx.Right - widthPx);
        int maxTop = Math.Max(workAreaPx.Top, workAreaPx.Bottom - heightPx);

        return (
            Math.Clamp(targetLeft, workAreaPx.Left, maxLeft),
            Math.Clamp(targetTop, workAreaPx.Top, maxTop));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int cornerPref = NativeMethods.DWMWCP_ROUNDSMALL;
            if (NativeMethods.DwmSetWindowAttribute(
                    hwnd,
                    NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                    ref cornerPref,
                    sizeof(int)) < 0)
            {
                // Best-effort Windows 11 DWM corner preference
            }
        }

        CenterOverOwnerAcrossDpi();
    }

    private void OnConfirmClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
