using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using WinNetControl.ViewModels;
using WinNetControl.Pages;
using WinUIEx;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace WinNetControl;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    // UX#23: expose the InfoBar so pages can attach ActionButton for undo flows
    public InfoBar AppToastBar => AppToast;

    // Current element theme (tracks user toggle)
    private ElementTheme _currentTheme = ElementTheme.Default;

    // Global widget window
    private SpeedWidgetWindow? _globalWidget;

    // Tray service
    private WinNetControl.Core.TrayService? _tray;

    // UX#20: debounce timer + pending latch
    // _pendingXxx always holds the LATEST value — never dropped.
    // _isAnimating prevents starting a 2nd animation; the running one reads
    // the latest pending values at the text-swap point.
    private readonly System.Threading.Timer _headerDebounce;
    private string _pendingUp    = "—";
    private string _pendingDown  = "—";
    private string _pendingTotal = "—";
    private volatile bool _isAnimating = false;

    // UX#12: alerts center
    private readonly ObservableCollection<AppAlert> _alerts = new();
    private int _unreadCount;

    public MainWindow()
    {
        try
        {
            ViewModel = new MainViewModel();
        }
        catch (Exception ex)
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinNetControl_crash.log"),
                $"[{DateTime.Now}] [MainViewModel ctor]\n{ex}\n\n");
            throw;
        }

        try
        {
            this.InitializeComponent();
        }
        catch (Exception ex)
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinNetControl_crash.log"),
                $"[{DateTime.Now}] [InitializeComponent]\n{ex}\n\n");
            throw;
        }

        try { this.SetIcon("Assets\\AppIcon.ico"); } catch { }
        this.Closed += MainWindow_Closed;
        this.SizeChanged += OnWindowSizeChanged; // UX#18: adaptive sidebar

        // Set title with version
        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        string versionStr = ver != null ? $"v{ver.Major}.{ver.Minor}" : "v3.0";
        this.Title = $"WinNetControl {versionStr}";
        AppTitleText.Text = $"WinNetControl {versionStr}";

        // Apply saved theme
        ApplyTheme(ViewModel.CurrentConfig.AppTheme);

        // Restore saved window size and position (Imp#29)
        RestoreWindowBounds();

        // Wire up live speed header ticker
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        // UX#20: init debounce timer (disabled by default — enabled on first speed update)
        _headerDebounce = new System.Threading.Timer(
            _ => DispatcherQueue?.TryEnqueue(FlushHeaderAnimation),
            null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

        // Fix Bug-D: show — placeholder immediately so pill is never blank on first load
        this.DispatcherQueue.TryEnqueue(() =>
        {
            HeaderUpText.Text    = "\u2014";
            HeaderDownText.Text  = "\u2014";
            HeaderTotalText.Text = "\u2014";
        });

        // System tray icon
        this.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                _tray = new Core.TrayService(App.WindowHandle, this.DispatcherQueue);
                _tray.SetTooltipProvider(() =>
                {
                    string up   = ViewModel.GlobalUploadText;
                    string down = ViewModel.GlobalDownloadText;
                    return $"WinNetControl  \u2191{up}  \u2193{down}";
                });
            }
            catch { }
        });

        // Keyboard shortcuts
        if (this.Content is FrameworkElement root)
            root.KeyDown += OnGlobalKeyDown;
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        // Save window bounds before anything else disposes (Imp#29)
        SaveWindowBounds();
        try { ViewModel.ProxyService.Stop(); } catch { }
        try { _tray?.Dispose(); _tray = null; } catch { }
        try { _headerDebounce?.Dispose(); } catch { }
        // Imp#24: cancel all background work in the ViewModel
        try { ViewModel.Dispose(); } catch { }
    }

    // ── Window bounds persistence (Imp#29) ────────────────────────────────────
    private void RestoreWindowBounds()
    {
        try
        {
            var cfg = ViewModel.CurrentConfig;
            if (cfg.WindowX < 0 || cfg.WindowY < 0) return; // first launch — let OS decide

            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(
                    WinRT.Interop.WindowNative.GetWindowHandle(this)));

            appWin.MoveAndResize(new Windows.Graphics.RectInt32(
                (int)cfg.WindowX, (int)cfg.WindowY,
                (int)Math.Max(cfg.WindowWidth,  640),
                (int)Math.Max(cfg.WindowHeight, 480)));
        }
        catch { /* non-fatal — window opens at default position */ }
    }

    private void SaveWindowBounds()
    {
        try
        {
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(
                    WinRT.Interop.WindowNative.GetWindowHandle(this)));

            var pos  = appWin.Position;
            var size = appWin.Size;
            ViewModel.CurrentConfig.WindowX      = pos.X;
            ViewModel.CurrentConfig.WindowY      = pos.Y;
            ViewModel.CurrentConfig.WindowWidth  = size.Width;
            ViewModel.CurrentConfig.WindowHeight = size.Height;
            ViewModel.SaveConfig();
        }
        catch { }
    }

    // UX#18: adaptive sidebar — collapse to compact when window < 900 px wide
    private void OnWindowSizeChanged(object sender, Microsoft.UI.Xaml.WindowSizeChangedEventArgs e)
    {
        // Only auto-collapse in "Left" (expanded) mode — never override Compact/Top preferences
        if (NavView.PaneDisplayMode != Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.Left)
            return;

        NavView.IsPaneOpen = e.Size.Width >= 900;
    }

    // ── NavigationView events ──────────────────────────────────────────────────

    private void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        // Start on Dashboard by default
        NavView.SelectedItem = NavDashboard;
        ContentFrame.Navigate(typeof(DashboardPage), ViewModel);

        // Apply saved theme to the NavigationView pane AFTER it has fully loaded.
        // The pane panel does not exist in the visual tree until Loaded fires,
        // so any PaneBackground set before this point has no effect.
        UpdateNavViewTheme(_currentTheme);

        // IMP#28: Restore saved nav pane mode (left / compact / top)
        UpdateNavPaneMode(ViewModel.CurrentConfig.NavPaneMode);
    }

    /// <summary>Updates the NavigationView pane mode from Settings.</summary>
    public void UpdateNavPaneMode(string mode)
    {
        NavView.PaneDisplayMode = mode switch
        {
            "compact" => Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.LeftCompact,
            "top"     => Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.Top,
            _         => Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.Left
        };
    }

    private void NavView_SelectionChanged(NavigationView sender,
                                          NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem item) return;
        string tag = item.Tag?.ToString() ?? "";

        Type? pageType = tag switch
        {
            "Dashboard"     => typeof(DashboardPage),
            "Connections"   => typeof(ConnectionManagerPage),
            "Monitoring"    => typeof(MonitoringPage),
            "Interfaces"    => typeof(NetworkInterfacesPage),
            "Bridge"        => typeof(BridgePage),
            "IpConfig"      => typeof(IpConfigPage),
            "Dns"           => typeof(DnsManagerPage),
            "Hosts"         => typeof(HostsManagerPage),
            "Wireless"      => typeof(WirelessPage),
            "WifiPentest"   => typeof(WifiPentestPage),
            "Hashcat"       => typeof(HashcatPage),
            "Firewall"      => typeof(FirewallPage),
            "Security"      => typeof(SecurityPage),
            "Proxy"         => typeof(ProxyManagerPage),
            "Vpn"           => typeof(VpnManagerPage),
            "PacketCapture" => typeof(PacketCapturePage),
            "HttpInspector" => typeof(HttpInspectorPage),
            "Socket"        => typeof(SocketManagerPage),
            "PortScanner"   => typeof(PortScannerPage),
            "Lan"           => typeof(LanScannerPage),
            "Speed"         => typeof(SpeedToolsPage),
            "Diagnostics"   => typeof(DiagnosticsPage),
            "Optimizer"     => typeof(OptimizerPage),
            "Qos"           => typeof(QosManagerPage),
            "Routing"       => typeof(RoutingPage),
            "Logs"          => typeof(LogsPage),
            "Automation"    => typeof(AutomationPage),
            "Reset"         => typeof(NetworkResetPage),
            "Terminal"      => typeof(TerminalPage),
            "Reporting"     => typeof(ReportingPage),
            "Journey"       => typeof(PacketJourneyPage),
            "Settings"      => typeof(SettingsPage),
            _               => null
        };

        if (pageType != null)
            // UX#5: subtle DrillIn transition — smooth fade+scale between pages
            ContentFrame.Navigate(pageType, ViewModel,
                new Microsoft.UI.Xaml.Media.Animation.DrillInNavigationTransitionInfo());
    }

    private void NavView_PaneOpening(NavigationView sender, object args) { }

    private void NavView_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) { }

    private void ContentFrame_NavigationFailed(object sender,
                                               Microsoft.UI.Xaml.Navigation.NavigationFailedEventArgs e)
    {
        // Log full exception so we can diagnose blank-page failures
        System.IO.File.AppendAllText(
            System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WinNetControl_crash.log"),
            $"[{DateTime.Now}] [NavFailed] {e.SourcePageType?.FullName}\n{e.Exception}\n\n");
        e.Handled = true;
    }

    // ── Navigate to a specific module from outside (e.g., from Dashboard shortcuts) ──
    public void NavigateTo(string tag)
    {
        if (TrySelectItem(NavView.MenuItems, tag)) return;
        TrySelectItem(NavView.FooterMenuItems, tag);
    }

    // CM-08: recursively walks MenuItems AND NavigationViewItemGroup children
    private bool TrySelectItem(IEnumerable<object> items, string tag)
    {
        foreach (var obj in items)
        {
            if (obj is NavigationViewItem item)
            {
                if (item.Tag?.ToString() == tag)
                {
                    NavView.SelectedItem = item;
                    return true;
                }
                // Recurse into group children
                if (item.MenuItems?.Count > 0 && TrySelectItem(item.MenuItems.Cast<object>(), tag))
                    return true;
            }
            else if (obj is NavigationViewItemHeader) { /* skip */ }
        }
        return false;
    }

    // ── Live speed header update ─────────────────────────────────────────────
    private void OnViewModelPropertyChanged(object? sender,
                                            System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.GlobalUploadText)
                           or nameof(ViewModel.GlobalDownloadText)
                           or nameof(ViewModel.GlobalTotalText))
        {
            // Fix Bug-C: do NOT add ↑/↓ prefix — FontIcon in XAML already shows the arrows.
            // Fix Bug-A: always latch latest values; the running animation reads them at swap time.
            _pendingUp    = ViewModel.GlobalUploadText;
            _pendingDown  = ViewModel.GlobalDownloadText;
            _pendingTotal = ViewModel.GlobalTotalText;
            _headerDebounce.Change(80, System.Threading.Timeout.Infinite);
        }
        else if (e.PropertyName is nameof(ViewModel.BlockedCountText))
        {
            // Badge update is infrequent — run directly on UI thread
            DispatcherQueue.TryEnqueue(() =>
            {
                // FIX Bug#21: parse count from "N blocked" and toggle badge visibility
                int blockedCount = 0;
                var parts = ViewModel.BlockedCountText?.Split(' ');
                if (parts?.Length > 0) int.TryParse(parts[0], out blockedCount);

                if (blockedCount > 0)
                {
                    HeaderBlockedBadge.Visibility = Visibility.Visible;
                    HeaderBlockedText.Text        = ViewModel.BlockedCountText;

                    // Health dot — smooth transition to red
                    AnimateHealthDotColor(Microsoft.UI.ColorHelper.FromArgb(255, 239, 68, 68));
                    ToolTipService.SetToolTip(HeaderHealthDot, $"{blockedCount} app(s) blocked");

                    // UX#11: Connections dot — orange when blocked apps exist
                    NavConnDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(255, 251, 146, 60));
                    ToolTipService.SetToolTip(NavConnDot, $"{blockedCount} app(s) blocked");
                }
                else
                {
                    HeaderBlockedBadge.Visibility = Visibility.Collapsed;
                    HeaderBlockedText.Text        = string.Empty;

                    // Health dot — smooth transition to green
                    AnimateHealthDotColor(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                    ToolTipService.SetToolTip(HeaderHealthDot, "All apps unblocked");

                    // UX#11: Connections dot — green when all apps are unblocked
                    NavConnDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                    ToolTipService.SetToolTip(NavConnDot, "All apps unblocked");
                }
            });
        }
    }

    // ── Header animation ─────────────────────────────────────────────────────
    // Animates HeaderPillContent as ONE unit — every child fades in sync.
    // Fix Bug-A: values always latched in _pendingXxx, never dropped.
    // Fix Bug-B: no async/await across the timer boundary — everything runs
    //            synchronously on the dispatcher via a two-part callback chain.
    private void FlushHeaderAnimation()
    {
        // If already animating, the running cycle will use the latest _pendingXxx
        // values (latched above) when it reaches the text-swap point.
        if (_isAnimating) return;
        _isAnimating = true;

        // ── Fade OUT (70 ms) ────────────────────────────────────────────────
        var fadeOut = new DoubleAnimation
        {
            From           = HeaderPillContent.Opacity,
            To             = 0.15,
            Duration       = TimeSpan.FromMilliseconds(70),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var sbOut = new Storyboard();
        Storyboard.SetTarget(fadeOut, HeaderPillContent);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");
        sbOut.Children.Add(fadeOut);

        // When fade-out completes, swap text and fade back in
        sbOut.Completed += (_, _) =>
        {
            // Fix Bug-D: always apply latest pending values (never stale)
            HeaderUpText.Text    = _pendingUp;
            HeaderDownText.Text  = _pendingDown;
            HeaderTotalText.Text = _pendingTotal;

            // ── Fade IN (140 ms) ──────────────────────────────────────────
            HeaderPillContent.Opacity = 0.15;
            var fadeIn = new DoubleAnimation
            {
                From           = 0.15,
                To             = 1.0,
                Duration       = TimeSpan.FromMilliseconds(140),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var sbIn = new Storyboard();
            Storyboard.SetTarget(fadeIn, HeaderPillContent);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");
            sbIn.Children.Add(fadeIn);
            sbIn.Completed += (_, _) => _isAnimating = false;
            sbIn.Begin();
        };

        sbOut.Begin();
    }

    // Smooth health dot color transition via lerp — avoids instant color jump
    private void AnimateHealthDotColor(Windows.UI.Color targetColor)
    {
        if (HeaderHealthDot.Fill is not Microsoft.UI.Xaml.Media.SolidColorBrush brush)
        {
            HeaderHealthDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(targetColor);
            return;
        }
        var anim = new ColorAnimation
        {
            To       = targetColor,
            Duration = TimeSpan.FromMilliseconds(350),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(anim, brush);
        Storyboard.SetTargetProperty(anim, "Color");
        sb.Children.Add(anim);
        sb.Begin();
    }

    // ── Theme ─────────────────────────────────────────────────────────────────
    private void OnThemeToggleClicked(object sender, RoutedEventArgs e)
    {
        _currentTheme = _currentTheme switch
        {
            ElementTheme.Default => ElementTheme.Dark,
            ElementTheme.Dark    => ElementTheme.Light,
            _                    => ElementTheme.Default
        };
        ApplyTheme(_currentTheme.ToString());
    }

    internal void ApplyTheme(string themeName)
    {
        _currentTheme = themeName switch
        {
            "Dark"  => ElementTheme.Dark,
            "Light" => ElementTheme.Light,
            _       => ElementTheme.Default
        };

        // Apply to the root grid so page content switches
        if (this.Content is FrameworkElement root)
            root.RequestedTheme = _currentTheme;

        // Apply to NavView + ContentFrame explicitly (pane needs special handling)
        UpdateNavViewTheme(_currentTheme);

        ThemeIcon.Glyph = _currentTheme switch
        {
            ElementTheme.Dark  => "\uE706",
            ElementTheme.Light => "\uE708",
            _                  => "\uE793"
        };

        ViewModel.CurrentConfig.AppTheme = _currentTheme.ToString();
        ViewModel.SaveConfig();
    }

    // ── IMP#26: App-wide toast notification ───────────────────────────────────
    /// <summary>
    /// Shows a floating InfoBar toast that auto-dismisses after <paramref name="durationMs"/> ms.
    /// Call from any page via <c>App.MainWindow.ShowToast(...)</c>.
    /// </summary>
    /// <param name="title">Bold title line.</param>
    /// <param name="message">Descriptive body text.</param>
    /// <param name="severity">"success" | "warning" | "error" | "info"</param>
    /// <param name="durationMs">Auto-close delay (default 3 s).</param>
    public async void ShowToast(string title, string message,
                                string severity = "info", int durationMs = 3000)
    {
        AppToast.Severity = severity.ToLowerInvariant() switch
        {
            "success" => Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success,
            "warning" => Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning,
            "error"   => Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error,
            _         => Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational
        };
        AppToast.Title   = title;
        AppToast.Message = message;
        AppToast.IsOpen  = true;

        await System.Threading.Tasks.Task.Delay(durationMs);

        // Only close if still showing this toast (user may have closed it already)
        if (AppToast.IsOpen) AppToast.IsOpen = false;
    }

    /// <summary>
    /// Explicitly updates the NavigationView pane background and RequestedTheme.
    /// WinUI 3's NavigationView.PaneBackground does not re-resolve ThemeResources at
    /// runtime when RequestedTheme changes — the SplitView pane panel caches the brush
    /// set at first layout. We bypass this by setting PaneBackground directly so the
    /// correct light/dark colour is always applied.
    /// </summary>
    private void UpdateNavViewTheme(ElementTheme theme)
    {
        // Determine effective theme (resolve Default from OS)
        bool isDark = theme == ElementTheme.Dark ||
            (theme == ElementTheme.Default &&
             Application.Current.RequestedTheme == ApplicationTheme.Dark);

        // These colours match WinUI 3's NavigationViewExpandedPaneBackground defaults
        var paneColor = isDark
            ? Windows.UI.Color.FromArgb(255, 32,  32,  32)   // #202020 dark pane
            : Windows.UI.Color.FromArgb(255, 243, 243, 243); // #F3F3F3 light pane

        // Override the pane background resource directly on the control.
        // NavView.PaneBackground is not exposed in all WinUI 3 versions, but
        // overriding the named resource forces the pane's SplitView to pick up
        // the correct brush on every paint cycle — bypassing the ThemeResource
        // caching bug that leaves the pane dark when switching to light mode.
        var brush = new Microsoft.UI.Xaml.Media.SolidColorBrush(paneColor);
        NavView.Resources["NavigationViewExpandedPaneBackground"] = brush;
        NavView.Resources["NavigationViewCompactPaneBackground"]  = brush;

        NavView.RequestedTheme      = theme;   // item foreground + headers adapt
        ContentFrame.RequestedTheme = theme;
    }

    // ── Global Speed Widget ────────────────────────────────────────────────────
    private void OnToggleGlobalWidget(object sender, RoutedEventArgs e)
    {
        if (_globalWidget == null)
        {
            _globalWidget = new SpeedWidgetWindow(null, ViewModel);
            _globalWidget.Closed += (s, a) => _globalWidget = null;
            _globalWidget.Activate();
        }
        else
        {
            _globalWidget.Close();
            _globalWidget = null;
        }
    }

    // ── Minimize to Tray ──────────────────────────────────────────────────────
    // FIX Bug#1: removed the 5-second auto-restore (Task.Delay) that always
    //            brought the window back — the window now stays hidden until
    //            the user clicks the tray icon.
    // FIX Bug#22: reuse the existing _tray if it was already created in the
    //             constructor to avoid instantiating two TrayService instances.
    private void OnMinimizeToTrayClicked(object sender, RoutedEventArgs e)
    {
        if (_tray == null)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _tray = new Core.TrayService(hwnd, DispatcherQueue);
        }
        this.Hide();
    }

    // ── Keyboard shortcuts ────────────────────────────────────────────────────
    private void OnGlobalKeyDown(object sender,
                                   Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource
                              .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                              .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = Microsoft.UI.Input.InputKeyboardSource
                               .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                               .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case Windows.System.VirtualKey.F5:
                ViewModel.ApplyFilterAndSort();
                e.Handled = true;
                break;

            // ── Navigation shortcuts (Ctrl+1 – Ctrl+9) ──────────────────────
            case Windows.System.VirtualKey.Number1 when ctrl:
                NavigateTo("Dashboard");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number2 when ctrl:
                NavigateTo("Connections");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number3 when ctrl:
                NavigateTo("Firewall");
                e.Handled = true;
                break;

            // IMP#17: Ctrl+4–Ctrl+9 shortcut keys added
            case Windows.System.VirtualKey.Number4 when ctrl:
                NavigateTo("Monitoring");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number5 when ctrl:
                NavigateTo("Diagnostics");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number6 when ctrl:
                NavigateTo("Lan");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number7 when ctrl:
                NavigateTo("PacketCapture");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number8 when ctrl:
                NavigateTo("Security");
                e.Handled = true;
                break;

            case Windows.System.VirtualKey.Number9 when ctrl:
                NavigateTo("Settings");
                e.Handled = true;
                break;

            // IMP#27: Ctrl+Shift+T cycles dark / light / default theme
            case Windows.System.VirtualKey.T when ctrl && shift:
                OnThemeToggleClicked(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            // UX#28: Ctrl+/ (OEM key 191) or F1 — show keyboard shortcut reference
            case (Windows.System.VirtualKey)191 when ctrl:
            case Windows.System.VirtualKey.F1:
                ShowShortcutHelp();
                e.Handled = true;
                break;

            // UX#21: Ctrl+F — focus the global search box
            case Windows.System.VirtualKey.F when ctrl:
                GlobalSearchBox.Focus(FocusState.Keyboard);
                e.Handled = true;
                break;
        }
    }

    // ── UX#28: Keyboard shortcut help overlay ─────────────────────────────────
    private async void ShowShortcutHelp()
    {
        const string shortcuts = """
            Navigation
            ──────────────────────────────
            Ctrl+1       Dashboard
            Ctrl+2       Connections
            Ctrl+3       Firewall
            Ctrl+4       Monitoring
            Ctrl+5       Diagnostics
            Ctrl+6       LAN Scanner
            Ctrl+7       Packet Capture
            Ctrl+8       Security
            Ctrl+9       Settings

            UI
            ──────────────────────────────
            Ctrl+Shift+T  Cycle theme (Dark / Light / System)
            Ctrl+F        Focus global search
            F5            Refresh process list
            Ctrl+/  or F1 Show this help
            """;

        var dialog = new ContentDialog
        {
            Title           = "⌨  Keyboard Shortcuts",
            Content         = new ScrollViewer
            {
                Content     = new TextBlock
                {
                    Text                = shortcuts,
                    FontFamily          = new Microsoft.UI.Xaml.Media.FontFamily("Consolas, Courier New"),
                    FontSize            = 13,
                    TextWrapping        = TextWrapping.NoWrap,
                    IsTextSelectionEnabled = true
                },
                MaxHeight   = 400
            },
            CloseButtonText = "Close",
            XamlRoot        = this.Content.XamlRoot
        };

        try { await dialog.ShowAsync(); } catch { }
    }

    // ── UX#12: Notification / alerts center ─────────────────────────────────

    /// <summary>
    /// Public API: pages and services call this to surface a notification in the bell flyout.
    /// Safe to call from any thread — marshals to UI thread internally.
    /// </summary>
    public void AddAlert(string title, string body, string iconGlyph = "\uE7BA", string color = "#F59E0B")
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // Cap at 20 entries (oldest evicted first)
            if (_alerts.Count >= 20) _alerts.RemoveAt(_alerts.Count - 1);
            _alerts.Insert(0, new AppAlert
            {
                Title     = title,
                Body      = body,
                IconGlyph = iconGlyph,
                Color     = color,
                Timestamp = DateTime.Now
            });

            _unreadCount++;
            BellBadgeText.Text      = _unreadCount > 99 ? "99+" : _unreadCount.ToString();
            BellBadge.Visibility    = Visibility.Visible;
            AlertsEmptyLabel.Visibility = Visibility.Collapsed;
        });
    }

    private void OnBellClicked(object sender, RoutedEventArgs e)
    {
        // Bind list lazily (first open)
        if (AlertsFlyoutList.ItemsSource == null)
            AlertsFlyoutList.ItemsSource = _alerts;

        // Clear unread badge when flyout is opened
        _unreadCount            = 0;
        BellBadge.Visibility    = Visibility.Collapsed;
    }

    private void OnClearAlerts(object sender, RoutedEventArgs e)
    {
        _alerts.Clear();
        AlertsEmptyLabel.Visibility = Visibility.Visible;
        _unreadCount = 0;
        BellBadge.Visibility = Visibility.Collapsed;
        AlertsFlyout.Hide();
    }

    // ── UX#21: Global search bar ─────────────────────────────────────────────

    private void OnGlobalSearchTextChanged(AutoSuggestBox sender,
                                           AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        string q = sender.Text.Trim();
        if (q.Length < 2) { sender.ItemsSource = null; return; }

        // Suggest matching process names from the VM
        var suggestions = ViewModel.Processes
            .Where(p => p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.ProcessName)
            .Distinct()
            .Take(8)
            .ToList();

        sender.ItemsSource = suggestions.Count > 0 ? suggestions : null;
    }

    private void OnGlobalSearchQuerySubmitted(AutoSuggestBox sender,
                                              AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string q = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (string.IsNullOrEmpty(q)) return;

        // Apply filter and navigate to Connections
        ViewModel.SearchText = q;
        NavigateTo("Connections");
        sender.Text = string.Empty;
    }

    private void OnGlobalSearchSuggestionChosen(AutoSuggestBox sender,
                                                 AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        sender.Text = args.SelectedItem?.ToString() ?? string.Empty;
    }
}

// ── UX#12: Alert model ────────────────────────────────────────────────────────
public sealed class AppAlert
{
    public string    Title     { get; init; } = string.Empty;
    public string    Body      { get; init; } = string.Empty;
    public string    IconGlyph { get; init; } = "\uE7BA";
    public string    Color     { get; init; } = "#F59E0B";
    public DateTime  Timestamp { get; init; } = DateTime.Now;

    public Microsoft.UI.Xaml.Media.SolidColorBrush IconBrush
    {
        get
        {
            try
            {
                var c = Windows.UI.Color.FromArgb(0xFF,
                    Convert.ToByte(Color[1..3], 16),
                    Convert.ToByte(Color[3..5], 16),
                    Convert.ToByte(Color[5..7], 16));
                return new(c);
            }
            catch { return new(Microsoft.UI.Colors.Gray); }
        }
    }

    public string TimeLabel
    {
        get
        {
            var ago = DateTime.Now - Timestamp;
            if (ago.TotalSeconds < 60)  return $"{(int)ago.TotalSeconds}s ago";
            if (ago.TotalMinutes < 60)  return $"{(int)ago.TotalMinutes}m ago";
            if (ago.TotalHours   < 24)  return $"{(int)ago.TotalHours}h ago";
            return Timestamp.ToString("MMM d");
        }
    }
}
