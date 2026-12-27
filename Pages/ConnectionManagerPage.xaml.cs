using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WinNetControl.ViewModels;
using WinNetControl.Models;
using WinNetControl.Core;
using WinNetControl.Views;
using System;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Navigation;

namespace WinNetControl.Pages;

public sealed partial class ConnectionManagerPage : Page
{
    public MainViewModel ViewModel { get; private set; } = null!;

    // Context menu target
    private ProcessNetworkInfo? _ctxProcess;

    // Search debounce timer
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private bool _debounceSubscribed;

    // Temp block timers
    private readonly System.Collections.Generic.Dictionary<int, DispatcherTimer> _tempBlockTimers = new();

    // Sub-window references
    private SpeedWidgetWindow? _globalWidget;
    private readonly System.Collections.Generic.Dictionary<int, SpeedWidgetWindow> _appWidgets = new();
    private AdapterManagerWindow? _adapterWindow;
    private NetworkToolsWindow? _netToolsWindow;
    private HistoryLogWindow? _historyLogWindow;
    private RuleManagerWindow? _ruleManagerWindow;

    private System.Threading.CancellationTokenSource? _undoToastCts;

    private bool _allSelected;

    public ConnectionManagerPage()
    {
        this.InitializeComponent();
    }

    private void OnSearchDebounceTick(object? s, object e)
    {
        _searchDebounce.Stop();
        if (ViewModel != null && SearchBox != null)
            ViewModel.SearchText = SearchBox.Text;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_debounceSubscribed)
        {
            _searchDebounce.Tick += OnSearchDebounceTick;
            _debounceSubscribed = true;
        }
        if (e.Parameter is MainViewModel vm)
        {
            ViewModel = vm;
            // UX#1: subscribe to watch for empty state
            ViewModel.FilteredProcesses.CollectionChanged += OnFilteredProcessesChanged;
            UpdateEmptyState();
            UpdateChipHighlight(ViewModel.SelectedFilter);
        }
        BlockedConnectionStore.ConnectionBlockChanged += OnExternalBlockChanged;

        // UX#2: show skeleton until first batch of data arrives
        if (SkeletonPanel != null && (ViewModel == null || ViewModel.FilteredProcesses.Count == 0))
        {
            SkeletonPanel.Visibility = Visibility.Visible;
            ShimmerAnim.Begin();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        BlockedConnectionStore.ConnectionBlockChanged -= OnExternalBlockChanged;
        _searchDebounce.Stop();
        if (_debounceSubscribed)
        {
            _searchDebounce.Tick -= OnSearchDebounceTick;
            _debounceSubscribed = false;
        }
        // UX#1: unsubscribe so GC can collect without holding page alive
        if (ViewModel != null)
            ViewModel.FilteredProcesses.CollectionChanged -= OnFilteredProcessesChanged;

        // Bug#4 fix: stop and clear all pending temp-block timers to prevent leaks
        foreach (var t in _tempBlockTimers.Values) t.Stop();
        _tempBlockTimers.Clear();
    }

    // UX#1: empty-state helper
    private void OnFilteredProcessesChanged(
        object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => UpdateEmptyState();

    private void UpdateEmptyState()
    {
        if (EmptyState == null || ViewModel == null) return;
        bool isEmpty = ViewModel.FilteredProcesses.Count == 0;

        // UX#2: hide skeleton as soon as any process data arrives
        if (!isEmpty && SkeletonPanel != null)
        {
            SkeletonPanel.Visibility = Visibility.Collapsed;
            ShimmerAnim.Stop();
        }

        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (isEmpty && !string.IsNullOrWhiteSpace(ViewModel.SearchText))
            EmptyStateSub.Text = $"No results for \"{ViewModel.SearchText}\" — try a different name.";
        else
            EmptyStateSub.Text = "Start an app or remove your search filter to see traffic here.";
    }

    private void OnExternalBlockChanged(string processName, string remoteIp, int remotePort, int localPort, bool isBlocked)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ViewModel == null) return;
            foreach (var process in ViewModel.Processes.Where(p =>
                         string.IsNullOrWhiteSpace(processName) ||
                         string.Equals(p.ProcessName, processName, StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var connection in process.Connections.Where(c =>
                             string.Equals(c.RemoteAddress, remoteIp, StringComparison.OrdinalIgnoreCase) &&
                             c.RemotePort == remotePort && c.LocalPort == localPort))
                {
                    connection.IsBlocked = isBlocked;
                    if (!isBlocked) { connection.BlockInbound = false; connection.BlockOutbound = false; }
                }

                foreach (var connection in process.CurrentConnections.Where(c =>
                             string.Equals(c.RemoteAddress, remoteIp, StringComparison.OrdinalIgnoreCase) &&
                             c.RemotePort == remotePort && c.LocalPort == localPort))
                {
                    connection.IsBlocked = isBlocked;
                    if (!isBlocked) { connection.BlockInbound = false; connection.BlockOutbound = false; }
                }

                process.RefreshConnectionStats();
            }
        });
    }

    // ── Global Default Network Adapter flyout ─────────────────────────────────
    private void OnDefaultAdapterFlyoutOpening(object sender, object e)
    {
        if (DefaultAdapterFlyout == null) return;
        DefaultAdapterFlyout.Items.Clear();

        string current = ViewModel?.CurrentConfig?.DefaultNetworkAdapter ?? "Automatic";
        bool isAuto = string.IsNullOrWhiteSpace(current) || current.Equals("Automatic", StringComparison.OrdinalIgnoreCase);

        var autoItem = new ToggleMenuFlyoutItem { Text = "Automatic (Windows Default)", IsChecked = isAuto };
        autoItem.Click += async (_, _) => await ApplySystemDefaultAdapterAsync("Automatic");
        DefaultAdapterFlyout.Items.Add(autoItem);
        DefaultAdapterFlyout.Items.Add(new MenuFlyoutSeparator());

        var adapters = AdapterRoutingService.GetActiveAdapters();
        if (adapters.Count == 0)
        {
            DefaultAdapterFlyout.Items.Add(new MenuFlyoutItem { Text = "(No active adapters)", IsEnabled = false });
            return;
        }

        foreach (var a in adapters)
        {
            string alias = a.Name;
            var item = new ToggleMenuFlyoutItem
            {
                Text = a.DisplayLabel,
                IsChecked = !isAuto && string.Equals(current, alias, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += async (_, _) => await ApplySystemDefaultAdapterAsync(alias);
            DefaultAdapterFlyout.Items.Add(item);
        }
    }

    private async System.Threading.Tasks.Task ApplySystemDefaultAdapterAsync(string adapterName)
    {
        var (ok, msg) = await System.Threading.Tasks.Task.Run(() =>
            AdapterRoutingService.SetSystemDefaultAdapter(adapterName));
        if (ok && ViewModel != null)
        {
            ViewModel.CurrentConfig.DefaultNetworkAdapter = adapterName;
            ViewModel.SaveConfig();
            DefaultAdapterBtnText.Text = adapterName == "Automatic" ? "Default NIC" : adapterName;
        }
        App.MainWindow?.ShowToast("Default Adapter", msg, ok ? "info" : "warning");
    }

    // ── Force Refresh ──────────────────────────────────────────────────────────
    private void OnForceRefresh(object sender, RoutedEventArgs e) => ViewModel?.ForceRefresh();

    // ── DNS Flush ─────────────────────────────────────────────────────────────

    private async void OnFlushDnsClicked(object sender, RoutedEventArgs e)
    {
        var (ok, output) = await System.Threading.Tasks.Task.Run(
            () => NetworkAdapterService.FlushDns());
        var dlg = new ContentDialog
        {
            Title           = ok ? "✓  DNS Cache Flushed" : "✗  DNS Flush Failed",
            Content         = ok
                ? "DNS resolver cache has been cleared. New lookups will use fresh DNS results."
                : $"Error: {output}",
            CloseButtonText = "OK",
            XamlRoot        = this.XamlRoot
        };
        await dlg.ShowAsync();
    }

    // ── Search (debounced) ────────────────────────────────────────────────────
    private void OnSearchTextChanged_Auto(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    // ── Clear Filters ─────────────────────────────────────────────────────────
    private void OnClearSearchClicked(object sender, RoutedEventArgs e)
    {
        // Bug#5 fix: stop debounce FIRST so the pending tick doesn't restore the old text
        _searchDebounce.Stop();
        SearchBox.Text             = string.Empty;
        ViewModel.SearchText       = string.Empty;
        ViewModel.SelectedFilter   = "All";
        ViewModel.SelectedSort     = "Data Used (High-Low)";
        ViewModel.SelectedProtocol = "All Proto";
        UpdateChipHighlight("All");
    }

    // UX#6: quick-filter chip handler — sets SelectedFilter and highlights active chip
    private void OnChipFilter(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string filter)
        {
            ViewModel.SelectedFilter = filter;
            UpdateChipHighlight(filter);
        }
    }

    private void UpdateChipHighlight(string activeFilter)
    {
        // Apply AccentButtonStyle to the active chip, reset others to default
        var accent  = (Style)Application.Current.Resources["AccentButtonStyle"];
        Style? def  = null; // null resets to default Button style

        var chips = new[] {
            (ChipAll,        "All"),
            (ChipActive,     "Active Speed"),
            (ChipInternet,   "Internet Only"),
            (ChipLocal,      "Local Only"),
            (ChipBlocked,    "Blocked Only"),
            (ChipPhantom,    "Phantom (Offline)"),
            (ChipSystem,     "Windows System"),
            (ChipThirdParty, "Third-Party App"),
            (ChipSuspicious, "Suspicious"),
        };

        foreach (var (chip, tag) in chips)
        {
            if (chip == null) continue;
            chip.Style = tag == activeFilter ? accent : def;
            chip.Opacity = tag == activeFilter ? 1.0 : 0.72;
        }
    }

    private void OnOpenFirewallNav(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.NavigateTo("Firewall");
    }

    private void OnOpenWfpNav(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.NavigateTo("WfpFilters");
    }

    private void OnDataLimitBadgeClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw)
            mw.NavigateTo("Settings");
    }

    // ── Reset Data ────────────────────────────────────────────────────────────
    private void OnResetDataClicked(object sender, RoutedEventArgs e) => ViewModel.ResetAllData();

    // ── Export CSV ───────────────────────────────────────────────────────────
    private async void OnExportCsvClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker();
            picker.SuggestedFileName = $"WinNetControl_Export_{DateTime.Now:yyyyMMdd_HHmmss}";
            picker.FileTypeChoices.Add("CSV File", new System.Collections.Generic.List<string> { ".csv" });
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Desktop;
            WinRT.Interop.InitializeWithWindow.Initialize(picker,
                WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            // Build CSV content
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Process,PID,Upload KB/s,Download KB/s,Total Data MB,Blocked,Connections,Path");
            foreach (var p in ViewModel.FilteredProcesses)
            {
                sb.AppendLine($"\"{p.ProcessName}\",{p.ProcessId},{p.UploadSpeed:F1},{p.DownloadSpeed:F1}," +
                              $"{p.TotalDataUsed / 1048576.0:F2}," +
                              $"{p.IsBlocked},{p.ConnectionCount},\"{p.ProcessPath}\"");
            }
            await Windows.Storage.FileIO.WriteTextAsync(file, sb.ToString());
            if (App.MainWindow is MainWindow mw)
                mw.ShowToast("Export Complete", $"Saved to {file.Name}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Export] {ex.Message}");
        }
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
        else { _globalWidget.Close(); _globalWidget = null; }
    }

    // ── Per-App Widget ────────────────────────────────────────────────────────
    private void OnAppWidgetClicked(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessNetworkInfo process)
        {
            if (_appWidgets.TryGetValue(process.ProcessId, out var ew))
            {
                ew.Close();
                _appWidgets.Remove(process.ProcessId);
                process.ShowFloatingWidget = false;
            }
            else
            {
                var w = new SpeedWidgetWindow(process);
                w.Closed += (s, a) => { _appWidgets.Remove(process.ProcessId); process.ShowFloatingWidget = false; };
                _appWidgets[process.ProcessId] = w;
                process.ShowFloatingWidget = true;
                w.Activate();
            }
        }
    }

    // ── Block (all directions) ────────────────────────────────────────────────
    private void OnBlockToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch ts && ts.DataContext is ProcessNetworkInfo process)
        {
            // Guard against WinUI ToggleSwitch.Toggled firing during binding/container
            // materialization (scrolling, filtering, or initial load) — only act when
            // the switch state actually differs from the persisted blocked state.
            bool persistedBlocked = ViewModel.CurrentConfig.BlockedApps.Contains(process.ProcessName);
            if (ts.IsOn == persistedBlocked) return;

            ViewModel.ToggleBlock(process);

            // Emit exactly ONE alert (bell history + clickable native Windows notification).
            if (process.IsBlocked)
            {
                App.MainWindow?.AddAlert(
                    "App Blocked",
                    $"{process.ProcessName} is now blocked from network access.",
                    "\uF140", "#EF4444", process.ProcessName);
            }
            else
            {
                App.MainWindow?.AddAlert(
                    "App Unblocked",
                    $"{process.ProcessName} has been unblocked.",
                    "\uE785", "#10B981", process.ProcessName);
            }
        }
    }

    // ── Block Inbound / Outbound (per-process) ────────────────────────────────
    private void OnBlockInboundToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessNetworkInfo process)
            ViewModel.ToggleBlockInbound(process);
    }

    private void OnBlockOutboundToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessNetworkInfo process)
            ViewModel.ToggleBlockOutbound(process);
    }

    // ── Block (per-connection) ────────────────────────────────────────────────
    private void OnConnectionBlockToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessConnection conn)
            ViewModel.ToggleConnectionBlock(conn);
    }

    private void OnConnectionInboundBlockToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessConnection conn)
        {
            bool newVal = tb.IsChecked == true;
            conn.BlockInbound = newVal;
            ViewModel.ToggleConnectionBlock(conn, blockInbound: newVal, blockOutbound: conn.BlockOutbound);
        }
    }

    private void OnConnectionOutboundBlockToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessConnection conn)
        {
            bool newVal = tb.IsChecked == true;
            conn.BlockOutbound = newVal;
            ViewModel.ToggleConnectionBlock(conn, blockInbound: conn.BlockInbound, blockOutbound: newVal);
        }
    }

    // ── Copy Connection Address ───────────────────────────────────────────────
    private void OnCopyConnectionAddress(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.DataContext is ProcessConnection conn)
        {
            var dp = new DataPackage();
            dp.SetText(conn.RemoteAddressPort);
            Clipboard.SetContent(dp);
            App.MainWindow?.ShowToast("Copied", $"Remote: {conn.RemoteAddressPort}", "info");
        }
    }

    private void OnCopyConnectionLocalAddress(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.DataContext is ProcessConnection conn)
        {
            var dp = new DataPackage();
            dp.SetText(conn.LocalAddressPort);
            Clipboard.SetContent(dp);
            App.MainWindow?.ShowToast("Copied", $"Local: {conn.LocalAddressPort}", "info");
        }
    }

    private void OnCopyConnectionFullLine(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.DataContext is ProcessConnection conn)
        {
            string line = $"{conn.Protocol} {conn.DirectionText} {conn.ScopeLabel} {conn.NormalizedState} " +
                          $"{conn.LocalAddressPort} -> {conn.RemoteDisplayText} {conn.GeoCountry} " +
                          $"UP={conn.UploadSpeed:F1}KB/s DN={conn.DownloadSpeed:F1}KB/s";
            var dp = new DataPackage();
            dp.SetText(line.Trim());
            Clipboard.SetContent(dp);
            App.MainWindow?.ShowToast("Copied", "Connection details copied to clipboard.", "info");
        }
    }

    private async void OnConnectionBlockRemoteIp(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.DataContext is not ProcessConnection conn) return;
        string ip = conn.RemoteAddress?.Trim() ?? "";
        if (!System.Net.IPAddress.TryParse(ip, out _))
        {
            App.MainWindow?.ShowToast("Firewall", "No valid remote IP to block.", "warning");
            return;
        }
        string safeIp = ip.Replace(':', '-').Replace('.', '-');
        string ruleName = $"WinNetControl_ConnOut_QuickIp_{safeIp}";
        var (ok, err) = await System.Threading.Tasks.Task.Run(() => FirewallService.AddOutboundBlockRule(ruleName, ip));
        App.MainWindow?.AddAlert(
            ok ? "IP Blocked" : "Block IP Failed",
            ok ? $"Outbound traffic to {ip} is now blocked." : err,
            ok ? "\uF140" : "\uE7BA",
            ok ? "#EF4444" : "#F59E0B");
    }

    // ── Per-App Expanded Connection Panel Quick Actions ───────────────────────
    private async void OnAppPanelDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ProcessNetworkInfo proc) return;
        var dialog = new AppDetailDialog(
            proc,
            blockCallback:   p => ViewModel.ToggleBlock(p),
            unblockCallback: p => ViewModel.ToggleBlock(p))
        {
            XamlRoot = this.XamlRoot
        };
        await dialog.ShowAsync();
    }

    private void OnAppPanelCopyAll(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ProcessNetworkInfo proc) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"App: {proc.ProcessName} (PID {proc.ProcessId}) - {proc.ProcessPath}");
        foreach (var c in proc.Connections)
        {
            sb.AppendLine($"{c.Protocol,-4} {c.DirectionText,-3} {c.ScopeLabel,-8} {c.NormalizedState,-11} {c.LocalAddressPort} -> {c.RemoteDisplayText} {c.GeoCountry}".TrimEnd());
        }
        var dp = new DataPackage();
        dp.SetText(sb.ToString());
        Clipboard.SetContent(dp);
        App.MainWindow?.ShowToast("Copied", $"{proc.Connections.Count} connection(s) copied for {proc.ProcessName}.", "info");
    }

    private async System.Threading.Tasks.Task ApplyAppAdapterAsync(ProcessNetworkInfo proc, string? adapterAlias)
    {
        bool isClear = string.IsNullOrWhiteSpace(adapterAlias);
        string mode = AdapterRoutingService.ResolveDefaultMode(proc.ProcessName, proc.ProcessPath);
        if (!isClear && ViewModel?.CurrentConfig?.PreferredAdapterModes != null
            && ViewModel.CurrentConfig.PreferredAdapterModes.TryGetValue(proc.ProcessName, out var savedMode)
            && (savedMode == AdapterRoutingService.ModeProxy || savedMode == AdapterRoutingService.ModeFirewall))
        {
            // Keep explicit user preference unless app is MSIX (proxy launch is unsupported for WindowsApps)
            mode = AdapterRoutingService.IsPackagedApp(proc.ProcessPath)
                ? AdapterRoutingService.ModeFirewall
                : savedMode;
        }
        bool useFirewall = !isClear && mode == AdapterRoutingService.ModeFirewall;

        var (ok, port, msg) = await System.Threading.Tasks.Task.Run(() =>
        {
            var res = AdapterRoutingService.SetAppPreferredAdapter(
                proc.ProcessName, proc.ProcessPath ?? "", adapterAlias, strictFirewallBlock: useFirewall);

            // Only auto-relaunch when using bound HTTP proxy on a non-MSIX proxy-capable app (browsers/Electron)
            if (res.ok && !isClear && !useFirewall
                && !string.IsNullOrWhiteSpace(proc.ProcessPath)
                && !AdapterRoutingService.IsPackagedApp(proc.ProcessPath))
            {
                var launch = AdapterRoutingService.LaunchAppOnAdapter(
                    proc.ProcessName, proc.ProcessPath, adapterAlias!, closeExisting: true);
                return (launch.ok, res.proxyPort, launch.message);
            }
            return res;
        });

        if (ok && ViewModel != null)
        {
            if (isClear)
            {
                ViewModel.CurrentConfig.PreferredAdapters.Remove(proc.ProcessName);
                ViewModel.CurrentConfig.PreferredAdapterModes.Remove(proc.ProcessName);
                proc.AdapterName = ""; // let next poll restore natural NIC name
            }
            else
            {
                ViewModel.CurrentConfig.PreferredAdapters[proc.ProcessName] = adapterAlias!;
                ViewModel.CurrentConfig.PreferredAdapterModes[proc.ProcessName] = mode;
                proc.AdapterName = useFirewall
                    ? $"{adapterAlias} \uD83D\uDD12"
                    : $"{adapterAlias} \u21C4";
            }
            ViewModel.SaveConfig();
        }
        App.MainWindow?.AddAlert(
            ok ? "Adapter Routing Updated" : "Adapter Routing Failed",
            msg,
            ok ? "\uE839" : "\uE7BA",
            ok ? "#10B981" : "#F59E0B",
            proc.ProcessName);
    }

    private void OnAppPanelOpenFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ProcessNetworkInfo proc) return;
        if (string.IsNullOrWhiteSpace(proc.ProcessPath) || !System.IO.File.Exists(proc.ProcessPath))
        {
            App.MainWindow?.ShowToast("Open Folder", "Executable path is unavailable for this process.", "warning");
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "explorer.exe", $"/select,\"{proc.ProcessPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.MainWindow?.ShowToast("Open Folder", ex.Message, "error");
        }
    }

    private void OnConnListPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ProcessNetworkInfo proc)
            proc.IsConnectionsHovered = true;
    }

    private void OnConnListPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ProcessNetworkInfo proc)
            proc.IsConnectionsHovered = false;
    }

    private void OnAppPanelClearClosed(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ProcessNetworkInfo proc) return;
        int removed = 0;
        for (int i = proc.Connections.Count - 1; i >= 0; i--)
        {
            var c = proc.Connections[i];
            if (!c.IsPinned && (c.DisconnectedAt != DateTime.MinValue || c.NormalizedState == "CLOSED"))
            {
                proc.Connections.RemoveAt(i);
                removed++;
            }
        }
        proc.RefreshConnectionStats();
        App.MainWindow?.ShowToast("Connections", removed > 0 ? $"Cleared {removed} closed connection(s)." : "No closed connections to clear.", "info");
    }

    // ── Pin ───────────────────────────────────────────────────────────────────
    private void OnPinToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessNetworkInfo process)
            ViewModel.TogglePin(process);
    }

    // ── HTTP Capture ──────────────────────────────────────────────────────────
    private void OnHttpCaptureToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.DataContext is ProcessNetworkInfo process)
        {
            ViewModel.ToggleHttpCapture(process);
            if (process.IsHttpCaptureEnabled)
            {
                try
                {
                    var w = new HttpInspectorWindow(ViewModel, process.ProcessId, process.ProcessName);
                    w.Activate();
                }
                catch (Exception ex)
                {
                    App.MainWindow?.ShowToast("HTTP Inspector", $"Opened page view ({ex.Message}).", "warning");
                    App.MainWindow?.NavigateTo("HttpInspector");
                }
            }
        }
    }

    // ── HTTP Inspector (global) ───────────────────────────────────────────────
    private void OnHttpInspectorClicked(object sender, RoutedEventArgs e)
    {
        // Navigate reliably to the built-in HTTP Inspector page (zero dead-window risk)
        if (App.MainWindow is MainWindow mw)
        {
            mw.NavigateTo("HttpInspector");
            return;
        }
        try
        {
            var w = new HttpInspectorWindow(ViewModel);
            w.Activate();
        }
        catch (Exception ex)
        {
            App.MainWindow?.ShowToast("HTTP Inspector", $"Failed to open: {ex.Message}", "error");
        }
    }

    // ── Windows Network Tools ─────────────────────────────────────────────────
    private void OnOpenWindowsFirewall(object sender, RoutedEventArgs e)       => ViewModel.OpenWindowsFirewall();
    private void OnOpenNetworkConnections(object sender, RoutedEventArgs e)    => ViewModel.OpenNetworkConnections();
    private void OnOpenNetworkSettings(object sender, RoutedEventArgs e)       => ViewModel.OpenNetworkSettings();
    private void OnOpenNetworkTroubleshooter(object sender, RoutedEventArgs e) => ViewModel.OpenNetworkTroubleshooter();

    // ── Internet Reset Dialog ─────────────────────────────────────────────────
    private async void OnResetInternetClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new InternetResetDialog(ViewModel) { XamlRoot = this.XamlRoot };
        await dialog.ShowAsync();
    }

    // ── Adapter Manager ───────────────────────────────────────────────────────
    private void OnAdapterManagerClicked(object sender, RoutedEventArgs e)
    {
        if (_adapterWindow != null)
        {
            try { _adapterWindow.Activate(); return; }
            catch (Exception)
            {
                _adapterWindow = null;
            }
        }
        _adapterWindow = new AdapterManagerWindow();
        _adapterWindow.Closed += (_, __) => _adapterWindow = null;
        _adapterWindow.Activate();
    }

    // ── Network Tools window ──────────────────────────────────────────────────
    private void OnNetworkToolsClicked(object sender, RoutedEventArgs e)
    {
        if (_netToolsWindow != null)
        {
            try { _netToolsWindow.Activate(); return; }
            catch (Exception)
            {
                _netToolsWindow = null;
            }
        }
        _netToolsWindow = new NetworkToolsWindow();
        _netToolsWindow.Closed += (_, __) => _netToolsWindow = null;
        _netToolsWindow.Activate();
    }

    // ── Hosts File Manager ────────────────────────────────────────────────────
    private void OnHostsManagerClicked(object sender, RoutedEventArgs e)
    {
        // Navigate via shell to the Hosts page
        if (App.MainWindow is MainWindow mw)
            mw.NavigateTo("Hosts");
    }

    // ── Optimize Dialog ───────────────────────────────────────────────────────
    private async void OnOptimizeClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OptimizeDialog { XamlRoot = this.XamlRoot };
        await dialog.ShowAsync();
    }

    // ── Settings ──────────────────────────────────────────────────────────────
    private void OnSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw)
            mw.NavigateTo("Settings");
    }

    // ── Bulk Select & Block ───────────────────────────────────────────────────
    private void OnRowCheckboxTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        => e.Handled = true;

    private void OnBulkSelectAll(object sender, RoutedEventArgs e)
    {
        _allSelected = !_allSelected;
        foreach (var p in ViewModel.FilteredProcesses)
            p.IsSelected = _allSelected;
    }

    private void OnBulkBlock(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.FilteredProcesses.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0)
        {
            if (App.MainWindow is MainWindow m) m.ShowToast("No Apps Selected", "Check the boxes next to the apps you want to block first.");
            return;
        }
        int count = 0;
        foreach (var p in selected)
        {
            if (!p.IsBlocked) { ViewModel.ToggleBlock(p); count++; }
        }
        // Show feedback
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast($"Blocked {count} app{(count == 1 ? "" : "s")}", $"{string.Join(", ", selected.Take(3).Select(p => p.ProcessName))}{(selected.Count > 3 ? "..." : "")}");
    }

    private void OnBulkUnblock(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.FilteredProcesses.Where(p => p.IsSelected).ToList();
        if (selected.Count == 0)
        {
            if (App.MainWindow is MainWindow m) m.ShowToast("No Apps Selected", "Check the boxes next to the apps you want to unblock first.");
            return;
        }
        int count = 0;
        foreach (var p in selected)
        {
            if (p.IsBlocked) { ViewModel.ToggleBlock(p); count++; }
        }
        // Show feedback
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast($"Unblocked {count} app{(count == 1 ? "" : "s")}", $"{string.Join(", ", selected.Take(3).Select(p => p.ProcessName))}{(selected.Count > 3 ? "..." : "")}");
    }

    private async void OnEmergencyLockdown(object sender, RoutedEventArgs e)
    {
        var confirm = new ContentDialog
        {
            Title = "⚠ Emergency Lockdown",
            Content = "This will block ALL apps that are not pinned or trusted.\nYour internet will be cut for all unpinned apps.",
            PrimaryButtonText = "Lockdown Now",
            CloseButtonText = "Cancel",
            XamlRoot = this.XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        
        int blocked = 0;
        foreach (var p in ViewModel.FilteredProcesses)
        {
            if (!p.IsPinned && !p.IsTrusted && !p.IsBlocked)
            {
                ViewModel.ToggleBlock(p);
                blocked++;
            }
        }
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Lockdown Active", $"Blocked {blocked} apps. Only pinned/trusted apps have network access.");
    }

    // ── Block New mode handlers ────────────────────────────────────────────────
    private void OnBlockNewModeAll(object sender, RoutedEventArgs e)
    {
        ViewModel.BlockNewApps = true;
        ViewModel.BlockNewAppsMode = "All";
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Block New: All Apps", "All new apps (except system-critical) will be blocked automatically.");
    }

    private void OnBlockNewModeThirdParty(object sender, RoutedEventArgs e)
    {
        ViewModel.BlockNewApps = true;
        ViewModel.BlockNewAppsMode = "Third-Party Only";
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Block New: 3rd-Party Only", "Only new third-party apps will be blocked. Windows services are allowed.");
    }

    private void OnBlockNewModeWinServices(object sender, RoutedEventArgs e)
    {
        ViewModel.BlockNewApps = true;
        ViewModel.BlockNewAppsMode = "Windows Services";
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Block New: Windows Services", "New Windows Services will be blocked. Third-party apps are allowed.");
    }

    private void OnBlockNewModeWinApps(object sender, RoutedEventArgs e)
    {
        ViewModel.BlockNewApps = true;
        ViewModel.BlockNewAppsMode = "Windows Apps";
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Block New: Windows Apps", "New Windows Store apps will be blocked.");
    }

    private void OnBlockNewOff(object sender, RoutedEventArgs e)
    {
        ViewModel.BlockNewApps = false;
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Block New: Off", "New apps will no longer be auto-blocked.");
    }

    // ── Process Right-Click Context Menu ─────────────────────────────────────
    private void OnProcessContextMenuOpening(object sender, object e)
    {
        if (sender is MenuFlyout flyout)
        {
            _ctxProcess = null;
            if (flyout.Target is FrameworkElement fe)
            {
                DependencyObject? current = fe;
                while (current != null)
                {
                    if (current is FrameworkElement f && f.DataContext is ProcessNetworkInfo pni)
                    {
                        _ctxProcess = pni;
                        break;
                    }
                    current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
                }
            }

            // Populate dynamic per-app "Use Network Adapter" submenu inside the DataTemplate
            var adapterSub = flyout.Items
                .OfType<MenuFlyoutSubItem>()
                .FirstOrDefault(s => s.Text == "Use Network Adapter");
            if (adapterSub != null && _ctxProcess != null)
            {
                adapterSub.Items.Clear();
                var targetProc = _ctxProcess;
                string? saved = null;
                ViewModel?.CurrentConfig?.PreferredAdapters?.TryGetValue(targetProc.ProcessName, out saved);
                bool isAny = string.IsNullOrWhiteSpace(saved);
                string defaultMode = AdapterRoutingService.ResolveDefaultMode(targetProc.ProcessName, targetProc.ProcessPath);
                string modeLabel = defaultMode == AdapterRoutingService.ModeFirewall
                    ? "Mode: Firewall Lock (LAN / MSIX safe)"
                    : "Mode: Bound HTTP Proxy (Browser)";
                var modeHeader = new MenuFlyoutItem { Text = modeLabel, IsEnabled = false };
                adapterSub.Items.Add(modeHeader);
                adapterSub.Items.Add(new MenuFlyoutSeparator());

                var anyItem = new ToggleMenuFlyoutItem { Text = "Default (Any Adapter)", IsChecked = isAny };
                anyItem.Click += async (_, _) => await ApplyAppAdapterAsync(targetProc, null);
                adapterSub.Items.Add(anyItem);
                adapterSub.Items.Add(new MenuFlyoutSeparator());

                foreach (var a in AdapterRoutingService.GetActiveAdapters())
                {
                    string alias = a.Name;
                    var nicItem = new ToggleMenuFlyoutItem
                    {
                        Text = a.DisplayLabel,
                        IsChecked = !isAny && string.Equals(saved, alias, StringComparison.OrdinalIgnoreCase)
                    };
                    nicItem.Click += async (_, _) => await ApplyAppAdapterAsync(targetProc, alias);
                    adapterSub.Items.Add(nicItem);
                }
            }
        }
    }

    private void OnCtxCopyName(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess != null) { var dp = new DataPackage(); dp.SetText(_ctxProcess.ProcessName); Clipboard.SetContent(dp); }
    }

    // I5: Copy PID from context menu
    private void OnCtxCopyPid(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess != null) { var dp = new DataPackage(); dp.SetText(_ctxProcess.ProcessId.ToString()); Clipboard.SetContent(dp); }
    }

    private void OnCtxCopyPath(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess != null && !string.IsNullOrWhiteSpace(_ctxProcess.ProcessPath))
        {
            var dp = new DataPackage();
            dp.SetText(_ctxProcess.ProcessPath);
            Clipboard.SetContent(dp);
        }
    }

    private void OnCtxCopyAllConnections(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Connections for {_ctxProcess.ProcessName} (PID {_ctxProcess.ProcessId}):");
        foreach (var conn in _ctxProcess.Connections)
        {
            sb.AppendLine($"  {conn.Protocol,-4} {conn.LocalAddress}:{conn.LocalPort} → {conn.RemoteAddress}:{conn.RemotePort} [{conn.State}]");
        }
        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(sb.ToString());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast("Copied", $"{_ctxProcess.Connections.Count} connections copied to clipboard.");
    }

    private async void OnCtxQosHigh(object sender, RoutedEventArgs e)
        => await SetProcessQosAsync(QosPolicyService.HighPriorityDscp);

    private async void OnCtxQosStandard(object sender, RoutedEventArgs e)
        => await SetProcessQosAsync(QosPolicyService.StandardPriorityDscp);

    private async void OnCtxQosLow(object sender, RoutedEventArgs e)
        => await SetProcessQosAsync(QosPolicyService.LowPriorityDscp);

    private async void OnCtxQosRemove(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        string name = QosPolicyService.BuildPolicyName(_ctxProcess.ProcessName);
        var res = await QosPolicyService.RemovePolicyAsync(name);
        App.MainWindow?.ShowToast("QoS Policy", res.Success ? $"Removed QoS policy for {_ctxProcess.ProcessName}." : res.Message, res.Success ? "info" : "warning");
    }

    private void OnConnectionCapturePackets(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ProcessConnection conn) return;
        string appName = ViewModel?.Processes.FirstOrDefault(p => p.Connections.Contains(conn))?.ProcessName ?? "Connection";
        try
        {
            var win = new ConnectionPacketWindow(
                appName,
                conn.Protocol,
                conn.LocalAddress,
                conn.LocalPort,
                conn.RemoteAddress,
                conn.RemotePort);
            win.Activate();
        }
        catch (Exception ex)
        {
            App.MainWindow?.ShowToast("Packet Capture", $"Failed to start capture: {ex.Message}", "error");
        }
    }

    private async void OnConnQosHigh(object sender, RoutedEventArgs e)
        => await SetConnectionQosAsync(sender, QosPolicyService.HighPriorityDscp);

    private async void OnConnQosStandard(object sender, RoutedEventArgs e)
        => await SetConnectionQosAsync(sender, QosPolicyService.StandardPriorityDscp);

    private async void OnConnQosLow(object sender, RoutedEventArgs e)
        => await SetConnectionQosAsync(sender, QosPolicyService.LowPriorityDscp);

    private async void OnConnQosRemove(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem item || item.DataContext is not ProcessConnection conn) return;
        string name = QosPolicyService.BuildPolicyName("conn", conn.RemoteAddress, conn.RemotePort, conn.Protocol);
        var res = await QosPolicyService.RemovePolicyAsync(name);
        App.MainWindow?.ShowToast("Connection QoS", res.Success ? $"Removed QoS policy for {conn.RemoteAddressPort}." : res.Message, res.Success ? "info" : "warning");
    }

    private async System.Threading.Tasks.Task SetConnectionQosAsync(object sender, int dscp)
    {
        if (sender is not MenuFlyoutItem item || item.DataContext is not ProcessConnection conn) return;
        if (string.IsNullOrWhiteSpace(conn.RemoteAddress) || conn.RemoteAddress is "*" or "0.0.0.0" or "::")
        {
            App.MainWindow?.ShowToast("Connection QoS", "Cannot apply QoS to a listening/wildcard endpoint.", "warning");
            return;
        }
        string name = QosPolicyService.BuildPolicyName("conn", conn.RemoteAddress, conn.RemotePort, conn.Protocol);
        var res = await QosPolicyService.SetPriorityAsync(
            processPath: "",
            processName: "conn",
            dscp: dscp,
            destinationIp: conn.RemoteAddress,
            destinationPort: conn.RemotePort,
            protocol: conn.Protocol,
            policyName: name,
            persist: true);
        App.MainWindow?.ShowToast(
            res.Success ? "Connection QoS Saved" : "Connection QoS Failed",
            res.Message,
            res.Success ? "info" : "warning");
    }

    private async System.Threading.Tasks.Task SetProcessQosAsync(int dscp)
    {
        if (_ctxProcess == null) return;
        var result = await QosPolicyService.SetPriorityAsync(
            _ctxProcess.ProcessPath, _ctxProcess.ProcessName, dscp);

        ShowMessage(result.Success ? "QoS Priority Applied" : "QoS Priority Not Applied",
            result.Success
                ? result.Message
                : $"{result.Message}\n\nUse Advanced QoS Manager if you want a network-wide policy or a destination-specific rule.");
        HistoryLogService.AddLog("Connection Manager", _ctxProcess.ProcessName,
            result.Success ? $"QoS {QosPolicyService.PriorityLabel(dscp)} applied" : $"QoS failed: {result.Message}");
    }

    private void OnCtxOpenQosManager(object sender, RoutedEventArgs e)
        => (App.MainWindow)?.NavigateTo("Qos");

    private async void OnCtxLaunchViaHttpInspector(object sender, RoutedEventArgs e)
    {
        var proc = _ctxProcess;
        if (proc == null || ViewModel == null) return;

        foreach (var p in ViewModel.Processes)
            if (string.Equals(p.ProcessName, proc.ProcessName, StringComparison.OrdinalIgnoreCase))
                p.IsHttpCaptureEnabled = true;

        if (!ViewModel.CurrentConfig.HttpCaptureApps.Contains(proc.ProcessName, StringComparer.OrdinalIgnoreCase))
            ViewModel.CurrentConfig.HttpCaptureApps.Add(proc.ProcessName);
        ViewModel.ProxyService.SyncCaptureTargets(ViewModel.Processes);
        ViewModel.SaveConfig();

        var (ok, msg) = await System.Threading.Tasks.Task.Run(() =>
            ViewModel.ProxyService.LaunchAppThroughInspector(proc.ProcessName, proc.ProcessPath ?? "", closeExisting: true));

        App.MainWindow?.ShowToast("HTTP Inspector (Per-App)", msg, ok ? "success" : "warning");
        if (ok)
        {
            var w = new HttpInspectorWindow(ViewModel, proc.ProcessId, proc.ProcessName);
            w.Activate();
        }
    }

    private void OnCtxBlock(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        if (!_ctxProcess.IsBlocked)   // only block if not already blocked
            ViewModel.ToggleBlock(_ctxProcess);
    }

    private void OnCtxUnblock(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        if (_ctxProcess.IsBlocked)    // only unblock if currently blocked
            ViewModel.ToggleBlock(_ctxProcess);
    }

    private void OnCtxTrust(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        ViewModel.ToggleTrust(_ctxProcess);
        bool nowTrusted = _ctxProcess.IsTrusted;
        if (App.MainWindow is MainWindow mw)
            mw.ShowToast(nowTrusted ? "App Trusted" : "Trust Removed",
                nowTrusted 
                    ? $"{_ctxProcess.ProcessName} will skip suspicious warnings."
                    : $"{_ctxProcess.ProcessName} is no longer trusted.");
    }

    private void OnCtxOpenFirewall(object sender, RoutedEventArgs e) => ViewModel.OpenWindowsFirewall();

    private async void OnCtxKill(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        var confirm = new ContentDialog
        {
            Title             = "Kill Process?",
            Content           = $"Terminate '{_ctxProcess.ProcessName}' (PID {_ctxProcess.ProcessId})?",
            PrimaryButtonText = "Kill",
            CloseButtonText   = "Cancel",
            XamlRoot          = this.XamlRoot
        };
        if (await confirm.ShowAsync() == ContentDialogResult.Primary)
        {
            var (ok, msg) = ViewModel.KillProcess(_ctxProcess);
            var info = new ContentDialog
            {
                Title           = ok ? "Process Terminated" : "Error",
                Content         = msg,
                CloseButtonText = "OK",
                XamlRoot        = this.XamlRoot
            };
            await info.ShowAsync();
        }
    }

    // ── Details dialog ────────────────────────────────────────────────────────
    private async void OnCtxDetails(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        var dialog = new AppDetailDialog(
            _ctxProcess,
            blockCallback:   p => { ViewModel.ToggleBlock(p); },
            unblockCallback: p => { ViewModel.ToggleBlock(p); })
        {
            XamlRoot = this.XamlRoot
        };
        await dialog.ShowAsync();
    }

    // ── Block domain in Hosts ─────────────────────────────────────────────────
    private async void OnCtxBlockInHosts(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        string hostDefault = _ctxProcess.Connections
            .Where(c => !string.IsNullOrEmpty(c.RemoteAddress) && c.RemoteAddress != "*" && c.RemoteAddress != "0.0.0.0")
            .Select(c => c.RemoteAddress)
            .FirstOrDefault() ?? _ctxProcess.ProcessName.ToLowerInvariant();
        var hostBox = new TextBox
        {
            Text            = hostDefault,
            PlaceholderText = "hostname or IP to block in hosts file"
        };
        var dialog = new ContentDialog
        {
            Title              = "Block Domain in Hosts File",
            Content            = hostBox,
            PrimaryButtonText  = "Block",
            CloseButtonText    = "Cancel",
            XamlRoot           = this.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string hostname = hostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(hostname)) return;

        var (ok, error) = HostsFileService.BlockDomain(hostname);
        var result = new ContentDialog
        {
            Title           = ok ? "✓ Blocked in Hosts" : "✗ Error",
            Content         = ok ? $"'{hostname}' → 0.0.0.0 added and DNS cache flushed." : error,
            CloseButtonText = "OK",
            XamlRoot        = this.XamlRoot
        };
        await result.ShowAsync();
    }

    // ── Temporary Block ───────────────────────────────────────────────────────
    private void OnCtxBlockTemp(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null || sender is not MenuFlyoutItem item) return;
        int minutes = int.TryParse(item.Tag?.ToString(), out int m) ? m : 30;
        StartTempBlock(_ctxProcess, minutes);
    }

    private async void OnCtxBlockTempCustom(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        var box = new NumberBox { Header = "Block duration (minutes)", Value = 30, Minimum = 1, Maximum = 1440 };
        var dlg = new ContentDialog
        {
            Title             = $"Block '{_ctxProcess.ProcessName}' temporarily",
            Content           = box,
            PrimaryButtonText = "Block",
            CloseButtonText   = "Cancel",
            XamlRoot          = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        StartTempBlock(_ctxProcess, (int)box.Value);
    }

    private void StartTempBlock(ProcessNetworkInfo process, int minutes)
    {
        if (_tempBlockTimers.TryGetValue(process.ProcessId, out var old))
        {
            old.Stop();
            _tempBlockTimers.Remove(process.ProcessId);
        }
        if (!process.IsBlocked) { ViewModel.ToggleBlock(process); }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(minutes) };
        timer.Tick += (_, __) =>
        {
            timer.Stop();
            _tempBlockTimers.Remove(process.ProcessId);
            ViewModel.ToggleBlock(process);
        };
        _tempBlockTimers[process.ProcessId] = timer;
        timer.Start();
    }

    // ── VirusTotal lookup ─────────────────────────────────────────────────────
    private async void OnCtxVirusTotal(object sender, RoutedEventArgs e)
        => await RunVtScanAsync(_ctxProcess);

    // ── Ping selected process host ────────────────────────────────────────────
    private void OnCtxPingHost(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        string? host = _ctxProcess.Connections.FirstOrDefault()?.RemoteAddress;
        if (string.IsNullOrEmpty(host) || host == "*") host = _ctxProcess.ProcessName;
        if (_netToolsWindow == null)
        {
            _netToolsWindow = new NetworkToolsWindow();
            _netToolsWindow.Closed += (_, __) => _netToolsWindow = null;
        }
        // Bug#6 fix: wrap Activate in try/catch and recreate window if it was already disposed
        try { _netToolsWindow.Activate(); }
        catch
        {
            _netToolsWindow = new NetworkToolsWindow();
            _netToolsWindow.Closed += (_, __) => _netToolsWindow = null;
            _netToolsWindow.Activate();
        }
        try { _netToolsWindow.SetPingHost(host); } catch { }
    }

    // ── Local Network Scanner ─────────────────────────────────────────────────
    private void OnLocalScannerClicked(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw)
            mw.NavigateTo("Lan");
    }

    // ── Block Entire Subnet ───────────────────────────────────────────────────
    private async void OnBlockSubnetClicked(object sender, RoutedEventArgs e)
    {
        var inputTextBox = new TextBox
        {
            PlaceholderText = "e.g., 192.168.1.0/24 or 10.0.0.0/8",
            Width           = 300,
            Margin          = new Thickness(0, 10, 0, 0)
        };
        var dialog = new ContentDialog
        {
            Title             = "Block Entire Subnet",
            Content           = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "Enter the subnet to block (CIDR notation):", TextWrapping = TextWrapping.Wrap },
                    inputTextBox
                }
            },
            PrimaryButtonText = "Block Subnet",
            CloseButtonText   = "Cancel",
            XamlRoot          = this.XamlRoot
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(inputTextBox.Text)) return;

        string subnet = inputTextBox.Text.Trim();
        try
        {
            if (!subnet.Contains("/") || !subnet.Contains("."))
                throw new Exception("Please use valid CIDR notation (e.g. 192.168.1.0/24).");

            string ruleName = $"WinNetControl_BlockSubnet_{subnet.Replace("/", "_")}";
            ElevatedRunner.RunNetsh($"advfirewall firewall add rule name=\"{ruleName}_Out\" dir=out action=block remoteip={subnet}");
            ElevatedRunner.RunNetsh($"advfirewall firewall add rule name=\"{ruleName}_In\" dir=in action=block remoteip={subnet}");

            await new ContentDialog
            {
                Title = "Subnet Blocked", Content = $"Successfully blocked {subnet} in Windows Firewall.",
                CloseButtonText = "OK", XamlRoot = this.XamlRoot
            }.ShowAsync();
        }
        catch (Exception ex)
        {
            await new ContentDialog
            {
                Title = "Error Blocking Subnet", Content = ex.Message,
                CloseButtonText = "OK", XamlRoot = this.XamlRoot
            }.ShowAsync();
        }
    }

    // ── Network Map ───────────────────────────────────────────────────────────
    private void OnCtxNetworkMap(object sender, RoutedEventArgs e)
    {
        if (_ctxProcess == null) return;
        try
        {
            var w = new NetworkMapWindow(_ctxProcess);
            try
            {
                var settings = Windows.Storage.ApplicationData.Current.LocalSettings;
                if (settings.Values["MapWindowX"] is double x && settings.Values["MapWindowY"] is double y)
                    w.AppWindow.Move(new Windows.Graphics.PointInt32((int)x, (int)y));
                w.Closed += (_, _) =>
                {
                    try
                    {
                        var pos = w.AppWindow.Position;
                        settings.Values["MapWindowX"] = (double)pos.X;
                        settings.Values["MapWindowY"] = (double)pos.Y;
                    }
                    catch { }
                };
            }
            catch { /* unpackaged — skip position save/restore */ }
            w.Activate();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[NetworkMap] Failed to open: {ex.Message}");
        }
    }

    // ── History Log ───────────────────────────────────────────────────────────
    private void OnHistoryLogClicked(object sender, RoutedEventArgs e)
    {
        if (_historyLogWindow == null)
        {
            _historyLogWindow = new HistoryLogWindow();
            _historyLogWindow.Closed += (_, __) => _historyLogWindow = null;
        }
        _historyLogWindow.Activate();
    }

    // ── Rule Manager ──────────────────────────────────────────────────────────
    private void OnRuleManagerClicked(object sender, RoutedEventArgs e)
    {
        if (_ruleManagerWindow == null)
        {
            _ruleManagerWindow = new RuleManagerWindow();
            _ruleManagerWindow.Closed += (_, __) => _ruleManagerWindow = null;
        }
        _ruleManagerWindow.Activate();
    }

    // ── Per-connection Pin ────────────────────────────────────────────────────
    private void OnConnectionPinToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        if (tb.DataContext is not ProcessConnection conn) return;
        var proc = ViewModel.FilteredProcesses.FirstOrDefault(p => p.Connections.Contains(conn));
        if (proc == null) return;

        // Bug#3 fix: move the pinned item to front instead of clearing and rebuilding the
        // entire list, which would trigger a full ListView re-render and lose scroll position.
        int idx = proc.Connections.IndexOf(conn);
        if (conn.IsPinned && idx > 0)
        {
            proc.Connections.Move(idx, 0);   // move to front
        }
        else if (!conn.IsPinned)
        {
            // Un-pinned: find the first unpinned slot and move this item there
            int firstUnpinned = proc.Connections.IndexOf(
                proc.Connections.FirstOrDefault(c => !c.IsPinned && c != conn)!);
            if (firstUnpinned >= 0 && firstUnpinned < idx)
                proc.Connections.Move(idx, firstUnpinned);
        }
    }

    // ── Per-connection Block in Hosts ─────────────────────────────────────────
    private async void OnConnectionBlockInHosts(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.DataContext is not ProcessConnection conn) return;

        string rawRemote = conn.RemoteAddress?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(rawRemote) || rawRemote == "*" || rawRemote == "0.0.0.0" || rawRemote == "::")
        {
            await new ContentDialog
            {
                Title = "Cannot Block", Content = "This connection has no remote address to block.",
                CloseButtonText = "OK", XamlRoot = this.XamlRoot
            }.ShowAsync();
            return;
        }

        string appName = ViewModel.FilteredProcesses
            .FirstOrDefault(p => p.Connections.Contains(conn))?.ProcessName ?? string.Empty;

        var hostBox = new TextBox { Text = rawRemote, PlaceholderText = "hostname or IP to block" };
        var dlg = new ContentDialog
        {
            Title             = "Block in Hosts File",
            Content           = hostBox,
            PrimaryButtonText = "Block",
            CloseButtonText   = "Cancel",
            XamlRoot          = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        string hostname = hostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(hostname)) return;

        var (ok, error) = HostsFileService.BlockDomain(hostname, appName);
        await new ContentDialog
        {
            Title           = ok ? "✓ Blocked in Hosts" : "✗ Error",
            Content         = ok ? $"'{hostname}' → 0.0.0.0 added. Tagged: {appName}" : error,
            CloseButtonText = "OK",
            XamlRoot        = this.XamlRoot
        }.ShowAsync();
    }

    // ── Export / Import Rules ─────────────────────────────────────────────────
    private void OnExportRulesClicked(object sender, RoutedEventArgs e)
    {
        string? path = FirewallService.ExportRules(ViewModel.Processes);
        ShowMessage(path != null ? "Rules Exported" : "Export Failed",
                    path != null ? $"Firewall rules backed up to:\n{path}"
                                 : "Could not export firewall rules. Check permissions.");
    }

    private async void OnImportRulesClicked(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
        picker.ViewMode = Windows.Storage.Pickers.PickerViewMode.List;
        picker.FileTypeFilter.Add(".json");

        var file = await picker.PickSingleFileAsync();
        if (file != null)
        {
            int count = FirewallService.ImportRules(file.Path, config =>
            {
                if (config.BlockInbound && !ViewModel.CurrentConfig.BlockedAppsInbound.Contains(config.ProcessName))
                    ViewModel.CurrentConfig.BlockedAppsInbound.Add(config.ProcessName);
                if (config.BlockOutbound && !ViewModel.CurrentConfig.BlockedAppsOutbound.Contains(config.ProcessName))
                    ViewModel.CurrentConfig.BlockedAppsOutbound.Add(config.ProcessName);
                if (!ViewModel.CurrentConfig.BlockedApps.Contains(config.ProcessName))
                    ViewModel.CurrentConfig.BlockedApps.Add(config.ProcessName);
                if (!string.IsNullOrEmpty(config.Notes))
                    ViewModel.CurrentConfig.AppNotes[config.ProcessName] = config.Notes;
                if (config.DataLimitMb > 0)
                    ViewModel.CurrentConfig.DataLimits[config.ProcessName] = (long)(config.DataLimitMb * 1024 * 1024);
            });
            ViewModel.SaveConfig();
            ShowMessage("Import Complete", $"Successfully imported {count} rules.");
        }
    }

    // ── Column Sorting ────────────────────────────────────────────────────────
    private void OnSortHeaderTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is TextBlock tb && tb.Tag is string sortKey && !string.IsNullOrEmpty(sortKey))
            ViewModel.SelectedSort = sortKey;
    }

    // ── App Notes ────────────────────────────────────────────────────────────
    private void OnAppNotesLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.DataContext is ProcessNetworkInfo info)
        {
            ViewModel.CurrentConfig.AppNotes[info.ProcessName] = info.Notes ?? "";
            ViewModel.SaveConfig();
        }
    }

    // ── Helper ────────────────────────────────────────────────────────────────
    private async void ShowMessage(string title, string message)
    {
        try
        {
            await new ContentDialog
            {
                Title = title, Content = message,
                CloseButtonText = "OK", XamlRoot = this.XamlRoot
            }.ShowAsync();
        }
        catch { }
    }

    // ── VirusTotal ────────────────────────────────────────────────────────────

    /// <summary>Inline VT badge button click — walks up FrameworkElement.DataContext chain.</summary>
    private async void OnCheckVirusTotal(object sender, RoutedEventArgs e)
    {
        // DataContext on the Button inside a DataTemplate is the bound ProcessNetworkInfo
        ProcessNetworkInfo? process = null;
        if (sender is FrameworkElement fe && fe.DataContext is ProcessNetworkInfo info)
            process = info;

        await RunVtScanAsync(process);
    }

    private async System.Threading.Tasks.Task RunVtScanAsync(ProcessNetworkInfo? process)
    {
        if (process == null) return;

        if (string.IsNullOrWhiteSpace(ViewModel.VtApiKey))
        {
            await new ContentDialog
            {
                Title   = "VirusTotal API Key Required",
                Content = "Please add your free VirusTotal API key in Settings → API Keys → VirusTotal.\n\n" +
                          "Get a free key at: https://www.virustotal.com/gui/my-apikey",
                CloseButtonText = "OK",
                XamlRoot = this.XamlRoot
            }.ShowAsync();
            return;
        }

        if (string.IsNullOrWhiteSpace(process.ProcessPath))
        {
            await new ContentDialog
            {
                Title   = "Cannot Scan",
                Content = $"No file path available for '{process.ProcessName}'.\nSystem/protected processes cannot be scanned.",
                CloseButtonText = "OK",
                XamlRoot = this.XamlRoot
            }.ShowAsync();
            return;
        }

        await ViewModel.CheckVirusTotalAsync(process);
    }

    private void OnSparklineTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ProcessNetworkInfo proc) return;
        
        var flyout = (Flyout)Resources["BandwidthChartFlyout"];
        
        var content = (StackPanel)flyout.Content;
        var chartTitle = (TextBlock)content.Children[0];
        var chartGrid  = (Grid)content.Children[1];
        var legend     = (StackPanel)content.Children[2];
        
        var combinedPoly = (Microsoft.UI.Xaml.Shapes.Polyline)chartGrid.Children[0];
        var combinedLegend = (TextBlock)((StackPanel)legend.Children[0]).Children[1];
        var peakLabel    = (TextBlock)legend.Children[1];
        
        chartTitle.Text = $"{proc.ProcessName} — Bandwidth History";
        
        const double chartW = 360.0;
        const double chartH = 110.0;
        
        var combinedPoints = new Microsoft.UI.Xaml.Media.PointCollection();
        
        var history = proc.SpeedHistory?.ToList() ?? new System.Collections.Generic.List<double>();
        if (history.Count < 2) { history = System.Linq.Enumerable.Repeat(0.0, 30).ToList(); }
        
        double maxVal = Math.Max(history.Max(), 1.0);
        int count = history.Count;
        
        for (int i = 0; i < count; i++)
        {
            double x = i / (double)(count - 1) * chartW;
            double y = chartH - (history[i] / maxVal * chartH);
            combinedPoints.Add(new Windows.Foundation.Point(x, y));
        }
        
        combinedPoly.Points = combinedPoints;
        
        double peakKbps = history.Max();
        string peakStr  = peakKbps >= 1024 ? $"{peakKbps / 1024.0:F1} MB/s" : $"{peakKbps:F0} KB/s";
        
        double curComb = proc.UploadSpeed + proc.DownloadSpeed;
        string combStr = curComb >= 1024 ? $"{curComb / 1024.0:F1} MB/s" : $"{curComb:F0} KB/s";
        
        combinedLegend.Text = $"↕ {combStr}";
        peakLabel.Text      = $"Peak: {peakStr}";
        
        flyout.ShowAt((FrameworkElement)sender);
        e.Handled = true;
    }
}
