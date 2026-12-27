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

    // Tray service + close-to-tray state
    private WinNetControl.Core.TrayService? _tray;
    private bool _isWindowHidden;
    private bool _forceExit;
    private bool _shownTrayHint;
    private bool _killSwitchActive;

    // Header live meter state (no blinking strobe, tracks peaks & real connectivity)
    private readonly System.Threading.Timer _headerDebounce;
    private readonly System.Threading.Timer _healthCheckTimer;
    private double _peakUpBps;
    private double _peakDownBps;
    private bool _isInternetOnline = true;
    private string _pendingUp    = "0 B/s";
    private string _pendingDown  = "0 B/s";
    private string _pendingTotal = "0 B";
    private double _pendingUpRaw;
    private double _pendingDownRaw;

    // Alert deduplication & burst guard (prevents duplicate Windows notifications for the same app)
    private readonly Dictionary<string, DateTime> _lastWinNotifyByKey   = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _lastWinNotifyByTitle = new(StringComparer.OrdinalIgnoreCase);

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

        try { this.SetIcon("Assets\\AppIcon.ico"); } catch { /* icon unavailable, non-fatal */ }
        this.Closed += MainWindow_Closed;
        this.SizeChanged += OnWindowSizeChanged; // UX#18: adaptive sidebar

        // Set title with full semver version
        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        string versionStr = ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v3.6.0";
        this.Title = $"WinNetControl {versionStr}";
        AppTitleText.Text = $"WinNetControl {versionStr}";

        // Apply saved theme
        ApplyTheme(ViewModel.CurrentConfig.AppTheme);

        // Restore saved window size and position (Imp#29)
        RestoreWindowBounds();

        // Wire up live speed header ticker
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        // Debounced in-place header meter update (no opacity flashing!)
        _headerDebounce = new System.Threading.Timer(
            _ => DispatcherQueue?.TryEnqueue(FlushHeaderAnimation),
            null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

        // Lightweight internet health dot check every 12 s
        _healthCheckTimer = new System.Threading.Timer(
            _ => _ = CheckHeaderConnectivityAsync(),
            null, 2_000, 12_000);

        // Fix Bug-D: show — placeholder immediately so pill is never blank on first load
        this.DispatcherQueue.TryEnqueue(() =>
        {
            HeaderUpText.Text    = "\u2014";
            HeaderDownText.Text  = "\u2014";
            HeaderTotalText.Text = "\u2014";
        });

        // System tray icon with full options menu + close-to-tray support
        this.DispatcherQueue.TryEnqueue(() =>
        {
            InitTrayService();
            HookCloseToTray();
        });

        // Clean up stale firewall NicLock rules (preserving apps explicitly using "firewall" mode)
        // and restore bound per-adapter proxies for apps using "proxy" mode.
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var cfg = ViewModel.CurrentConfig;
            var fwApps = cfg.PreferredAdapters
                .Where(kv => cfg.PreferredAdapterModes.TryGetValue(kv.Key, out var m)
                             && string.Equals(m, Core.AdapterRoutingService.ModeFirewall, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            Core.AdapterRoutingService.ClearAllNicLockRules(fwApps);

            foreach (var kv in cfg.PreferredAdapters)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                bool isFw = cfg.PreferredAdapterModes.TryGetValue(kv.Key, out var mode)
                            && string.Equals(mode, Core.AdapterRoutingService.ModeFirewall, StringComparison.OrdinalIgnoreCase);
                if (!isFw)
                    Core.AdapterProxyService.EnsureProxyForAdapter(kv.Value);
            }
            if (ViewModel.CurrentConfig.QosPolicies.Count > 0)
            {
                var snap = ViewModel.CurrentConfig.QosPolicies.ToList();
                _ = Core.QosPolicyService.ReapplySavedPoliciesAsync(snap);
            }
        });

        // Keyboard shortcuts
        if (this.Content is FrameworkElement root)
            root.KeyDown += OnGlobalKeyDown;
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        // Save window bounds before anything else disposes (Imp#29)
        SaveWindowBounds();
        try { ViewModel.ProxyService.Stop(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MainWindow] Error: {ex.Message}"); }
        try { Core.AdapterProxyService.StopAll(); } catch { }
        try { _tray?.Dispose(); _tray = null; } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MainWindow] Error: {ex.Message}"); }
        try { _headerDebounce?.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MainWindow] Error: {ex.Message}"); }
        try { _healthCheckTimer?.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MainWindow] Error: {ex.Message}"); }
        // Imp#24: cancel all background work in the ViewModel
        try { ViewModel.Dispose(); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MainWindow] Error: {ex.Message}"); }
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
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] SaveWindowBounds error: {ex.Message}");
        }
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
            "WfpFilters"    => typeof(WfpFiltersPage),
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
            _pendingUpRaw   = ViewModel.GlobalUploadSpeed;
            _pendingDownRaw = ViewModel.GlobalDownloadSpeed;
            if (_pendingUpRaw   > _peakUpBps)   _peakUpBps   = _pendingUpRaw;
            if (_pendingDownRaw > _peakDownBps) _peakDownBps = _pendingDownRaw;

            _pendingUp    = ViewModel.GlobalUploadText;
            _pendingDown  = ViewModel.GlobalDownloadText;
            _pendingTotal = ViewModel.GlobalTotalText;
            _headerDebounce.Change(120, System.Threading.Timeout.Infinite);
        }
        else if (e.PropertyName is nameof(ViewModel.BlockedCountText))
        {
            // Badge update only — health dot now reflects REAL connectivity / kill-switch state!
            DispatcherQueue.TryEnqueue(() =>
            {
                int blockedCount = 0;
                var parts = ViewModel.BlockedCountText?.Split(' ');
                if (parts?.Length > 0) int.TryParse(parts[0], out blockedCount);

                if (blockedCount > 0)
                {
                    HeaderBlockedBadge.Visibility = Visibility.Visible;
                    HeaderBlockedText.Text        = ViewModel.BlockedCountText;

                    NavConnDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(255, 251, 146, 60));
                    ToolTipService.SetToolTip(NavConnDot, $"{blockedCount} app(s) blocked");
                }
                else
                {
                    HeaderBlockedBadge.Visibility = Visibility.Collapsed;
                    HeaderBlockedText.Text        = string.Empty;

                    NavConnDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                    ToolTipService.SetToolTip(NavConnDot, "All apps unblocked");
                }
            });
        }
    }

    // Cached header speed brushes (avoids allocating new SolidColorBrush on every tick)
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush _meterIdleBrush =
        new(Microsoft.UI.ColorHelper.FromArgb(255, 148, 163, 184)); // #94A3B8
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush _meterUpActiveBrush =
        new(Microsoft.UI.ColorHelper.FromArgb(255, 59, 130, 246));  // #3B82F6
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush _meterDownActiveBrush =
        new(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));  // #10B981

    // ── Non-blinking in-place top network meter update ────────────────────────
    private void FlushHeaderAnimation()
    {
        HeaderUpText.Text    = _pendingUp;
        HeaderDownText.Text  = _pendingDown;
        HeaderTotalText.Text = _pendingTotal;

        var upBrush   = _pendingUpRaw   >= 1 ? _meterUpActiveBrush   : _meterIdleBrush;
        var downBrush = _pendingDownRaw >= 1 ? _meterDownActiveBrush : _meterIdleBrush;
        if (!ReferenceEquals(HeaderUpText.Foreground, upBrush))
        {
            HeaderUpText.Foreground = upBrush;
            HeaderUpIcon.Foreground = upBrush;
        }
        if (!ReferenceEquals(HeaderDownText.Foreground, downBrush))
        {
            HeaderDownText.Foreground = downBrush;
            HeaderDownIcon.Foreground = downBrush;
        }

        string tip = $"↑ Upload: {_pendingUp} (Peak: {FormatMeterSpeed(_peakUpBps)})\n" +
                     $"↓ Download: {_pendingDown} (Peak: {FormatMeterSpeed(_peakDownBps)})\n" +
                     $"Session Total: {_pendingTotal}  (↑ {ViewModel.GlobalTotalSentText} / ↓ {ViewModel.GlobalTotalReceivedText})\n" +
                     $"Click to open Monitoring";
        ToolTipService.SetToolTip(HeaderSpeedPill, tip);
    }

    private static string FormatMeterSpeed(double bps)
    {
        if (bps >= 1_000_000) return $"{bps / 1_000_000:F1} MB/s";
        if (bps >= 1_000)     return $"{bps / 1_000:F1} KB/s";
        return $"{bps:F0} B/s";
    }

    private async System.Threading.Tasks.Task CheckHeaderConnectivityAsync()
    {
        bool online = false;
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            var reply = await ping.SendPingAsync("1.1.1.1", 2000);
            if (reply.Status != System.Net.NetworkInformation.IPStatus.Success)
                reply = await ping.SendPingAsync("8.8.8.8", 2000);
            online = reply.Status == System.Net.NetworkInformation.IPStatus.Success;
        }
        catch { online = false; }

        _isInternetOnline = online;
        DispatcherQueue?.TryEnqueue(UpdateHeaderHealthDot);
    }

    private void UpdateHeaderHealthDot()
    {
        if (_killSwitchActive)
        {
            AnimateHealthDotColor(Microsoft.UI.ColorHelper.FromArgb(255, 245, 158, 11)); // Amber
            ToolTipService.SetToolTip(HeaderHealthDot, "Kill Switch ACTIVE — outbound traffic blocked");
        }
        else if (_isInternetOnline)
        {
            AnimateHealthDotColor(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129)); // Green
            ToolTipService.SetToolTip(HeaderHealthDot, "Internet connected");
        }
        else
        {
            AnimateHealthDotColor(Microsoft.UI.ColorHelper.FromArgb(255, 239, 68, 68)); // Red
            ToolTipService.SetToolTip(HeaderHealthDot, "No internet connectivity detected");
        }
    }

    private void OnHeaderMeterTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        => NavigateTo("Monitoring");

    private void OnHeaderBlockedTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        e.Handled = true;
        ViewModel.SelectedFilter = "Blocked Only";
        NavigateTo("Connections");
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

    // ── Native Windows Notifications (replaces in-app InfoBar popup!) ─────────
    /// <summary>
    /// Shows a native Windows notification via the system tray icon instead of
    /// covering the app UI with an in-app InfoBar banner.
    /// </summary>
    public void ShowToast(string title, string message,
                          string severity = "info", int durationMs = 3000)
    {
        var icon = severity.ToLowerInvariant() switch
        {
            "warning" => Core.TrayBalloonIcon.Warning,
            "error"   => Core.TrayBalloonIcon.Error,
            _         => Core.TrayBalloonIcon.Info
        };
        bool silent = icon == Core.TrayBalloonIcon.Info;

        DispatcherQueue.TryEnqueue(() =>
        {
            string dedupeKey = $"{title}|{message}";
            var now = DateTime.Now;
            if (_lastWinNotifyByKey.TryGetValue(dedupeKey, out var lastKey) &&
                (now - lastKey).TotalSeconds < 30)
                return;
            _lastWinNotifyByKey[dedupeKey] = now;

            InitTrayService();
            _tray?.ShowBalloon(title, message, icon, silent);
        });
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

    private void InitTrayService()
    {
        if (_tray != null) return;
        try
        {
            nint hwnd = App.WindowHandle != 0
                ? App.WindowHandle
                : WinRT.Interop.WindowNative.GetWindowHandle(this);

            _tray = new Core.TrayService(hwnd, this.DispatcherQueue);
            _tray.SetTooltipProvider(() =>
            {
                string up   = ViewModel.GlobalUploadText;
                string down = ViewModel.GlobalDownloadText;
                string ks   = _killSwitchActive ? " [KILL SWITCH]" : "";
                return $"WinNetControl{ks}  \u2191{up}  \u2193{down}";
            });
            _tray.SetStateProvider(() => new Core.TrayMenuState
            {
                IsWindowVisible       = !_isWindowHidden,
                BlockNewApps          = ViewModel.BlockNewApps,
                MinimizeToTrayOnClose = ViewModel.CurrentConfig.MinimizeToTrayOnClose,
                StartWithWindows      = ViewModel.StartWithWindows,
                KillSwitchActive      = _killSwitchActive,
                SpeedHeader           = $"WinNetControl  \u2191{ViewModel.GlobalUploadText}  \u2193{ViewModel.GlobalDownloadText}",
                DefaultAdapterName    = ViewModel.CurrentConfig.DefaultNetworkAdapter,
                ActiveAdapters        = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up
                             && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                             && n.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                    .Select(n => n.Name)
                    .OrderBy(n => n)
                    .ToList()
            });
            _tray.SetCommandHandler(HandleTrayCommand);
            _tray.SetBalloonClickHandler(OnBalloonClicked);
            _tray.SetRestoreWindowHandler(RestoreFromTray);
            _tray.SetDefaultAdapterSelectedHandler(OnTrayDefaultAdapterSelected);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] TrayService error: {ex.Message}");
        }
    }

    private async void OnBalloonClicked(string? appName)
    {
        RestoreFromTray();
        if (string.IsNullOrWhiteSpace(appName))
        {
            NavigateTo("Connections");
            return;
        }

        // Navigate to Connections and open AppDetailDialog for that exact app
        NavigateTo("Connections");
        var proc = ViewModel.Processes.FirstOrDefault(p =>
            string.Equals(p.ProcessName, appName, StringComparison.OrdinalIgnoreCase));
        if (proc == null) return;

        try
        {
            var dlg = new AppDetailDialog(
                proc,
                blockCallback:   p => ViewModel.ToggleBlock(p),
                unblockCallback: p => ViewModel.ToggleBlock(p))
            {
                XamlRoot = this.Content.XamlRoot
            };
            await dlg.ShowAsync();
        }
        catch { }
    }

    private async void OnTrayDefaultAdapterSelected(string adapterName)
    {
        var (ok, msg) = await System.Threading.Tasks.Task.Run(() =>
            Core.AdapterRoutingService.SetSystemDefaultAdapter(adapterName));
        if (ok)
        {
            ViewModel.CurrentConfig.DefaultNetworkAdapter = adapterName;
            ViewModel.SaveConfig();
        }
        _tray?.ShowBalloon("Default Adapter", msg,
            ok ? Core.TrayBalloonIcon.Info : Core.TrayBalloonIcon.Warning,
            silent: ok);
    }

    private void HookCloseToTray()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            appWin.Closing += (_, args) =>
            {
                if (!_forceExit && ViewModel.CurrentConfig.MinimizeToTrayOnClose)
                {
                    args.Cancel = true;
                    HideToTray();
                    if (!_shownTrayHint)
                    {
                        _shownTrayHint = true;
                        _tray?.ShowBalloon(
                            "WinNetControl is still running",
                            "Right-click the tray icon for quick controls, or click it to restore.");
                    }
                }
            };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] HookCloseToTray error: {ex.Message}");
        }
    }

    private void HideToTray()
    {
        InitTrayService();
        _isWindowHidden = true;
        this.Hide();
    }

    private void RestoreFromTray()
    {
        _isWindowHidden = false;
        this.Show();
        this.Activate();
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var appWin = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(
                Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            if (appWin.Presenter is Microsoft.UI.Windowing.OverlappedPresenter op &&
                op.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                op.Restore();
        }
        catch { }
    }

    private async void HandleTrayCommand(Core.TrayCommand cmd)
    {
        switch (cmd)
        {
            case Core.TrayCommand.ToggleVisibility:
                if (_isWindowHidden) RestoreFromTray();
                else HideToTray();
                break;
            case Core.TrayCommand.ShowDashboard:   RestoreFromTray(); NavigateTo("Dashboard"); break;
            case Core.TrayCommand.ShowConnections: RestoreFromTray(); NavigateTo("Connections"); break;
            case Core.TrayCommand.ShowMonitoring:  RestoreFromTray(); NavigateTo("Monitoring"); break;
            case Core.TrayCommand.ShowFirewall:    RestoreFromTray(); NavigateTo("Firewall"); break;
            case Core.TrayCommand.ShowWfpFilters:  RestoreFromTray(); NavigateTo("WfpFilters"); break;
            case Core.TrayCommand.ShowInternetFix: RestoreFromTray(); NavigateTo("Reset"); break;
            case Core.TrayCommand.ShowOptimizer:   RestoreFromTray(); NavigateTo("Optimizer"); break;
            case Core.TrayCommand.ToggleSpeedWidget:
                OnToggleGlobalWidget(this, new RoutedEventArgs());
                break;
            case Core.TrayCommand.ToggleBlockNew:
                ViewModel.BlockNewApps = !ViewModel.BlockNewApps;
                _tray?.ShowBalloon("Block New Apps",
                    ViewModel.BlockNewApps ? "Auto-blocking newly detected apps." : "Disabled auto-block for new apps.");
                break;
            case Core.TrayCommand.ToggleMinimizeToTrayOnClose:
                ViewModel.CurrentConfig.MinimizeToTrayOnClose = !ViewModel.CurrentConfig.MinimizeToTrayOnClose;
                ViewModel.SaveConfig();
                break;
            case Core.TrayCommand.ToggleStartWithWindows:
                ViewModel.StartWithWindows = !ViewModel.StartWithWindows;
                break;
            case Core.TrayCommand.ToggleKillSwitch:
                bool enable = !_killSwitchActive;
                var (ok, msg) = await System.Threading.Tasks.Task.Run(() =>
                    enable ? Core.NetworkOptimizeService.EnableKillSwitch()
                           : Core.NetworkOptimizeService.DisableKillSwitch());
                if (ok) { _killSwitchActive = enable; UpdateHeaderHealthDot(); }
                _tray?.ShowBalloon(
                    enable ? "Kill Switch ENABLED" : "Kill Switch DISABLED",
                    ok ? (enable ? "All outbound internet traffic is blocked." : "Outbound internet access restored.") : msg,
                    isWarning: enable || !ok);
                break;
            case Core.TrayCommand.FlushDns:
                var (dnsOk, dnsMsg) = await System.Threading.Tasks.Task.Run(Core.NetworkOptimizeService.FlushDns);
                _tray?.ShowBalloon("Flush DNS", dnsOk ? "DNS resolver cache flushed." : dnsMsg, !dnsOk);
                break;
            case Core.TrayCommand.RefreshConnections:
                ViewModel.ForceRefresh();
                _tray?.ShowBalloon("WinNetControl", "Connection list refreshed.");
                break;
            case Core.TrayCommand.RestoreInternet:
                var (restOk, restMsg) = await System.Threading.Tasks.Task.Run(Core.NetworkOptimizeService.DisableKillSwitch);
                if (restOk) { _killSwitchActive = false; UpdateHeaderHealthDot(); }
                _tray?.ShowBalloon("Internet Restored", restOk ? "Outbound firewall policy restored." : restMsg, !restOk);
                break;
            case Core.TrayCommand.ExitApp:
                _forceExit = true;
                this.Close();
                break;
        }
    }

    // ── Minimize to Tray ──────────────────────────────────────────────────────
    private void OnMinimizeToTrayClicked(object sender, RoutedEventArgs e)
        => HideToTray();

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

        try { await dialog.ShowAsync(); }
        catch (OperationCanceledException) { /* dialog dismissed */ }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Dialog] {ex.Message}"); }
    }

    // ── UX#12: Notification / alerts center ─────────────────────────────────

    /// <summary>
    /// Public API: pages and services call this to surface a notification in the bell flyout.
    /// Safe to call from any thread — marshals to UI thread internally.
    /// Optional <paramref name="targetAppName"/> lets clicking the Windows notification open that app's detail dialog.
    /// </summary>
    public void AddAlert(string title, string body, string iconGlyph = "\uE7BA", string color = "#F59E0B", string? targetAppName = null)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // Deduplicate identical alerts within 30 s so the same app never spams
            string dedupeKey = $"{title}|{body}";
            var now = DateTime.Now;
            if (_lastWinNotifyByKey.TryGetValue(dedupeKey, out var lastExact) &&
                (now - lastExact).TotalSeconds < 30)
                return;
            _lastWinNotifyByKey[dedupeKey] = now;

            // Cap at 20 entries (oldest evicted first)
            if (_alerts.Count >= 20) _alerts.RemoveAt(_alerts.Count - 1);
            _alerts.Insert(0, new AppAlert
            {
                Title     = title,
                Body      = body,
                IconGlyph = iconGlyph,
                Color     = color,
                Timestamp = now
            });

            _unreadCount++;
            BellBadgeText.Text      = _unreadCount > 99 ? "99+" : _unreadCount.ToString();
            BellBadge.Visibility    = Visibility.Visible;
            AlertsEmptyLabel.Visibility = Visibility.Collapsed;

            // Surface alert via native Windows notification (burst-limited per title within 4 s)
            if (!_lastWinNotifyByTitle.TryGetValue(title, out var lastTitle) ||
                (now - lastTitle).TotalSeconds >= 4)
            {
                _lastWinNotifyByTitle[title] = now;
                bool isWarn = color.Contains("EF4444", StringComparison.OrdinalIgnoreCase)
                           || color.Contains("F59E0B", StringComparison.OrdinalIgnoreCase)
                           || color.Contains("DC2626", StringComparison.OrdinalIgnoreCase);
                InitTrayService();
                _tray?.ShowBalloon(title, body,
                    isWarn ? Core.TrayBalloonIcon.Warning : Core.TrayBalloonIcon.Info,
                    silent: !isWarn,
                    appName: targetAppName);
            }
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
