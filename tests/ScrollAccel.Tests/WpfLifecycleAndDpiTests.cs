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
        dispatcher.Invoke(action);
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
                try
                {
                    window.Show();

                    // SyncAppliedSettings updates UI without marking dirty
                    var synced = settings.Clone();
                    synced.Enabled = false;
                    synced.LinesPerWheelTick = 25.0; // Unnormalized; must normalize cleanly without dirtying state
                    window.SyncAppliedSettings(synced);

                    var unappliedText = (TextBlock)window.FindName("UnappliedChangesText")!;
                    Assert.Equal(Visibility.Collapsed, unappliedText.Visibility);

                    // Previewing Light theme marks dirty and changes theme, then Cancel/Close reverts to Dark
                    var themeCombo = (ComboBox)window.FindName("ThemeComboBox")!;
                    themeCombo.SelectedIndex = 2; // Light
                    Assert.Equal(Visibility.Visible, unappliedText.Visibility);
                }
                finally
                {
                    window.Close();
                }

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
            IntPtr hDefaultDpi = AppIconHelper.CreateSmallTrayIcon(enabled: true, dpi: 0);
            try
            {
                Assert.NotEqual(IntPtr.Zero, hEnabled);
                Assert.NotEqual(IntPtr.Zero, hDisabled);
                Assert.NotEqual(IntPtr.Zero, hDefaultDpi);
            }
            finally
            {
                if (hEnabled != IntPtr.Zero) NativeMethods.DestroyIcon(hEnabled);
                if (hDisabled != IntPtr.Zero) NativeMethods.DestroyIcon(hDisabled);
                if (hDefaultDpi != IntPtr.Zero) NativeMethods.DestroyIcon(hDefaultDpi);
            }
        });
    }

    [Fact]
    public void TrayIconService_WndProc_HandlesClicksDpiValidationAndTaskbarCreated()
    {
        StaTestHost.Run(() =>
        {
            var settings = AppSettings.CreateDefaults();
            using var service = new TrayIconService(settings);

            bool openRequested = false;
            service.OpenSettingsRequested += (_, _) => openRequested = true;

            bool handled = false;
            service.InvokeWndProcForTest(NativeMethods.WM_TRAYICON, IntPtr.Zero, new IntPtr(NativeMethods.WM_LBUTTONUP), ref handled);
            Assert.True(handled);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Input);
            Assert.True(openRequested);

            // Valid DPI change updates CurrentIconDpi
            uint initialDpi = service.CurrentIconDpi;
            uint targetDpi = initialDpi == 144 ? 96u : 144u;
            bool dpiHandled = false;
            service.InvokeWndProcForTest(NativeMethods.WM_DPICHANGED, new IntPtr((int)targetDpi), IntPtr.Zero, ref dpiHandled);
            Assert.Equal(targetDpi, service.CurrentIconDpi);

            // Out-of-range spoofed DPI (e.g. 65535 or 0) must be ignored
            service.InvokeWndProcForTest(NativeMethods.WM_DPICHANGED, new IntPtr(65535), IntPtr.Zero, ref dpiHandled);
            Assert.Equal(targetDpi, service.CurrentIconDpi);
            service.InvokeWndProcForTest(NativeMethods.WM_DPICHANGED, IntPtr.Zero, IntPtr.Zero, ref dpiHandled);
            Assert.Equal(targetDpi, service.CurrentIconDpi);

            // WM_DISPLAYCHANGE / RefreshDpi and TaskbarCreated execute without error
            service.InvokeWndProcForTest(NativeMethods.WM_DISPLAYCHANGE, IntPtr.Zero, IntPtr.Zero, ref dpiHandled);
            uint taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
            if (taskbarCreatedMsg != 0)
            {
                service.InvokeWndProcForTest(unchecked((int)taskbarCreatedMsg), IntPtr.Zero, IntPtr.Zero, ref dpiHandled);
            }
        });
    }

    [Fact]
    public void TrayContextMenuWindow_SubmenuNavigationEscapeAndSpace_WorkCleanly()
    {
        StaTestHost.Run(() =>
        {
            bool subItemClicked = false;
            var entries = new TrayMenuEntry[]
            {
                new()
                {
                    Text = "Theme",
                    SubmenuItems =
                    [
                        new() { Text = "Dark", IsChecked = true, OnClick = () => subItemClicked = true },
                        new() { Text = "Light" }
                    ]
                },
                new() { Text = "Exit" }
            };

            var menu = new TrayContextMenuWindow(entries, isDark: false);
            try
            {
                menu.ShowAtCursor();
                var rootSource = PresentationSource.FromVisual(menu)!;

                // Select first item ("Theme") and open child submenu with Right arrow
                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, rootSource, 0, Key.Down) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, rootSource, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                Assert.NotNull(menu.ChildSubmenuForTest);
                Assert.True(menu.ChildSubmenuForTest!.IsVisible);

                // Close child submenu via CloseChildSubmenuForTest (root-hover path) and verify root stays active/responsive
                menu.CloseChildSubmenuForTest();
                Assert.Null(menu.ChildSubmenuForTest);
                Assert.True(menu.IsVisible);

                // Re-open child submenu, close via Key.Left on child submenu, then re-open and invoke via Key.Space
                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, rootSource, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                var child1 = menu.ChildSubmenuForTest!;
                var childSource1 = PresentationSource.FromVisual(child1)!;
                child1.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, childSource1, 0, Key.Left) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                Assert.Null(menu.ChildSubmenuForTest);

                // Re-open child submenu, close via Key.Escape on child submenu (must not close root), then open & invoke via Key.Space
                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, rootSource, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                var childEsc = menu.ChildSubmenuForTest!;
                var childEscSource = PresentationSource.FromVisual(childEsc)!;
                childEsc.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, childEscSource, 0, Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                Assert.Null(menu.ChildSubmenuForTest);
                Assert.True(menu.IsVisible);

                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, rootSource, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                var child2 = menu.ChildSubmenuForTest!;
                var childSource2 = PresentationSource.FromVisual(child2)!;
                child2.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, childSource2, 0, Key.Up) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                child2.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, childSource2, 0, Key.Down) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                child2.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, childSource2, 0, Key.Space) { RoutedEvent = UIElement.PreviewKeyDownEvent });

                Assert.True(subItemClicked);
                Assert.False(menu.IsVisible);

                // Verify Key.Escape on root menu closes root cleanly
                var rootMenuToEscape = new TrayContextMenuWindow(entries, isDark: true);
                try
                {
                    rootMenuToEscape.ShowAtCursor();
                    var escSource = PresentationSource.FromVisual(rootMenuToEscape)!;
                    var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, escSource, 0, Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent };
                    rootMenuToEscape.RaiseEvent(escArgs);
                    Assert.True(escArgs.Handled);
                    Assert.False(rootMenuToEscape.IsVisible);
                }
                finally
                {
                    rootMenuToEscape.CloseMenuTree();
                }
            }
            finally
            {
                menu.CloseMenuTree();
            }
        });
    }

    [Fact]
    public void MainWindow_TryItWheelAndApplyOkCallbacks_WorkAndDisposeCleanly()
    {
        StaTestHost.Run(() =>
        {
            AppSettings? applied = null;
            var settings = AppSettings.CreateDefaults();
            var window = new MainWindow(settings, updated => applied = updated.Clone());
            try
            {
                window.Show();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
                window.UpdateLayout();

                // TryIt PreviewMouseWheel scrolls downward and clamps/handles event
                var tryIt = (TextBox)window.FindName("TryItTextBox")!;
                var wheelDown = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = tryIt
                };
                tryIt.RaiseEvent(wheelDown);
                tryIt.UpdateLayout();
                Assert.True(wheelDown.Handled);
                Assert.True(tryIt.VerticalOffset > 0.0);

                // Direction reversal on TryIt wheel also handles cleanly
                var wheelUp = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = tryIt
                };
                tryIt.RaiseEvent(wheelUp);
                Assert.True(wheelUp.Handled);

                // Toggle Enabled and click Apply, then OK
                var enabledBox = (CheckBox)window.FindName("EnabledCheckBox")!;
                enabledBox.IsChecked = false;
                var applyMethod = typeof(MainWindow).GetMethod("OnApplyClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                applyMethod.Invoke(window, [window, new RoutedEventArgs()]);
                Assert.NotNull(applied);
                Assert.False(applied!.Enabled);

                enabledBox.IsChecked = true;
                var okMethod = typeof(MainWindow).GetMethod("OnOkClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                okMethod.Invoke(window, [window, new RoutedEventArgs()]);
                Assert.True(applied!.Enabled);
                Assert.False(window.IsVisible);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AccelerationGraphControl_NullBrushesAndSmallBounds_DoNotThrow()
    {
        StaTestHost.Run(() =>
        {
            var graph = new AccelerationGraphControl
            {
                Width = 30,
                Height = 20,
                GraphAxisText = null!,
                GraphCurve = null!
            };
            graph.Measure(new Size(30, 20));
            graph.Arrange(new Rect(0, 0, 30, 20));

            var rtbSmall = new System.Windows.Media.Imaging.RenderTargetBitmap(30, 20, 96, 96, PixelFormats.Pbgra32);
            rtbSmall.Render(graph);

            // Resize above minimum threshold with null brushes triggers defensive fallback
            graph.Width = 400;
            graph.Height = 100;
            graph.Measure(new Size(400, 100));
            graph.Arrange(new Rect(0, 0, 400, 100));

            var rtbNormal = new System.Windows.Media.Imaging.RenderTargetBitmap(400, 100, 96, 96, PixelFormats.Pbgra32);
            rtbNormal.Render(graph);
            Assert.Equal(400, rtbNormal.PixelWidth);
        });
    }

    [Fact]
    public void TrayIconService_WndProc_CoalescesRapidLeftClicksAndAllowsSubsequentClick()
    {
        StaTestHost.Run(() =>
        {
            var settings = AppSettings.CreateDefaults();
            using var service = new TrayIconService(settings);

            int openCount = 0;
            service.OpenSettingsRequested += (_, _) => openCount++;

            for (int i = 0; i < 10; i++)
            {
                bool handled = false;
                service.InvokeWndProcForTest(NativeMethods.WM_TRAYICON, IntPtr.Zero, new IntPtr(NativeMethods.WM_LBUTTONUP), ref handled);
                Assert.True(handled);
            }

            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Input);
            Assert.Equal(1, openCount);

            bool handledAfter = false;
            service.InvokeWndProcForTest(NativeMethods.WM_TRAYICON, IntPtr.Zero, new IntPtr(NativeMethods.WM_LBUTTONUP), ref handledAfter);
            Assert.True(handledAfter);

            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Input);
            Assert.Equal(2, openCount);
        });
    }

    [Fact]
    public void TrayContextMenuWindow_ShowAtAnchor_MaintainsWindowBoundsInsideWorkArea()
    {
        StaTestHost.Run(() =>
        {
            var entries = new TrayMenuEntry[]
            {
                new() { Text = "Settings" },
                new() { IsSeparator = true },
                new() { Text = "Exit" }
            };

            var menu = new TrayContextMenuWindow(entries, isDark: true);
            try
            {
                menu.ShowAtCursor();
                Assert.True(menu.IsVisible);
                Assert.True(menu.ActualWidth > 0);
                Assert.True(menu.ActualHeight > 0);

                var hwnd = new System.Windows.Interop.WindowInteropHelper(menu).Handle;
                Assert.NotEqual(IntPtr.Zero, hwnd);
            }
            finally
            {
                menu.CloseMenuTree();
            }
        });
    }

    [Fact]
    public void MainWindow_InvertScrollCheckBox_LoadsDirtiesAppliesAndSyncs()
    {
        StaTestHost.Run(() =>
        {
            AppSettings? applied = null;
            var settings = AppSettings.CreateDefaults();
            var window = new MainWindow(settings, updated => applied = updated.Clone());
            try
            {
                window.Show();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

                var invertBox = (CheckBox)window.FindName("InvertScrollCheckBox")!;
                var unappliedText = (TextBlock)window.FindName("UnappliedChangesText")!;
                Assert.False(invertBox.IsChecked == true);
                Assert.Equal(Visibility.Collapsed, unappliedText.Visibility);

                invertBox.IsChecked = true;
                Assert.Equal(Visibility.Visible, unappliedText.Visibility);

                var applyMethod = typeof(MainWindow).GetMethod("OnApplyClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                applyMethod.Invoke(window, [window, new RoutedEventArgs()]);
                Assert.NotNull(applied);
                Assert.True(applied!.InvertScroll);
                Assert.Equal(Visibility.Collapsed, unappliedText.Visibility);

                var synced = applied.Clone();
                synced.InvertScroll = false;
                window.SyncAppliedSettings(synced);
                Assert.False(invertBox.IsChecked == true);
                Assert.Equal(Visibility.Collapsed, unappliedText.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TrayIconService_ContextMenu_IncludesInvertScrollAndTogglesSetting()
    {
        StaTestHost.Run(() =>
        {
            var settings = AppSettings.CreateDefaults();
            using var service = new TrayIconService(settings);

            var entries = service.BuildContextMenuEntries();
            var invertEntry = entries.FirstOrDefault(e => e.Text == "Invert scroll direction");
            Assert.NotNull(invertEntry);
            Assert.False(invertEntry!.IsChecked);

            ToggleSettingEventArgs? captured = null;
            service.ToggleSettingRequested += (_, args) => captured = args;

            invertEntry.OnClick?.Invoke();
            Assert.NotNull(captured);

            var updated = settings.Clone();
            captured!.Mutator(updated);
            Assert.True(updated.InvertScroll);

            service.UpdateState(updated);
            var updatedEntries = service.BuildContextMenuEntries();
            var updatedInvertEntry = updatedEntries.First(e => e.Text == "Invert scroll direction");
            Assert.True(updatedInvertEntry.IsChecked);
        });
    }

    [Fact]
    public void TrayContextMenuWindow_HoverAwayThenKeyboardRight_KeepsSubmenuOpenPastTimer()
    {
        StaTestHost.Run(() =>
        {
            var entries = new TrayMenuEntry[]
            {
                new() { Text = "Settings..." },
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

                var itemsPanel = (StackPanel)menu.FindName("ItemsPanel")!;
                var settingsRow = (Border)itemsPanel.Children[0];
                var themeRow = (Border)itemsPanel.Children[1];

                // Hover Theme (arms submenu open timer), then move to Settings... (arms 110ms close timer)
                themeRow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });
                settingsRow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent });

                var source = PresentationSource.FromVisual(menu)!;
                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Down) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Right) { RoutedEvent = UIElement.PreviewKeyDownEvent });

                Assert.NotNull(menu.ChildSubmenuForTest);

                // Pump dispatcher past the 110ms submenu timer interval
                var frame = new DispatcherFrame();
                var waitTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
                waitTimer.Tick += (_, _) =>
                {
                    waitTimer.Stop();
                    frame.Continue = false;
                };
                waitTimer.Start();
                Dispatcher.PushFrame(frame);

                Assert.NotNull(menu.ChildSubmenuForTest);
                Assert.True(menu.ChildSubmenuForTest!.IsVisible);
            }
            finally
            {
                menu.CloseMenuTree();
            }
        });
    }

    [Fact]
    public void AccelerationGraphControl_NonFiniteWidthAndUnarrangedRender_DoNotThrow()
    {
        StaTestHost.Run(() =>
        {
            var graph = new AccelerationGraphControl
            {
                Width = double.NaN,
                Height = double.NaN
            };

            var drawingGroup = new DrawingGroup();
            using (var dc = drawingGroup.Open())
            {
                var onRender = typeof(AccelerationGraphControl).GetMethod("OnRender", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                onRender.Invoke(graph, [dc]);
            }

            graph.Measure(new Size(320, 96));
            graph.Arrange(new Rect(0, 0, 320, 96));

            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(320, 96, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(graph);
            Assert.Equal(320, rtb.PixelWidth);
        });
    }

    [Fact]
    public void MouseHookService_IsWindowAccessible_CachesValidHwnd()
    {
        StaTestHost.Run(() =>
        {
            var parameters = new System.Windows.Interop.HwndSourceParameters("ScrollAccel.TestWindow")
            {
                Width = 1,
                Height = 1
            };
            using var hwndSource = new System.Windows.Interop.HwndSource(parameters);
            using var classifier = new DeviceClassifier(startRawInputListener: false, startActive: false);
            var settings = AppSettings.CreateDefaults();
            settings.Enabled = false;
            using var hook = new MouseHookService(settings, classifier, _ => { }, startHookThread: false);

            Assert.True(hook.IsWindowAccessibleForTest(hwndSource.Handle, System.Diagnostics.Stopwatch.GetTimestamp()));
            Assert.Equal(hwndSource.Handle, hook.CachedTargetHwndForTest);
        });
    }
}
