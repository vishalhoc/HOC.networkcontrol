using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using WinNetControl.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace WinNetControl.Pages;

public sealed partial class WfpFiltersPage : Page
{
    private readonly List<WfpFilterItem> _all = new();
    private List<WfpFilterItem> _matched = new();
    private readonly ObservableCollection<WfpFilterItem> _pageItems = new();

    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _timerSubscribed;
    private bool _isNavigatedAway;
    private bool _suppressFilterEvents;
    private int _loadVersion;
    private int _currentPage;
    private const int PageSize = 100;

    public WfpFiltersPage()
    {
        this.InitializeComponent();
        FiltersList.ItemsSource = _pageItems;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isNavigatedAway = false;
        if (!_timerSubscribed)
        {
            _searchDebounce.Tick += OnSearchDebounceTick;
            _timerSubscribed = true;
        }
        _ = LoadFiltersAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isNavigatedAway = true;
        _searchDebounce.Stop();
        if (_timerSubscribed)
        {
            _searchDebounce.Tick -= OnSearchDebounceTick;
            _timerSubscribed = false;
        }
    }

    private async Task LoadFiltersAsync()
    {
        int myVer = Interlocked.Increment(ref _loadVersion);
        LoadProgress.Visibility = Visibility.Visible;
        StatusBar.Text = "Enumerating live WFP filters from Base Filtering Engine…";

        var (ok, items, error) = await Task.Run(WfpFilterService.LoadAllFilters);
        if (myVer != _loadVersion || _isNavigatedAway) return;

        LoadProgress.Visibility = Visibility.Collapsed;
        if (!ok)
        {
            StatusBar.Text = $"⚠ {error}";
            return;
        }

        _all.Clear();
        _all.AddRange(items.OrderBy(f => f.IsEnabled ? 0 : 1)
                           .ThenByDescending(f => f.IsWncFilter)
                           .ThenBy(f => f.DisplayName));

        PopulateDynamicDropdowns();
        ApplyFilters();

        int active   = _all.Count(f => f.IsEnabled);
        int disabled = _all.Count - active;
        int blocks   = _all.Count(f => f.ActionLabel == "BLOCK");
        int callouts = _all.Count(f => f.ActionLabel == "CALLOUT");

        ActiveBadge.Text   = $"Active: {active}";
        DisabledBadge.Text = $"Disabled: {disabled}";
        BlockBadge.Text    = $"Block: {blocks}";
        CalloutBadge.Text  = $"Callout: {callouts}";
        RestoreAllBtn.IsEnabled = disabled > 0;
        StatusBar.Text = $"{_all.Count} WFP filters total ({active} active · {disabled} disabled/backed up)";
    }

    private void PopulateDynamicDropdowns()
    {
        _suppressFilterEvents = true;
        try
        {
            string prevProv = ProviderFilterBox.SelectedItem?.ToString() ?? "All Providers";
            ProviderFilterBox.Items.Clear();
            ProviderFilterBox.Items.Add("All Providers");
            foreach (var p in _all.Select(f => f.ProviderDisplay).Distinct().OrderBy(x => x))
                ProviderFilterBox.Items.Add(p);
            ProviderFilterBox.SelectedItem = ProviderFilterBox.Items.Contains(prevProv) ? prevProv : "All Providers";

            string prevLayer = LayerFilterBox.SelectedItem?.ToString() ?? "All Layers";
            LayerFilterBox.Items.Clear();
            LayerFilterBox.Items.Add("All Layers");
            foreach (var l in _all.Select(f => f.LayerDisplay).Distinct().OrderBy(x => x))
                LayerFilterBox.Items.Add(l);
            LayerFilterBox.SelectedItem = LayerFilterBox.Items.Contains(prevLayer) ? prevLayer : "All Layers";
        }
        finally { _suppressFilterEvents = false; }
    }

    private void ApplyFilters()
    {
        if (_suppressFilterEvents) return;
        IEnumerable<WfpFilterItem> src = _all;

        src = (StateFilterBox?.SelectedIndex ?? 0) switch
        {
            1 => src.Where(f => f.IsEnabled),
            2 => src.Where(f => !f.IsEnabled),
            3 => src.Where(f => f.IsWncFilter),
            4 => src.Where(f => f.IsPersistent),
            5 => src.Where(f => f.IsBootTime),
            _ => src
        };

        src = (ActionFilterBox?.SelectedIndex ?? 0) switch
        {
            1 => src.Where(f => f.ActionLabel == "BLOCK"),
            2 => src.Where(f => f.ActionLabel == "PERMIT"),
            3 => src.Where(f => f.ActionLabel == "CALLOUT"),
            _ => src
        };

        string prov = ProviderFilterBox?.SelectedItem?.ToString() ?? "All Providers";
        if (prov != "All Providers") src = src.Where(f => f.ProviderDisplay == prov);

        string layer = LayerFilterBox?.SelectedItem?.ToString() ?? "All Layers";
        if (layer != "All Layers") src = src.Where(f => f.LayerDisplay == layer);

        string q = (SearchBox?.Text ?? "").Trim();
        if (q.Length > 0)
        {
            src = src.Where(f =>
                f.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.FilterKey.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.ProviderDisplay.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.LayerDisplay.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                f.ConditionSummary.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        _matched = src.ToList();
        _currentPage = 0;
        RenderPage();
    }

    private void RenderPage()
    {
        if (PagerLabel == null || PagerPrev == null || PagerNext == null) return;

        int totalPages = Math.Max(1, (_matched.Count + PageSize - 1) / PageSize);
        if (_currentPage >= totalPages) _currentPage = totalPages - 1;
        int start = _currentPage * PageSize;
        int end = Math.Min(start + PageSize, _matched.Count);

        _pageItems.Clear();
        for (int i = start; i < end; i++) _pageItems.Add(_matched[i]);

        PagerLabel.Text     = $"Page {_currentPage + 1} of {totalPages}  ({_matched.Count} matched)";
        PagerPrev.IsEnabled = _currentPage > 0;
        PagerNext.IsEnabled = _currentPage < totalPages - 1;
    }

    private void OnPagerPrev(object sender, RoutedEventArgs e)
    {
        if (_currentPage > 0) { _currentPage--; RenderPage(); }
    }

    private void OnPagerNext(object sender, RoutedEventArgs e)
    {
        int totalPages = Math.Max(1, (_matched.Count + PageSize - 1) / PageSize);
        if (_currentPage < totalPages - 1) { _currentPage++; RenderPage(); }
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StateFilterBox == null || PagerLabel == null) return;
        ApplyFilters();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnSearchDebounceTick(object? sender, object e)
    {
        _searchDebounce.Stop();
        ApplyFilters();
    }

    // ── Toggle Enable / Disable ───────────────────────────────────────────────
    private async void OnToggleEnabled(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;
        var item = _all.FirstOrDefault(f => f.FilterKey == key);
        if (item == null) return;
        await ToggleFilterAsync(item);
    }

    private async Task ToggleFilterAsync(WfpFilterItem item)
    {
        if (item.IsEnabled)
        {
            // Warn if filter is permanent, boot-time, or not auto-restorable
            if (item.IsPermanent || item.IsBootTime || !item.CanAutoRestore || !item.IsWncFilter)
            {
                var warnings = new List<string>();
                if (item.IsPermanent) warnings.Add("• Marked PERMANENT by its provider (BFE may reject removal).");
                if (item.IsBootTime)  warnings.Add("• Boot-time filter (protects traffic before Windows services start).");
                if (!item.CanAutoRestore) warnings.Add($"• {item.RestoreNote}");
                if (!item.IsWncFilter) warnings.Add($"• Owned by '{item.ProviderDisplay}'. Disabling system/VPN/AV filters can interrupt networking.");

                var dlg = new ContentDialog
                {
                    Title = $"Disable WFP Filter '{item.DisplayName}'?",
                    Content = string.Join("\n", warnings) + "\n\nWinNetControl will save a full XML backup snapshot first. Continue?",
                    PrimaryButtonText = "Disable Filter",
                    SecondaryButtonText = "Cancel",
                    XamlRoot = this.XamlRoot
                };
                if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            }

            ActionStatus.Text = $"Disabling '{item.DisplayName}'…";
            var (ok, msg) = await Task.Run(() => WfpFilterService.DisableFilter(item));
            ActionStatus.Text = ok ? $"✅ {msg}" : $"❌ {msg}";
            App.MainWindow?.ShowToast("WFP Filter", msg, ok ? "success" : "error");
            await LoadFiltersAsync();
        }
        else
        {
            ActionStatus.Text = $"Re-enabling '{item.DisplayName}'…";
            var (ok, msg) = await Task.Run(() => WfpFilterService.EnableFilter(item));
            ActionStatus.Text = ok ? $"✅ {msg}" : $"❌ {msg}";
            App.MainWindow?.ShowToast("WFP Filter", msg, ok ? "success" : "error");
            await LoadFiltersAsync();
        }
    }

    private async void OnRestoreAllDisabled(object sender, RoutedEventArgs e)
    {
        var disabled = _all.Where(f => !f.IsEnabled).ToList();
        if (disabled.Count == 0)
        {
            ActionStatus.Text = "No disabled WFP filters to re-enable.";
            return;
        }

        int okCount = 0;
        foreach (var item in disabled)
        {
            var (ok, _) = await Task.Run(() => WfpFilterService.EnableFilter(item));
            if (ok) okCount++;
        }
        ActionStatus.Text = $"Re-enabled {okCount}/{disabled.Count} disabled WFP filter(s).";
        App.MainWindow?.ShowToast("WFP Filters", $"Re-enabled {okCount}/{disabled.Count} filters.", okCount == disabled.Count ? "success" : "warning");
        await LoadFiltersAsync();
    }

    // ── Add Custom Filter ─────────────────────────────────────────────────────
    private async void OnAddFilter(object sender, RoutedEventArgs e)
    {
        string name = FilterNameBox.Text.Trim();
        bool isOutbound = (FilterDirectionBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "out";
        bool isBlock = (FilterActionBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "block";
        byte proto = byte.TryParse((FilterProtoBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out byte p) ? p : (byte)0;
        string ip = FilterIpBox.Text.Trim();
        int port = double.IsNaN(FilterPortBox.Value) ? 0 : (int)FilterPortBox.Value;

        if (string.IsNullOrEmpty(name)) { ActionStatus.Text = "Enter a filter name."; return; }
        if (!string.IsNullOrEmpty(ip) && !System.Net.IPAddress.TryParse(ip, out _))
        { ActionStatus.Text = "Enter a valid IPv4 address (or leave blank)."; return; }

        ActionStatus.Text = "Adding WFP filter…";
        var (ok, msg) = await Task.Run(() => WfpFilterService.AddCustomFilter(name, isOutbound, isBlock, ip, port, proto));
        ActionStatus.Text = ok ? $"✅ {msg}" : $"❌ {msg}";
        if (ok)
        {
            FilterNameBox.Text = "";
            FilterIpBox.Text = "";
            FilterPortBox.Value = 0;
            await LoadFiltersAsync();
        }
    }

    // ── Delete Permanently ────────────────────────────────────────────────────
    private async void OnDeleteFilter(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;
        var item = _all.FirstOrDefault(f => f.FilterKey == key);
        if (item == null) return;

        var dlg = new ContentDialog
        {
            Title = "Permanently Delete WFP Filter?",
            Content = $"This permanently removes '{item.DisplayName}' from the engine and backup store (cannot be re-enabled from WinNetControl). Consider Disabling it instead.",
            PrimaryButtonText = "Delete Permanently",
            SecondaryButtonText = "Cancel",
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var (ok, msg) = await Task.Run(() => WfpFilterService.DeleteFilterPermanently(item));
        ActionStatus.Text = ok ? $"✅ {msg}" : $"❌ {msg}";
        await LoadFiltersAsync();
    }

    // ── Details Inspector ─────────────────────────────────────────────────────
    private void OnShowDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string key) return;
        var item = _all.FirstOrDefault(f => f.FilterKey == key);
        if (item != null) _ = ShowDetailsAsync(item);
    }

    private void OnFilterDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (FiltersList.SelectedItem is WfpFilterItem item)
            _ = ShowDetailsAsync(item);
    }

    private async Task ShowDetailsAsync(WfpFilterItem f)
    {
        var panel = new StackPanel { Spacing = 6, MinWidth = 460 };
        void AddRow(string label, string value)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray) });
            var val = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(val, 1);
            g.Children.Add(val);
            panel.Children.Add(g);
        }

        AddRow("Name", f.DisplayName);
        AddRow("State", f.StateLabel);
        AddRow("Filter Key", f.FilterKey);
        AddRow("Filter ID", f.FilterId);
        AddRow("Action", $"{f.ActionType} {(string.IsNullOrEmpty(f.CalloutKey) ? "" : $"({f.CalloutKey})")}");
        AddRow("Provider", $"{f.ProviderDisplay} ({f.ProviderKey})");
        AddRow("Layer", $"{f.LayerDisplay} ({f.LayerKey})");
        AddRow("SubLayer", $"{f.SubLayerName} ({f.SubLayerKey})");
        AddRow("Weight", $"{f.WeightType}: {f.WeightDisplay}");
        AddRow("Flags", f.FlagsText);
        AddRow("Description", f.Description);
        AddRow("Auto-Restore", f.CanAutoRestore ? "Yes (snapshot-backed)" : $"Limited — {f.RestoreNote}");

        if (f.Conditions.Count > 0)
        {
            panel.Children.Add(new TextBlock { Text = $"Conditions ({f.Conditions.Count})", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
            foreach (var c in f.Conditions)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"• {WfpFilterService.FriendlyFieldName(c.FieldKey)}  {c.MatchType}  {c.ValueText}  [{c.ValueType}]",
                    FontSize = 11,
                    FontFamily = new FontFamily("Consolas"),
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
            }
        }

        var dlg = new ContentDialog
        {
            Title = "WFP Filter Details",
            Content = new ScrollViewer { Content = panel, MaxHeight = 460 },
            PrimaryButtonText = f.IsEnabled ? "Disable Filter" : "Enable Filter",
            SecondaryButtonText = "Copy Key / XML",
            CloseButtonText = "Close",
            XamlRoot = this.XamlRoot
        };

        var res = await dlg.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            await ToggleFilterAsync(f);
        }
        else if (res == ContentDialogResult.Secondary)
        {
            var dp = new DataPackage();
            dp.SetText(string.IsNullOrWhiteSpace(f.RawXml) ? f.FilterKey : f.RawXml);
            Clipboard.SetContent(dp);
            App.MainWindow?.ShowToast("Copied", "WFP filter XML copied to clipboard.", "success");
        }
    }

    // ── Export & Navigation ───────────────────────────────────────────────────
    private void OnExportJson(object sender, RoutedEventArgs e)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string path = Path.Combine(desktop, $"WinNetControl_WfpFilters_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            var payload = _matched.Select(f => new
            {
                f.DisplayName, f.FilterKey, f.FilterId, f.StateLabel,
                f.ActionLabel, f.ActionType, f.CalloutKey,
                Provider = f.ProviderDisplay, f.ProviderKey,
                Layer = f.LayerDisplay, f.LayerKey,
                SubLayer = f.SubLayerName, f.SubLayerKey,
                f.WeightDisplay, f.FlagsText, f.ConditionSummary, f.Description
            });
            File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            ActionStatus.Text = $"✅ Exported {_matched.Count} WFP filters to: {path}";
            App.MainWindow?.ShowToast("Exported", $"Saved {_matched.Count} WFP filters.", "success");
        }
        catch (Exception ex) { ActionStatus.Text = $"❌ Export failed: {ex.Message}"; }
    }

    private void OnOpenFirewallPage(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.NavigateTo("Firewall");
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = LoadFiltersAsync();
}
