using System.Windows;
using System.Windows.Interop;
using ScrollAccel.Services;

namespace ScrollAccel;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmButtonText)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmButtonText;
    }

    public static bool Show(Window owner, string title, string message, string confirmButtonText)
    {
        var dialog = new ConfirmDialog(title, message, confirmButtonText)
        {
            Owner = owner
        };
        return dialog.ShowDialog() == true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            int cornerPref = NativeMethods.DWMWCP_ROUNDSMALL;
            NativeMethods.DwmSetWindowAttribute(
                hwnd,
                NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref cornerPref,
                sizeof(int));
        }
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
