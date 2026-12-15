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

internal partial class MainWindow : Window
{
    private const int TryItLineCount = 200;
    private static readonly string TryItSampleText = BuildTryItSampleText();

    private readonly AppSettings _appliedSettings;
    private readonly Action<AppSettings> _applyCallback;
    private readonly Action _applyPendingInputStatusAction;
    private readonly ScrollChangedEventHandler _tryItScrollChangedHandler;
    private readonly object _inputObservationLock = new();
    private bool _isLoading;
    private bool _closingWithApply;
    private volatile bool _isClosed;
    private ScrollInputObservation _pendingInputObservation;
    private bool _inputStatusUpdateQueued;
    private double _cachedTryItLineHeight;
    private double _tryItVirtualOffset;
    private double? _tryItLastSetOffset;
    private TestInputMode _selectedTestInputMode;
    private AppThemeMode _selectedThemeMode;
    private bool _hasCenteredAfterLoad;

    public MainWindow(AppSettings currentSettings, Action<AppSettings> applyCallback)
    {
        ArgumentNullException.ThrowIfNull(currentSettings);
        ArgumentNullException.ThrowIfNull(applyCallback);

        _appliedSettings = currentSettings.Clone();
        _appliedSettings.Normalize();
        _applyCallback = applyCallback;
        _applyPendingInputStatusAction = ApplyPendingInputStatus;
        _tryItScrollChangedHandler = OnTryItScrollChanged;

        InitializeComponent();
        TryItTextBox.AddHandler(ScrollViewer.ScrollChangedEvent, _tryItScrollChangedHandler);
        PopulateTryItLines();
        LoadIntoControls(_appliedSettings);
        Loaded += OnWindowLoaded;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        if (_hasCenteredAfterLoad || _isClosed)
            return;

        _hasCenteredAfterLoad = true;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            CenterOnMonitorWorkArea(hwnd, useCursorMonitor: false);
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
        Loaded -= OnWindowLoaded;
        TryItTextBox.RemoveHandler(ScrollViewer.ScrollChangedEvent, _tryItScrollChangedHandler);
        if (Application.Current is { } app && ReferenceEquals(app.MainWindow, this))
            app.MainWindow = null;
        base.OnClosed(e);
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

            CenterOnMonitorWorkArea(hwnd, useCursorMonitor: true);
        }
    }

    private void CenterOnMonitorWorkArea(IntPtr hwnd, bool useCursorMonitor)
    {
        IntPtr hMonitor = IntPtr.Zero;
        if (!useCursorMonitor)
            hMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);

        if (hMonitor == IntPtr.Zero && NativeMethods.GetCursorPos(out var cursorPx))
            hMonitor = NativeMethods.MonitorFromPoint(cursorPx, NativeMethods.MONITOR_DEFAULTTONEAREST);

        if (hMonitor == IntPtr.Zero)
            return;

        var source = PresentationSource.FromVisual(this);
        double fallbackScale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        NativeMethods.GetMonitorWorkAreaAndScale(hMonitor, fallbackScale, out var workAreaPx, out double scale);

        int workW = Math.Max(1, workAreaPx.Right - workAreaPx.Left);
        int workH = Math.Max(1, workAreaPx.Bottom - workAreaPx.Top);
        double maxHeightDip = Math.Max(240.0, workH / scale);
        if (Math.Abs(MaxHeight - maxHeightDip) > 0.5)
            MaxHeight = maxHeightDip;

        double widthDip = ActualWidth > 0 ? ActualWidth : (double.IsFinite(Width) ? Width : 620.0);
        double heightDip = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        if (heightDip <= 0)
        {
            Measure(new Size(widthDip, maxHeightDip));
            heightDip = DesiredSize.Height > 0 ? DesiredSize.Height : Math.Min(640.0, maxHeightDip);
        }
        heightDip = Math.Min(heightDip, maxHeightDip);

        int widthPx = Math.Max(1, (int)Math.Ceiling(widthDip * scale));
        int heightPx = Math.Max(1, (int)Math.Ceiling(heightDip * scale));

        int leftPx = workAreaPx.Left + Math.Max(0, (workW - widthPx) / 2);
        int topPx = workAreaPx.Top + Math.Max(0, (workH - heightPx) / 2);

        _ = NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            leftPx,
            topPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    public void SyncAppliedSettings(AppSettings updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        updated.CopyTo(_appliedSettings);
        _appliedSettings.Normalize();
        LoadIntoControls(_appliedSettings);
    }

    public void UpdateLastInput(ScrollInputObservation observation)
    {
        if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        lock (_inputObservationLock)
        {
            _pendingInputObservation = observation;
            if (_inputStatusUpdateQueued)
                return;
            _inputStatusUpdateQueued = true;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, _applyPendingInputStatusAction);
    }

    private void ApplyPendingInputStatus()
    {
        ScrollInputObservation observation;
        lock (_inputObservationLock)
        {
            _inputStatusUpdateQueued = false;
            observation = _pendingInputObservation;
        }

        if (_isClosed)
            return;

        LastInputText.Text = observation.IsIgnored
            ? string.Create(CultureInfo.InvariantCulture, $"Last input: Trackpad (ignored, {observation.LinesScrolled:0.0} lines)")
            : observation.IsTrackpad
                ? string.Create(CultureInfo.InvariantCulture, $"Last input: Trackpad ({observation.Multiplier:0.0}x, {observation.LinesScrolled:0.0} lines)")
                : string.Create(CultureInfo.InvariantCulture, $"Last input: External mouse ({observation.Multiplier:0.0}x, {observation.LinesScrolled:0.0} lines)");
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

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            IntPtr hMonitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero)
            {
                NativeMethods.GetMonitorWorkAreaAndScale(hMonitor, newDpi.DpiScaleY, out var workAreaPx, out double scale);
                int workH = Math.Max(1, workAreaPx.Bottom - workAreaPx.Top);
                MaxHeight = Math.Max(240.0, workH / scale);
            }
        }
    }

    private void PopulateTryItLines()
    {
        TryItTextBox.Text = TryItSampleText;
        _cachedTryItLineHeight = 0.0;
        _tryItVirtualOffset = 0.0;
        _tryItLastSetOffset = null;
    }

    private static string BuildTryItSampleText()
    {
        var sb = new StringBuilder(12000);
        for (int i = 1; i <= TryItLineCount; i++)
        {
            if (i > 1) sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"Line {i} - the quick brown fox jumps over the lazy dog");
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

    private void OnTryItScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0.0 && e.ExtentHeightChange == 0.0)
            return;

        if (_tryItLastSetOffset is not double lastSet ||
            Math.Abs(e.VerticalOffset - lastSet) > 1.5 ||
            e.ExtentHeightChange != 0.0)
        {
            _tryItVirtualOffset = e.VerticalOffset;
            _tryItLastSetOffset = null;
        }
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

        if (_tryItLastSetOffset is null)
        {
            _tryItVirtualOffset = TryItTextBox.VerticalOffset;
        }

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
            InvertScrollCheckBox.IsChecked = settings.InvertScroll;

            SmoothMomentumCheckBox.IsChecked = settings.EnableSmoothMomentum;
            GlideDurationSlider.Value = settings.GlideDurationMs;

            IgnoreTrackpadsCheckBox.IsChecked = settings.IgnoreTrackpads;
            SelectComboByTag(TestInputComboBox, settings.TestInputMode.ToString());
            _selectedTestInputMode = settings.TestInputMode;

            EnabledCheckBox.IsChecked = settings.Enabled;
            LaunchAtStartupCheckBox.IsChecked = settings.LaunchAtStartup;
            HideTrayOverflowCheckBox.IsChecked = settings.HideIconInTrayOverflow;
            SelectComboByTag(ThemeComboBox, settings.Theme.ToString());
            _selectedThemeMode = settings.Theme;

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
            InvertScroll = InvertScrollCheckBox.IsChecked == true,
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
        else if (ReferenceEquals(sender, TestInputComboBox))
            _selectedTestInputMode = ReadSelectedTestInputMode();
    }

    private bool HasUnappliedChanges()
    {
        double linesVal = LinesPerTickSlider.Value;
        double curveVal = AccelCurveSlider.Value;
        double maxAccelVal = MaxAccelSlider.Value;
        double threshVal = SpeedThresholdSlider.Value;
        double glideVal = GlideDurationSlider.Value;

        double lines = double.IsFinite(linesVal) ? Math.Round(Math.Clamp(linesVal, 1.0, 10.0), 1) : 1.0;
        double curve = double.IsFinite(curveVal) ? Math.Round(Math.Clamp(curveVal, 1.00, 5.00), 2) : 2.10;
        double maxAccel = double.IsFinite(maxAccelVal) ? Math.Round(Math.Clamp(maxAccelVal, 1.0, 12.0), 1) : 6.0;
        int threshold = double.IsFinite(threshVal) ? Math.Clamp((int)Math.Round(threshVal), 0, 12) : 3;
        int glideMs = double.IsFinite(glideVal) ? Math.Clamp((int)Math.Round(glideVal), 0, 300) : 200;

        return Math.Abs(lines - _appliedSettings.LinesPerWheelTick) >= 0.001
            || Math.Abs(curve - _appliedSettings.AccelerationCurve) >= 0.001
            || Math.Abs(maxAccel - _appliedSettings.MaxAcceleration) >= 0.001
            || threshold != _appliedSettings.SpeedThreshold
            || (InvertScrollCheckBox.IsChecked == true) != _appliedSettings.InvertScroll
            || (SmoothMomentumCheckBox.IsChecked == true) != _appliedSettings.EnableSmoothMomentum
            || glideMs != _appliedSettings.GlideDurationMs
            || (IgnoreTrackpadsCheckBox.IsChecked == true) != _appliedSettings.IgnoreTrackpads
            || _selectedTestInputMode != _appliedSettings.TestInputMode
            || (EnabledCheckBox.IsChecked == true) != _appliedSettings.Enabled
            || (LaunchAtStartupCheckBox.IsChecked == true) != _appliedSettings.LaunchAtStartup
            || (HideTrayOverflowCheckBox.IsChecked == true) != _appliedSettings.HideIconInTrayOverflow
            || _selectedThemeMode != _appliedSettings.Theme;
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
            _selectedThemeMode = previewTheme;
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
        Close();
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
