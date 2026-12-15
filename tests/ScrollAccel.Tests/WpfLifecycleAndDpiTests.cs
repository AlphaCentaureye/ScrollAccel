using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ScrollAccel.Controls;
using ScrollAccel.Models;
using ScrollAccel.Services;
using ScrollAccel.Tray;
using Xunit;

namespace ScrollAccel.Tests;

internal static class StaTestHost
{
    private static readonly object InitLock = new();
    private static Dispatcher? _dispatcher;

    public static void Run(Action action)
    {
        Dispatcher dispatcher = EnsureDispatcher();
        Exception? captured = null;

        dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        if (captured is not null)
            ExceptionDispatchInfo.Capture(captured).Throw();
    }

    private static Dispatcher EnsureDispatcher()
    {
        lock (InitLock)
        {
            if (_dispatcher is not null)
                return _dispatcher;

            using var ready = new ManualResetEventSlim(false);
            Dispatcher? created = null;

            var thread = new Thread(() =>
            {
                if (Application.Current is null)
                {
                    var app = new Application
                    {
                        ShutdownMode = ShutdownMode.OnExplicitShutdown
                    };
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/ScrollAccel;component/Themes/DarkTheme.xaml", UriKind.Absolute)
                    });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/ScrollAccel;component/Themes/Controls.xaml", UriKind.Absolute)
                    });
                }

                created = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "ScrollAccel.StaTestHost"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();

            _dispatcher = created!;
            return _dispatcher;
        }
    }
}

public sealed class WpfLifecycleAndDpiTests
{
    [Fact]
    public void ThemeManager_SwitchingModes_DoesNotDuplicateThemeDictionaries()
    {
        StaTestHost.Run(() =>
        {
            try
            {
                ThemeManager.ApplyWpfTheme(AppThemeMode.Dark);
                ThemeManager.ApplyWpfTheme(AppThemeMode.Light);
                ThemeManager.ApplyWpfTheme(AppThemeMode.Light);
                ThemeManager.ApplyWpfTheme(AppThemeMode.Dark);
                ThemeManager.ApplyWpfTheme(AppThemeMode.System);

                var merged = Application.Current.Resources.MergedDictionaries;
                int themeDictCount = merged.Count(d =>
                    d.Source?.OriginalString is string s &&
                    (s.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
                     s.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

                Assert.Equal(1, themeDictCount);
            }
            finally
            {
                ThemeManager.ApplyWpfTheme(AppThemeMode.Dark);
            }
        });
    }

    [Fact]
    public void TrayContextMenuWindow_ComputePositionPx_HandlesNegativeMonitorAndSubmenuFlip()
    {
        // Secondary monitor to the left of primary: [-1920, 0] .. [0, 1080]
        var leftMonitorWork = new NativeMethods.RECT { Left = -1920, Top = 0, Right = 0, Bottom = 1040 };

        // Anchor near bottom-right corner of left monitor -> flips left and up, clamped inside [-1920, 0]
        var (leftPx, topPx) = TrayContextMenuWindow.ComputePositionPx(
            anchorPx: new NativeMethods.POINT { X = -20, Y = 1030 },
            parentRectPx: null,
            workAreaPx: leftMonitorWork,
            widthPx: 220,
            heightPx: 260,
            scale: 1.5);

        Assert.Equal(-240, leftPx);
        Assert.Equal(770, topPx);

        // Submenu flips to left side of parent when parent is near right edge of work area
        var parentNearRight = new NativeMethods.RECT { Left = -240, Top = 400, Right = -20, Bottom = 660 };
        var (subLeft, subTop) = TrayContextMenuWindow.ComputePositionPx(
            anchorPx: new NativeMethods.POINT { X = -240, Y = 520 },
            parentRectPx: parentNearRight,
            workAreaPx: leftMonitorWork,
            widthPx: 140,
            heightPx: 110,
            scale: 1.5);

        // overlapX = round(2 * 1.5) = 3, offsetY = round(4 * 1.5) = 6
        Assert.Equal(-240 - 140 + 3, subLeft);
        Assert.Equal(520 - 6, subTop);
    }

    [Fact]
    public void TrayContextMenuWindow_ShowCloseAndKeyboardNavigation_CleanlyClosesTree()
    {
        StaTestHost.Run(() =>
        {
            bool clicked = false;
            var entries = new TrayMenuEntry[]
            {
                new() { Text = "Settings...", IsBold = true, OnClick = () => clicked = true },
                new() { IsSeparator = true },
                new()
                {
                    Text = "Theme",
                    SubmenuItems =
                    [
                        new() { Text = "Dark", IsChecked = true },
                        new() { Text = "Light" }
                    ]
                }
            };

            var menu = new TrayContextMenuWindow(entries, isDark: true);
            try
            {
                menu.ShowAtCursor();

                var downArgs = new KeyEventArgs(
                    Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(menu)!,
                    0,
                    Key.Down)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                };
                menu.RaiseEvent(downArgs);
                Assert.True(downArgs.Handled);

                var enterArgs = new KeyEventArgs(
                    Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(menu)!,
                    0,
                    Key.Enter)
                {
                    RoutedEvent = UIElement.PreviewKeyDownEvent
                };
                menu.RaiseEvent(enterArgs);

                Assert.True(clicked);
                Assert.False(menu.IsVisible);
            }
            finally
            {
                menu.CloseMenuTree();
            }
        });
    }

    [Fact]
    public void TrayIconService_CreateUpdateAndDispose_IsIdempotent()
    {
        StaTestHost.Run(() =>
        {
            var settings = AppSettings.CreateDefaults();
            using var service = new TrayIconService(settings);

            settings.Enabled = false;
            settings.Theme = AppThemeMode.Light;
            service.UpdateState(settings);

            settings.Enabled = true;
            settings.Theme = AppThemeMode.Dark;
            service.UpdateState(settings);

            service.Dispose();
            service.Dispose();

            // Post-dispose UpdateState must be a safe no-op
            service.UpdateState(settings);
        });
    }

    [Fact]
    public void MainWindow_UpdateLastInput_CoalescesAndIgnoresPostClose()
    {
        StaTestHost.Run(() =>
        {
            var settings = AppSettings.CreateDefaults();
            var window = new MainWindow(settings, _ => { });
            try
            {
                window.Show();

                window.UpdateLastInput(new ScrollInputObservation(IsTrackpad: false, IsIgnored: false, Multiplier: 2.5, LinesScrolled: 3.2));
                window.UpdateLastInput(new ScrollInputObservation(IsTrackpad: true, IsIgnored: true, Multiplier: 1.0, LinesScrolled: 1.5));

                // Drain background dispatcher queue so coalesced update runs
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

                var lastInputText = (TextBlock)window.FindName("LastInputText")!;
                Assert.Contains("Trackpad (ignored", lastInputText.Text, StringComparison.Ordinal);
            }
            finally
            {
                window.Close();
            }

            // Must not throw or enqueue after Close
            window.UpdateLastInput(new ScrollInputObservation(IsTrackpad: false, IsIgnored: false, Multiplier: 3.0, LinesScrolled: 4.0));
        });
    }

    [Fact]
    public void MainWindow_SyncAppliedSettingsAndOnClosingRevert_WorkCorrectly()
    {
        StaTestHost.Run(() =>
        {
            try
            {
                ThemeManager.ApplyWpfTheme(AppThemeMode.Dark);
                var settings = AppSettings.CreateDefaults();
                settings.Theme = AppThemeMode.Dark;

                var window = new MainWindow(settings, _ => { });
                window.Show();

                // SyncAppliedSettings updates UI without marking dirty
                var synced = settings.Clone();
                synced.Enabled = false;
                window.SyncAppliedSettings(synced);

                var unappliedText = (TextBlock)window.FindName("UnappliedChangesText")!;
                Assert.Equal(Visibility.Collapsed, unappliedText.Visibility);

                // Previewing Light theme marks dirty and changes theme, then Cancel/Close reverts to Dark
                var themeCombo = (ComboBox)window.FindName("ThemeComboBox")!;
                themeCombo.SelectedIndex = 2; // Light
                Assert.Equal(Visibility.Visible, unappliedText.Visibility);

                window.Close();

                bool hasDarkAfterClose = Application.Current.Resources.MergedDictionaries.Any(d =>
                    d.Source?.OriginalString?.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) == true);
                Assert.True(hasDarkAfterClose);
            }
            finally
            {
                ThemeManager.ApplyWpfTheme(AppThemeMode.Dark);
            }
        });
    }

    [Fact]
    public void ConfirmDialog_NullOwnerThrows_AndSetsExpectedContent()
    {
        StaTestHost.Run(() =>
        {
            Assert.Throws<ArgumentNullException>(() => ConfirmDialog.Show(null!, "Title", "Message", "OK"));

            var dialog = new ConfirmDialog("Restore defaults", "Reset all?", "Restore");
            Assert.Equal("Restore defaults", dialog.Title);
            dialog.Close();
        });
    }

    [Fact]
    public void AccelerationGraphControl_RenderAtMultipleDpisAndNonFiniteParams_Succeeds()
    {
        StaTestHost.Run(() =>
        {
            var graph = new AccelerationGraphControl
            {
                Width = 540,
                Height = 160,
                AccelerationCurve = double.NaN,
                MaxAcceleration = double.PositiveInfinity,
                SpeedThreshold = 3.0
            };

            double[] dpiScales = [1.0, 1.5, 2.0];
            foreach (double scale in dpiScales)
            {
                VisualTreeHelper.SetRootDpi(graph, new DpiScale(scale, scale));
                graph.Measure(new Size(540, 160));
                graph.Arrange(new Rect(0, 0, 540, 160));

                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    (int)(540 * scale),
                    (int)(160 * scale),
                    96 * scale,
                    96 * scale,
                    PixelFormats.Pbgra32);
                rtb.Render(graph);
                Assert.True(rtb.PixelWidth > 0);
            }
        });
    }

    [Fact]
    public void AppIconHelper_GetTitleBarIconAndCreateSmallTrayIcon_Succeed()
    {
        StaTestHost.Run(() =>
        {
            var enabledImg = AppIconHelper.GetTitleBarIcon(enabled: true);
            var disabledImg = AppIconHelper.GetTitleBarIcon(enabled: false);
            Assert.NotNull(enabledImg);
            Assert.NotNull(disabledImg);
            Assert.True(enabledImg.IsFrozen);
            Assert.True(disabledImg.IsFrozen);

            IntPtr hEnabled = AppIconHelper.CreateSmallTrayIcon(enabled: true, dpi: 144);
            IntPtr hDisabled = AppIconHelper.CreateSmallTrayIcon(enabled: false, dpi: 144);
            try
            {
                Assert.NotEqual(IntPtr.Zero, hEnabled);
                Assert.NotEqual(IntPtr.Zero, hDisabled);
            }
            finally
            {
                if (hEnabled != IntPtr.Zero) NativeMethods.DestroyIcon(hEnabled);
                if (hDisabled != IntPtr.Zero) NativeMethods.DestroyIcon(hDisabled);
            }
        });
    }
}
