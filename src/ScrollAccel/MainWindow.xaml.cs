using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using ScrollAccel.Models;
using ScrollAccel.Services;

namespace ScrollAccel;

public partial class MainWindow : Window
{
    private readonly AppSettings _appliedSettings;
    private readonly Action<AppSettings> _applyCallback;
    private bool _isLoading;
    private bool _closingWithApply;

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
    }

    public void UpdateLastInput(string status)
    {
        // Always defer UI update below normal input priority so WH_MOUSE_LL returns immediately
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => LastInputText.Text = $"Last input: {status}");
    }

    private void PopulateTryItLines()
    {
        var sb = new StringBuilder(3600);
        for (int i = 1; i <= 60; i++)
        {
            if (i > 1) sb.AppendLine();
            sb.Append($"Line {i} - the quick brown fox jumps over the lazy dog");
        }
        TryItTextBox.Text = sb.ToString();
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

    private AppSettings ReadFromControls()
    {
        var testMode = TestInputMode.AutoDetect;
        if (TestInputComboBox.SelectedItem is ComboBoxItem testItem &&
            Enum.TryParse<TestInputMode>(testItem.Tag as string, out var parsedTest))
        {
            testMode = parsedTest;
        }

        var themeMode = AppThemeMode.System;
        if (ThemeComboBox.SelectedItem is ComboBoxItem themeItem &&
            Enum.TryParse<AppThemeMode>(themeItem.Tag as string, out var parsedTheme))
        {
            themeMode = parsedTheme;
        }

        var draft = new AppSettings
        {
            LinesPerWheelTick = LinesPerTickSlider.Value,
            AccelerationCurve = AccelCurveSlider.Value,
            MaxAcceleration = MaxAccelSlider.Value,
            SpeedThreshold = (int)Math.Round(SpeedThresholdSlider.Value),
            EnableSmoothMomentum = SmoothMomentumCheckBox.IsChecked == true,
            GlideDurationMs = (int)Math.Round(GlideDurationSlider.Value),
            IgnoreTrackpads = IgnoreTrackpadsCheckBox.IsChecked == true,
            TestInputMode = testMode,
            Enabled = EnabledCheckBox.IsChecked == true,
            LaunchAtStartup = LaunchAtStartupCheckBox.IsChecked == true,
            HideIconInTrayOverflow = HideTrayOverflowCheckBox.IsChecked == true,
            Theme = themeMode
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

    private void UpdateDirtyState()
    {
        AppSettings draft = ReadFromControls();
        bool isDirty = !draft.Equals(_appliedSettings);
        UnappliedChangesText.Visibility = isDirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnControlValueChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoading || !IsLoaded) return;
        UpdateReadoutLabels();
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
    }

    private void OnRestoreDefaultsClicked(object sender, RoutedEventArgs e)
    {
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
