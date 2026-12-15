using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ScrollAccel.Models;
using ScrollAccel.Services;

namespace ScrollAccel;

public partial class MainWindow : Window
{
    private const int TryItLineCount = 200;
    private static readonly string TryItSampleText = BuildTryItSampleText();

    private readonly AppSettings _appliedSettings;
    private readonly Action<AppSettings> _applyCallback;
    private bool _isLoading;
    private bool _closingWithApply;
    private volatile bool _isClosed;
    private string? _pendingInputStatus;
    private int _inputStatusUpdateQueued;
    private double _cachedTryItLineHeight;
    private double _tryItVirtualOffset;
    private double? _tryItLastSetOffset;
    private int _tryItScrollDirection;

    public MainWindow(AppSettings currentSettings, Action<AppSettings> applyCallback)
    {
        _appliedSettings = currentSettings.Clone();
        _applyCallback = applyCallback;

        InitializeComponent();
        PopulateTryItLines();
        LoadIntoControls(_appliedSettings);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closingWithApply)
        {
            ThemeManager.ApplyWpfTheme(_appliedSettings.Theme);
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        base.OnClosed(e);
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

    public void SyncAppliedSettings(AppSettings updated)
    {
        updated.CopyTo(_appliedSettings);
        LoadIntoControls(_appliedSettings);
        UpdateTitleBarIcon(_appliedSettings.Enabled);
    }

    public void UpdateLastInput(string status)
    {
        if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        Volatile.Write(ref _pendingInputStatus, status);
        if (Interlocked.CompareExchange(ref _inputStatusUpdateQueued, 1, 0) != 0)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Volatile.Write(ref _inputStatusUpdateQueued, 0);
            string? latest = Interlocked.Exchange(ref _pendingInputStatus, null);
            if (!_isClosed && latest is not null)
                LastInputText.Text = $"Last input: {latest}";
        });
    }

    private void UpdateTitleBarIcon(bool enabled)
    {
        if (AppIconHelper.GetTitleBarIcon(enabled) is { } icon)
        {
            TitleBarIcon.Source = icon;
            Icon = icon;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _cachedTryItLineHeight = 0.0;
    }

    private void PopulateTryItLines()
    {
        TryItTextBox.Text = TryItSampleText;
        _cachedTryItLineHeight = 0.0;
        _tryItVirtualOffset = 0.0;
        _tryItLastSetOffset = null;
        _tryItScrollDirection = 0;
    }

    private static string BuildTryItSampleText()
    {
        var sb = new StringBuilder(12000);
        for (int i = 1; i <= TryItLineCount; i++)
        {
            if (i > 1) sb.AppendLine();
            sb.Append($"Line {i} - the quick brown fox jumps over the lazy dog");
        }
        return sb.ToString();
    }

    private double GetTryItLineHeight()
    {
        if (_cachedTryItLineHeight > 0.0)
            return _cachedTryItLineHeight;

        int secondLineStart = TryItTextBox.GetCharacterIndexFromLineIndex(1);
        if (secondLineStart > 0)
        {
            Rect line0 = TryItTextBox.GetRectFromCharacterIndex(0);
            Rect line1 = TryItTextBox.GetRectFromCharacterIndex(secondLineStart);
            double delta = line1.Top - line0.Top;
            if (delta > 1.0 && double.IsFinite(delta))
            {
                _cachedTryItLineHeight = delta;
                return delta;
            }
        }

        if (TryItTextBox.ExtentHeight > 0.0)
        {
            double fallback = TryItTextBox.ExtentHeight / TryItLineCount;
            _cachedTryItLineHeight = fallback;
            return fallback;
        }

        return TryItTextBox.FontSize * TryItTextBox.FontFamily.LineSpacing;
    }

    private void OnTryItPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
            return;

        double lineHeight = GetTryItLineHeight();
        if (lineHeight <= 0.0 || !double.IsFinite(lineHeight))
            return;

        int sysLines = SystemParameters.WheelScrollLines;
        int effectiveSysLines = sysLines is > 0 and <= 50 ? sysLines : 3;

        // Convert incoming delta to exact lines, honoring acceleration and smooth momentum frames
        double linesToScroll = (e.Delta / (double)AccelerationEngine.StandardWheelDelta) * effectiveSysLines;
        double pixelDelta = -linesToScroll * lineHeight;

        double maxOffset = Math.Max(0.0, TryItTextBox.ExtentHeight - TryItTextBox.ViewportHeight);
        double currentOffset = TryItTextBox.VerticalOffset;

        if (_tryItLastSetOffset is null || Math.Abs(currentOffset - _tryItLastSetOffset.Value) > 1.5)
        {
            _tryItVirtualOffset = currentOffset;
            _tryItScrollDirection = 0;
        }

        int dir = pixelDelta > 0.0 ? 1 : -1;
        if (_tryItScrollDirection != 0 && _tryItScrollDirection != dir)
        {
            _tryItVirtualOffset = currentOffset;
        }
        _tryItScrollDirection = dir;

        double nextOffset = Math.Clamp(_tryItVirtualOffset + pixelDelta, 0.0, maxOffset);
        _tryItVirtualOffset = nextOffset;
        _tryItLastSetOffset = nextOffset;
        TryItTextBox.ScrollToVerticalOffset(nextOffset);
        e.Handled = true;
    }

    private void LoadIntoControls(AppSettings settings)
    {
        _isLoading = true;
        try
        {
            LinesPerTickSlider.Value = settings.LinesPerWheelTick;
            AccelCurveSlider.Value = settings.AccelerationCurve;
            MaxAccelSlider.Value = settings.MaxAcceleration;
            SpeedThresholdSlider.Value = settings.SpeedThreshold;

            SmoothMomentumCheckBox.IsChecked = settings.EnableSmoothMomentum;
            GlideDurationSlider.Value = settings.GlideDurationMs;

            IgnoreTrackpadsCheckBox.IsChecked = settings.IgnoreTrackpads;
            SelectComboByTag(TestInputComboBox, settings.TestInputMode.ToString());

            EnabledCheckBox.IsChecked = settings.Enabled;
            LaunchAtStartupCheckBox.IsChecked = settings.LaunchAtStartup;
            HideTrayOverflowCheckBox.IsChecked = settings.HideIconInTrayOverflow;
            SelectComboByTag(ThemeComboBox, settings.Theme.ToString());

            UpdateReadoutLabels();
            UpdateDirtyState();
            UpdateTitleBarIcon(_appliedSettings.Enabled);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private TestInputMode ReadSelectedTestInputMode()
    {
        if (TestInputComboBox.SelectedItem is ComboBoxItem testItem &&
            Enum.TryParse<TestInputMode>(testItem.Tag as string, out var parsedTest))
        {
            return parsedTest;
        }
        return TestInputMode.AutoDetect;
    }

    private AppThemeMode ReadSelectedThemeMode()
    {
        if (ThemeComboBox.SelectedItem is ComboBoxItem themeItem &&
            Enum.TryParse<AppThemeMode>(themeItem.Tag as string, out var parsedTheme))
        {
            return parsedTheme;
        }
        return AppThemeMode.System;
    }

    private AppSettings ReadFromControls()
    {
        var draft = new AppSettings
        {
            LinesPerWheelTick = LinesPerTickSlider.Value,
            AccelerationCurve = AccelCurveSlider.Value,
            MaxAcceleration = MaxAccelSlider.Value,
            SpeedThreshold = (int)Math.Round(SpeedThresholdSlider.Value),
            EnableSmoothMomentum = SmoothMomentumCheckBox.IsChecked == true,
            GlideDurationMs = (int)Math.Round(GlideDurationSlider.Value),
            IgnoreTrackpads = IgnoreTrackpadsCheckBox.IsChecked == true,
            TestInputMode = ReadSelectedTestInputMode(),
            Enabled = EnabledCheckBox.IsChecked == true,
            LaunchAtStartup = LaunchAtStartupCheckBox.IsChecked == true,
            HideIconInTrayOverflow = HideTrayOverflowCheckBox.IsChecked == true,
            Theme = ReadSelectedThemeMode()
        };
        draft.Normalize();
        return draft;
    }

    private void UpdateReadoutLabels()
    {
        LinesPerTickValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{LinesPerTickSlider.Value:0.0} lines");
        AccelCurveValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{AccelCurveSlider.Value:0.00}");
        MaxAccelValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{MaxAccelSlider.Value:0.0}x");
        SpeedThresholdValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(SpeedThresholdSlider.Value)} clicks/s");
        GlideDurationValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(GlideDurationSlider.Value)} ms");
    }

    private void UpdateReadoutLabelForControl(object sender)
    {
        if (ReferenceEquals(sender, LinesPerTickSlider))
            LinesPerTickValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{LinesPerTickSlider.Value:0.0} lines");
        else if (ReferenceEquals(sender, AccelCurveSlider))
            AccelCurveValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{AccelCurveSlider.Value:0.00}");
        else if (ReferenceEquals(sender, MaxAccelSlider))
            MaxAccelValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{MaxAccelSlider.Value:0.0}x");
        else if (ReferenceEquals(sender, SpeedThresholdSlider))
            SpeedThresholdValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(SpeedThresholdSlider.Value)} clicks/s");
        else if (ReferenceEquals(sender, GlideDurationSlider))
            GlideDurationValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Round(GlideDurationSlider.Value)} ms");
    }

    private bool HasUnappliedChanges()
    {
        double lines = Math.Round(Math.Clamp(LinesPerTickSlider.Value, 1.0, 10.0), 1);
        double curve = Math.Round(Math.Clamp(AccelCurveSlider.Value, 1.00, 5.00), 2);
        double maxAccel = Math.Round(Math.Clamp(MaxAccelSlider.Value, 1.0, 12.0), 1);
        int threshold = Math.Clamp((int)Math.Round(SpeedThresholdSlider.Value), 0, 12);
        int glideMs = Math.Clamp((int)Math.Round(GlideDurationSlider.Value), 0, 300);

        return Math.Abs(lines - _appliedSettings.LinesPerWheelTick) >= 0.001
            || Math.Abs(curve - _appliedSettings.AccelerationCurve) >= 0.001
            || Math.Abs(maxAccel - _appliedSettings.MaxAcceleration) >= 0.001
            || threshold != _appliedSettings.SpeedThreshold
            || (SmoothMomentumCheckBox.IsChecked == true) != _appliedSettings.EnableSmoothMomentum
            || glideMs != _appliedSettings.GlideDurationMs
            || (IgnoreTrackpadsCheckBox.IsChecked == true) != _appliedSettings.IgnoreTrackpads
            || ReadSelectedTestInputMode() != _appliedSettings.TestInputMode
            || (EnabledCheckBox.IsChecked == true) != _appliedSettings.Enabled
            || (LaunchAtStartupCheckBox.IsChecked == true) != _appliedSettings.LaunchAtStartup
            || (HideTrayOverflowCheckBox.IsChecked == true) != _appliedSettings.HideIconInTrayOverflow
            || ReadSelectedThemeMode() != _appliedSettings.Theme;
    }

    private void UpdateDirtyState()
    {
        bool isDirty = HasUnappliedChanges();
        UnappliedChangesText.Visibility = isDirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnControlValueChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || !IsLoaded) return;
        UpdateReadoutLabelForControl(sender);
        UpdateDirtyState();
    }

    private void OnThemeComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || !IsLoaded) return;

        if (ThemeComboBox.SelectedItem is ComboBoxItem item &&
            Enum.TryParse<AppThemeMode>(item.Tag as string, out var previewTheme))
        {
            ThemeManager.ApplyWpfTheme(previewTheme);
        }

        UpdateDirtyState();
    }

    private void ApplyDraft()
    {
        AppSettings draft = ReadFromControls();
        draft.CopyTo(_appliedSettings);
        _applyCallback(draft);
        UpdateDirtyState();
        UpdateTitleBarIcon(_appliedSettings.Enabled);
    }

    private void OnRestoreDefaultsClicked(object sender, RoutedEventArgs e)
    {
        bool confirmed = ConfirmDialog.Show(
            this,
            "Restore defaults",
            "Reset all settings to their default values?\nYou can still press Cancel afterwards to discard changes.",
            "Restore");

        if (!confirmed)
            return;

        var defaults = AppSettings.CreateDefaults();
        LoadIntoControls(defaults);
        ThemeManager.ApplyWpfTheme(defaults.Theme);
    }

    private void OnApplyClicked(object sender, RoutedEventArgs e)
    {
        ApplyDraft();
    }

    private void OnOkClicked(object sender, RoutedEventArgs e)
    {
        ApplyDraft();
        _closingWithApply = true;
        Close();
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        // Revert any live previewed theme back to applied theme
        ThemeManager.ApplyWpfTheme(_appliedSettings.Theme);
        Close();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        ThemeManager.ApplyWpfTheme(_appliedSettings.Theme);
        Close();
    }
}
