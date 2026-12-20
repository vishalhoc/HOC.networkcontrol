using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using WinNetControl.Core;
using WinNetControl.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace WinNetControl.Pages;

public class FirewallRuleItem
{
    public string Name        { get; set; } = "";
    public string Direction   { get; set; } = "";
    public string Action      { get; set; } = "";
    public string Protocol    { get; set; } = "";
    public string Program     { get; set; } = "";
    public string Enabled     { get; set; } = "";
    public string Profile     { get; set; } = "";
    public string RemoteIP    { get; set; } = "";
    public string RemotePort  { get; set; } = "";
    public string LocalPort   { get; set; } = "";
    public string Grouping    { get; set; } = "";
    public string Description { get; set; } = "";

    public bool IsEnabled => Enabled.Equals("Yes", StringComparison.OrdinalIgnoreCase)
                          || Enabled.Equals("True", StringComparison.OrdinalIgnoreCase);

    /// <summary>True if this rule was created by WinNetControl.</summary>
    public bool IsWncRule => Name.StartsWith("WinNetControl", StringComparison.OrdinalIgnoreCase);

    public string ToggleGlyph => IsEnabled ? "\uE769" : "\uE768"; // Pause (disable) / Play (enable)

    public SolidColorBrush ActionBrush =>
        Action.Equals("Allow", StringComparison.OrdinalIgnoreCase)
            ? new SolidColorBrush(Microsoft.UI.Colors.LimeGreen)
            : new SolidColorBrush(Microsoft.UI.Colors.Tomato);

    public string RuleType
    {
        get
        {
            if (!IsWncRule) return "System";
            if (Name.Contains("ConnIn",  StringComparison.OrdinalIgnoreCase) ||
                Name.Contains("ConnOut", StringComparison.OrdinalIgnoreCase)) return "Conn Block";
            if (Name.Contains("Port",    StringComparison.OrdinalIgnoreCase)) return "Port Block";
            if (Name.Contains("QuickIp", StringComparison.OrdinalIgnoreCase)) return "IP Block";
            return "App Block";
        }
    }

    public SolidColorBrush TypeBrush => RuleType switch
    {
        "Conn Block" => new SolidColorBrush(Microsoft.UI.Colors.IndianRed),
        "Port Block" => new SolidColorBrush(Microsoft.UI.Colors.DarkOrange),
        "IP Block"   => new SolidColorBrush(Microsoft.UI.Colors.MediumPurple),
        "App Block"  => new SolidColorBrush(Microsoft.UI.Colors.SteelBlue),
        _            => new SolidColorBrush(Microsoft.UI.Colors.Gray),
    };

    public string ProgramDisplay =>
        string.IsNullOrEmpty(Program) || Program.Equals("Any", StringComparison.OrdinalIgnoreCase)
            ? ""
            : Path.GetFileName(Program);

    public string SubInfo
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(ProgramDisplay)) parts.Add(ProgramDisplay);
            if (!string.IsNullOrEmpty(RemoteIP) && !RemoteIP.Equals("Any", StringComparison.OrdinalIgnoreCase))
                parts.Add($"IP:{RemoteIP}");
            if (!string.IsNullOrEmpty(RemotePort) && !RemotePort.Equals("Any", StringComparison.OrdinalIgnoreCase))
                parts.Add($"R:{RemotePort}");
            if (!string.IsNullOrEmpty(LocalPort) && !LocalPort.Equals("Any", StringComparison.OrdinalIgnoreCase))
                parts.Add($"L:{LocalPort}");
            if (parts.Count == 0 && !string.IsNullOrEmpty(Grouping))
                parts.Add(Grouping);
            return string.Join(" · ", parts);
        }
    }

    public string ProgramTooltip => string.IsNullOrWhiteSpace(Program) ? Grouping : Program;
}

public enum FirewallFilter { All, WncOnly, SystemOnly }

public sealed partial class FirewallPage : Page
{
    private MainViewModel? _vm;
    private readonly List<FirewallRuleItem> _rules = new();
    private readonly ObservableCollection<FirewallRuleItem> _filtered = new();

    // Debounce timers (properly guarded for re-navigation)
    private readonly DispatcherTimer _syncDebounce   = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _timersSubscribed;

    // Sort cache + pagination
    private List<FirewallRuleItem> _sortedRules  = new();
    private List<FirewallRuleItem> _matchedRules = new();
    private int _currentPage;
    private const int PageSize = 100;

    // Active filters
    private FirewallFilter _activeFilter = FirewallFilter.All;

    // Concurrency guards
    private int _loadVersion;
    private CancellationTokenSource? _batchDeleteCts;
    private bool _isNavigatedAway;

    public FirewallPage()
    {
        this.InitializeComponent();
        RulesList.ItemsSource = _filtered;
    }

    private void OnSyncDebounceTick(object? sender, object e)
    {
        _syncDebounce.Stop();
        if (_isNavigatedAway) return;
        _ = LoadRulesAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isNavigatedAway = false;
        if (e.Parameter is MainViewModel vm) _vm = vm;

        if (!_timersSubscribed)
        {
            _syncDebounce.Tick   += OnSyncDebounceTick;
            _searchDebounce.Tick += OnSearchDebounceTick;
            _timersSubscribed = true;
        }

        BlockedConnectionStore.ConnectionBlockChanged += OnConnectionBlockChanged;
        _ = LoadProfileStatesAsync();
        _ = LoadRulesAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isNavigatedAway = true;
        BlockedConnectionStore.ConnectionBlockChanged -= OnConnectionBlockChanged;
        _syncDebounce.Stop();
        _searchDebounce.Stop();
        if (_timersSubscribed)
        {
            _syncDebounce.Tick   -= OnSyncDebounceTick;
            _searchDebounce.Tick -= OnSearchDebounceTick;
            _timersSubscribed = false;
        }
    }

    private void OnConnectionBlockChanged(string _, string __, int ___, int ____, bool _____)
        => DispatcherQueue.TryEnqueue(() => { _syncDebounce.Stop(); _syncDebounce.Start(); });

    // ── Live Profile State Badges ─────────────────────────────────────────────
    private async Task LoadProfileStatesAsync()
    {
        var (d, p, pub) = await Task.Run(FirewallService.GetProfileStates);
        if (_isNavigatedAway) return;
        SetProfileBadge(DomainDot, DomainState, d);
        SetProfileBadge(PrivateDot, PrivateState, p);
        SetProfileBadge(PublicDot, PublicState, pub);
    }

    private static void SetProfileBadge(Microsoft.UI.Xaml.Shapes.Ellipse dot, TextBlock label, bool on)
    {
        dot.Fill = new SolidColorBrush(on ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Tomato);
        label.Text = on ? "ON" : "OFF";
        label.Foreground = new SolidColorBrush(on ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Tomato);
    }

    // ── Load ALL rules via netsh (existing + WNC) ─────────────────────────────
    private async Task LoadRulesAsync()
    {
        int myVersion = Interlocked.Increment(ref _loadVersion);
        RulesProgress.IsIndeterminate = true;
        RulesProgress.Visibility = Visibility.Visible;
        RulesStatusBar.Text = "Loading all Windows Firewall rules…";

        try
        {
            var items = await Task.Run(() =>
            {
                var (_, output) = ElevatedRunner.RunDirect(
                    "netsh", "advfirewall firewall show rule name=all verbose", 45_000);
                if (string.IsNullOrWhiteSpace(output))
                    (_, output) = ElevatedRunner.RunDirect("netsh", "advfirewall firewall show rule name=all", 45_000);

                var result = new List<FirewallRuleItem>();
                var blocks = output.Split(
                    new[] { "\r\n\r\n", "\n\n" },
                    StringSplitOptions.RemoveEmptyEntries);

                foreach (var block in blocks)
                {
                    string name = ExtractField(block, "Rule Name");
                    if (string.IsNullOrEmpty(name)) continue;

                    result.Add(new FirewallRuleItem
                    {
                        Name        = name,
                        Direction   = ExtractField(block, "Direction"),
                        Action      = ExtractField(block, "Action"),
                        Protocol    = ExtractField(block, "Protocol"),
                        Program     = ExtractField(block, "Program"),
                        Enabled     = ExtractField(block, "Enabled"),
                        Profile     = ExtractField(block, "Profiles"),
                        RemoteIP    = ExtractField(block, "RemoteIP"),
                        RemotePort  = ExtractField(block, "RemotePort"),
                        LocalPort   = ExtractField(block, "LocalPort"),
                        Grouping    = ExtractField(block, "Grouping"),
                        Description = ExtractField(block, "Description"),
                    });
                }
                return result;
            });

            // Ignore stale load if another refresh started
            if (myVersion != _loadVersion || _isNavigatedAway) return;

            _rules.Clear();
            _rules.AddRange(items);
            RebuildSortCache();
            ApplySearch(RuleSearchBox?.Text ?? "");

            int wncCount    = _rules.Count(r => r.IsWncRule);
            int systemCount = _rules.Count - wncCount;
            int blockCount  = _rules.Count(r => r.Action.Equals("Block", StringComparison.OrdinalIgnoreCase));
            int enabledCount = _rules.Count(r => r.IsEnabled);

            CountWncBadge.Text   = $"WNC: {wncCount}";
            CountSysBadge.Text   = $"System: {systemCount}";
            CountBlockBadge.Text = $"Block: {blockCount}";
            RulesStatusBar.Text  = $"{_rules.Count} rules total ({enabledCount} enabled · {wncCount} WinNetControl · {systemCount} system/existing)";
        }
        catch (Exception ex)
        {
            if (myVersion == _loadVersion)
                RulesStatusBar.Text = $"Error loading rules: {ex.Message}";
        }
        finally
        {
            if (myVersion == _loadVersion)
            {
                RulesProgress.IsIndeterminate = false;
                RulesProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static string ExtractField(string block, string label)
    {
        var m = Regex.Match(block, $@"^{Regex.Escape(label)}:\s*(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    // ── Sort & Multi-Filter ───────────────────────────────────────────────────
    private void RebuildSortCache()
    {
        IEnumerable<FirewallRuleItem> source = _activeFilter switch
        {
            FirewallFilter.WncOnly    => _rules.Where(r => r.IsWncRule),
            FirewallFilter.SystemOnly => _rules.Where(r => !r.IsWncRule),
            _                         => _rules
        };

        // Direction filter
        int dirIdx = RuleDirFilter?.SelectedIndex ?? 0;
        if (dirIdx == 1) source = source.Where(r => r.Direction.Equals("In", StringComparison.OrdinalIgnoreCase));
        else if (dirIdx == 2) source = source.Where(r => r.Direction.Equals("Out", StringComparison.OrdinalIgnoreCase));

        // Action filter
        int actIdx = RuleActFilter?.SelectedIndex ?? 0;
        if (actIdx == 1) source = source.Where(r => r.Action.Equals("Allow", StringComparison.OrdinalIgnoreCase));
        else if (actIdx == 2) source = source.Where(r => r.Action.Equals("Block", StringComparison.OrdinalIgnoreCase));

        // State filter
        int stIdx = RuleStateFilter?.SelectedIndex ?? 0;
        if (stIdx == 1) source = source.Where(r => r.IsEnabled);
        else if (stIdx == 2) source = source.Where(r => !r.IsEnabled);

        string sortTag = (RuleSortBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "name";
        _sortedRules = sortTag switch
        {
            "type"   => source.OrderBy(r => r.RuleType).ThenBy(r => r.Name).ToList(),
            "action" => source.OrderBy(r => r.Action.Equals("Block", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(r => r.Name).ToList(),
            _        => source.OrderByDescending(r => r.IsWncRule).ThenBy(r => r.Name).ToList(),
        };
    }

    private void ApplySearch(string query)
    {
        var q = query.Trim();
        _matchedRules = q.Length == 0
            ? _sortedRules
            : _sortedRules.Where(r =>
                r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.RemoteIP.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.RemotePort.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.LocalPort.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Program.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Protocol.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Profile.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Grouping.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Direction.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Action.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        _currentPage = 0;
        RenderPage();
    }

    private void RenderPage()
    {
        if (PagerLabel is null || PagerPrev is null || PagerNext is null) return;

        int totalPages = Math.Max(1, (_matchedRules.Count + PageSize - 1) / PageSize);
        if (_currentPage >= totalPages) _currentPage = totalPages - 1;
        int start = _currentPage * PageSize;
        int end   = Math.Min(start + PageSize, _matchedRules.Count);

        _filtered.Clear();
        for (int i = start; i < end; i++) _filtered.Add(_matchedRules[i]);

        PagerLabel.Text     = $"Page {_currentPage + 1} of {totalPages}  ({_matchedRules.Count} matched)";
        PagerPrev.IsEnabled = _currentPage > 0;
        PagerNext.IsEnabled = _currentPage < totalPages - 1;
    }

    private void OnPagerPrev(object sender, RoutedEventArgs e)
    {
        if (_currentPage > 0) { _currentPage--; RenderPage(); }
    }

    private void OnPagerNext(object sender, RoutedEventArgs e)
    {
        int totalPages = Math.Max(1, (_matchedRules.Count + PageSize - 1) / PageSize);
        if (_currentPage < totalPages - 1) { _currentPage++; RenderPage(); }
    }

    private void OnRuleSearch(object sender, TextChangedEventArgs e)
    {
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnSearchDebounceTick(object? sender, object e)
    {
        _searchDebounce.Stop();
        ApplySearch(RuleSearchBox?.Text ?? string.Empty);
    }

    private void OnRuleSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RuleSortBox is null) return;
        RebuildSortCache();
        ApplySearch(RuleSearchBox?.Text ?? string.Empty);
    }

    private void OnAnyFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RuleFilterBox is null) return;
        _activeFilter = RuleFilterBox.SelectedIndex switch
        {
            1 => FirewallFilter.WncOnly,
            2 => FirewallFilter.SystemOnly,
            _ => FirewallFilter.All
        };
        RebuildSortCache();
        ApplySearch(RuleSearchBox?.Text ?? string.Empty);
    }

    // ── Profile control ───────────────────────────────────────────────────────
    private async void OnProfileOn(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string profile)
        {
            RuleStatus.Text = $"Enabling {profile} profile…";
            var (ok, output) = await Task.Run(() => ElevatedRunner.RunNetsh($"advfirewall set {profile}profile state on"));
            RuleStatus.Text = ok ? $"✅ {profile} profile enabled." : $"❌ {output}";
            await LoadProfileStatesAsync();
        }
    }

    private async void OnProfileOff(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string profile)
        {
            var dlg = new ContentDialog
            {
                Title               = "Disable Firewall Profile?",
                Content             = $"This will disable the {profile} firewall profile. Continue?",
                PrimaryButtonText   = "Disable",
                SecondaryButtonText = "Cancel",
                XamlRoot            = this.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
            RuleStatus.Text = $"Disabling {profile} profile…";
            var (ok, output) = await Task.Run(() => ElevatedRunner.RunNetsh($"advfirewall set {profile}profile state off"));
            RuleStatus.Text = ok ? $"⚠ {profile} profile disabled." : $"❌ {output}";
            await LoadProfileStatesAsync();
        }
    }

    private async void OnEnableAll(object sender, RoutedEventArgs e)
    {
        RuleStatus.Text = "Enabling all profiles…";
        var (ok, output) = await Task.Run(() => ElevatedRunner.RunNetsh("advfirewall set allprofiles state on"));
        RuleStatus.Text = ok ? "✅ All profiles enabled." : $"❌ {output}";
        await LoadProfileStatesAsync();
    }

    private async void OnRestoreOutbound(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = await Task.Run(NetworkOptimizeService.DisableKillSwitch);
        RuleStatus.Text = ok ? "✅ Outbound policy restored (kill switch OFF)." : $"❌ {msg}";
        App.MainWindow?.ShowToast("Firewall", ok ? "Outbound internet policy restored." : msg, ok ? "success" : "error");
    }

    // ── Add custom rule (full control) ────────────────────────────────────────
    private async void OnAddRule(object sender, RoutedEventArgs e)
    {
        string name      = FirewallService.SanitizeNetshValue(RuleNameBox.Text);
        string dir       = (RuleDirection.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "out";
        string action    = (RuleAction.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "block";
        string protocol  = (RuleProtocol.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ANY";
        string profile   = (RuleProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "any";
        string remoteIp  = FirewallService.SanitizeNetshValue(RuleRemoteIp.Text);
        int    localPort = double.IsNaN(RuleLocalPort.Value) ? 0 : (int)RuleLocalPort.Value;
        int    remPort   = double.IsNaN(RulePort.Value) ? 0 : (int)RulePort.Value;
        string program   = FirewallService.SanitizeNetshValue(RuleProgram.Text);

        if (string.IsNullOrEmpty(name)) { RuleStatus.Text = "Enter a rule name."; return; }
        if (await Task.Run(() => FirewallService.RuleExists(name)))
        {
            RuleStatus.Text = $"Rule '{name}' already exists — delete it first or choose a different name.";
            return;
        }

        RuleStatus.Text = "Adding rule…";
        var (ok, output) = await Task.Run(() => FirewallService.AddCustomRule(
            name, dir, action, protocol, remoteIp,
            localPort > 0 ? localPort.ToString() : "",
            remPort > 0 ? remPort.ToString() : "",
            program, profile));

        if (ok)
        {
            RuleStatus.Text = $"✅ Rule '{name}' added ({action} {dir} {protocol}).";
            RuleNameBox.Text = "";
            App.MainWindow?.AddAlert("Firewall Rule Added", $"Rule '{name}' ({action}, {dir}, {protocol}) added.", "\uE7BA", "#0078D4");
            await LoadRulesAsync();
        }
        else
        {
            RuleStatus.Text = $"❌ Failed: {output}";
        }
    }

    private async void OnQuickBlockIp(object sender, RoutedEventArgs e)
    {
        string ip = QuickBlockIpBox.Text.Trim();
        if (!System.Net.IPAddress.TryParse(ip, out _))
        {
            RuleStatus.Text = "Enter a valid IPv4 or IPv6 address.";
            return;
        }

        string safeIp   = ip.Replace(':', '-').Replace('.', '-');
        string ruleName = $"WinNetControl_ConnOut_QuickIp_{safeIp}";

        if (await Task.Run(() => FirewallService.RuleExists(ruleName)))
        {
            RuleStatus.Text = $"{ip} is already blocked.";
            QuickBlockIpBox.Text = string.Empty;
            return;
        }

        RuleStatus.Text = $"Blocking {ip}…";
        var (ok, err) = await Task.Run(() => FirewallService.AddOutboundBlockRule(ruleName, ip));
        if (ok)
        {
            QuickBlockIpBox.Text = string.Empty;
            RuleStatus.Text = $"✅ Outbound traffic to {ip} is blocked.";
            App.MainWindow?.AddAlert("IP Blocked", $"Outbound traffic to {ip} is now blocked.", "\uF140", "#EF4444");
            await LoadRulesAsync();
        }
        else
        {
            RuleStatus.Text = $"❌ Failed to block {ip}: {err}";
        }
    }

    // ── Per-rule Enable / Disable toggle ──────────────────────────────────────
    private async void OnToggleRuleEnabled(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string ruleName) return;
        var item = _rules.FirstOrDefault(r => r.Name == ruleName);
        if (item == null) return;

        bool targetState = !item.IsEnabled;
        RulesStatusBar.Text = $"{(targetState ? "Enabling" : "Disabling")} '{ruleName}'…";
        var (ok, err) = await Task.Run(() => FirewallService.SetRuleEnabled(ruleName, targetState));
        if (ok)
        {
            App.MainWindow?.ShowToast("Firewall", $"Rule '{ruleName}' {(targetState ? "enabled" : "disabled")}.", "success");
            await LoadRulesAsync();
        }
        else
        {
            RulesStatusBar.Text = $"Failed to update '{ruleName}': {err}";
        }
    }

    // ── Per-rule Details Inspector ────────────────────────────────────────────
    private void OnShowRuleDetails(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string ruleName) return;
        var item = _rules.FirstOrDefault(r => r.Name == ruleName);
        if (item != null) _ = ShowRuleDetailsDialogAsync(item);
    }

    private void OnRuleDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (RulesList.SelectedItem is FirewallRuleItem item)
            _ = ShowRuleDetailsDialogAsync(item);
    }

    private async Task ShowRuleDetailsDialogAsync(FirewallRuleItem r)
    {
        var panel = new StackPanel { Spacing = 6, MinWidth = 420 };
        void AddRow(string label, string value)
        {
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(105) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray) });
            var val = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(value) ? "—" : value,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            Grid.SetColumn(val, 1);
            g.Children.Add(val);
            panel.Children.Add(g);
        }

        AddRow("Name", r.Name);
        AddRow("Origin / Type", r.RuleType);
        AddRow("Enabled", r.Enabled);
        AddRow("Direction", r.Direction);
        AddRow("Action", r.Action);
        AddRow("Protocol", r.Protocol);
        AddRow("Profiles", r.Profile);
        AddRow("Remote IP", r.RemoteIP);
        AddRow("Remote Port", r.RemotePort);
        AddRow("Local Port", r.LocalPort);
        AddRow("Program", r.Program);
        AddRow("Group", r.Grouping);
        AddRow("Description", r.Description);

        var dlg = new ContentDialog
        {
            Title = "Firewall Rule Details",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = r.IsEnabled ? "Disable Rule" : "Enable Rule",
            SecondaryButtonText = "Copy Name",
            CloseButtonText = "Close",
            XamlRoot = this.XamlRoot
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            bool target = !r.IsEnabled;
            var (ok, err) = await Task.Run(() => FirewallService.SetRuleEnabled(r.Name, target));
            RuleStatus.Text = ok ? $"✅ Rule {(target ? "enabled" : "disabled")}." : $"❌ {err}";
            if (ok) await LoadRulesAsync();
        }
        else if (result == ContentDialogResult.Secondary)
        {
            var dp = new DataPackage();
            dp.SetText(r.Name);
            Clipboard.SetContent(dp);
            App.MainWindow?.ShowToast("Copied", $"Copied rule name to clipboard.", "success");
        }
    }

    // ── Per-rule delete ───────────────────────────────────────────────────────
    private async void OnDeleteRule(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string ruleName) return;
        var item = _rules.FirstOrDefault(r => r.Name == ruleName);

        if (item != null && !item.IsWncRule)
        {
            var dlg = new ContentDialog
            {
                Title               = "Delete System Firewall Rule?",
                Content             = $"'{ruleName}' is a Windows system/existing rule, not created by WinNetControl. Consider disabling it instead. Delete anyway?",
                PrimaryButtonText   = "Delete",
                SecondaryButtonText = "Cancel",
                XamlRoot            = this.XamlRoot
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }

        RulesProgress.IsIndeterminate = true;
        RulesProgress.Visibility = Visibility.Visible;
        try
        {
            string safeName = FirewallService.SanitizeNetshValue(ruleName);
            if (TryParseConnectionRule(ruleName, out string remoteIp, out int remotePort, out int localPort))
            {
                string tag = $"{remoteIp.Replace(':', '-')}_{remotePort}_{localPort}";
                await Task.Run(() =>
                {
                    ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"WinNetControl_ConnIn_{tag}\"");
                    ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"WinNetControl_ConnOut_{tag}\"");
                    ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{safeName}\"");
                });

                if (_vm != null)
                    _vm.RemoveConnectionBlockByEndpoint(remoteIp, remotePort, localPort);
                else
                    BlockedConnectionStore.NotifyBlockChange(string.Empty, remoteIp, remotePort, localPort, false);
            }
            else
            {
                var (ok, err) = await Task.Run(() => ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{safeName}\""));
                if (!ok) RuleStatus.Text = $"❌ Delete failed: {err}";
            }
            await LoadRulesAsync();
        }
        finally
        {
            RulesProgress.IsIndeterminate = false;
            RulesProgress.Visibility = Visibility.Collapsed;
        }
    }

    private static bool TryParseConnectionRule(string ruleName, out string remoteIp, out int remotePort, out int localPort)
    {
        remoteIp = string.Empty;
        remotePort = 0;
        localPort = 0;
        var match = Regex.Match(ruleName, @"^WinNetControl_Conn(?:In|Out)_(.+?)_(\d+)_(\d+)$", RegexOptions.IgnoreCase);
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[2].Value, out remotePort)) return false;
        if (!int.TryParse(match.Groups[3].Value, out localPort))  return false;

        string candidate = match.Groups[1].Value;
        if (System.Net.IPAddress.TryParse(candidate.Replace('-', '.'), out _))
            remoteIp = candidate.Replace('-', '.');
        else if (System.Net.IPAddress.TryParse(candidate.Replace('-', ':'), out _))
            remoteIp = candidate.Replace('-', ':');
        else
            remoteIp = candidate;

        return System.Net.IPAddress.TryParse(remoteIp, out _);
    }

    // ── Quick actions ─────────────────────────────────────────────────────────
    private async void OnResetDefaults(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title               = "Reset Firewall to Defaults?",
            Content             = "This will reset Windows Firewall to its default policy. ALL custom rules will be removed.",
            PrimaryButtonText   = "Reset",
            SecondaryButtonText = "Cancel",
            XamlRoot            = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        RuleStatus.Text = "Resetting firewall defaults…";
        var (ok, err) = await Task.Run(() => ElevatedRunner.RunNetsh("advfirewall reset"));
        RuleStatus.Text = ok ? "✅ Firewall reset to defaults." : $"❌ {err}";
        await LoadProfileStatesAsync();
        await LoadRulesAsync();
    }

    private async void OnDeleteAllWnc(object sender, RoutedEventArgs e)
    {
        var snapshot = _rules.Where(r => r.IsWncRule).ToList();
        if (snapshot.Count == 0)
        {
            RulesStatusBar.Text = "No WinNetControl rules to delete.";
            return;
        }

        var dlg = new ContentDialog
        {
            Title               = "Delete All WinNetControl Rules?",
            Content             = $"This will delete all {snapshot.Count} WinNetControl firewall rules. System/existing rules will not be touched.",
            PrimaryButtonText   = "Delete All",
            SecondaryButtonText = "Cancel",
            XamlRoot            = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        _batchDeleteCts = new CancellationTokenSource();
        var cts   = _batchDeleteCts;
        int total = snapshot.Count;
        int done  = 0;

        RulesProgress.IsIndeterminate = false;
        RulesProgress.Maximum         = total;
        RulesProgress.Value           = 0;
        RulesProgress.Visibility      = Visibility.Visible;
        CancelBatchDelete.IsEnabled   = true;
        CancelBatchDelete.Visibility  = Visibility.Visible;
        RulesStatusBar.Text           = $"Deleting 0 / {total}…";

        using var sem = new SemaphoreSlim(4);
        var tasks = snapshot.Select(async rule =>
        {
            await sem.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                if (cts.Token.IsCancellationRequested) return;
                string safe = FirewallService.SanitizeNetshValue(rule.Name);
                await Task.Run(() => ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{safe}\""));
            }
            finally
            {
                sem.Release();
                int n = Interlocked.Increment(ref done);
                DispatcherQueue.TryEnqueue(() =>
                {
                    RulesProgress.Value = n;
                    RulesStatusBar.Text = $"Deleting {n} / {total}…";
                });
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
            DispatcherQueue.TryEnqueue(() =>
            {
                RulesStatusBar.Text = $"Deleted {done} WinNetControl rule(s).";
                App.MainWindow?.ShowToast("Firewall", $"Deleted {done} rule(s).", "success");
            });
        }
        catch (OperationCanceledException)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RulesStatusBar.Text = $"Cancelled after {done} deletion(s).";
                App.MainWindow?.ShowToast("Firewall", $"Batch delete cancelled ({done} deleted).", "warning");
            });
        }
        finally
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                RulesProgress.Visibility     = Visibility.Collapsed;
                CancelBatchDelete.Visibility = Visibility.Collapsed;
                CancelBatchDelete.IsEnabled  = true;
            });
            _batchDeleteCts?.Dispose();
            _batchDeleteCts = null;
        }

        await LoadRulesAsync();
    }

    private void OnCancelBatchDelete(object sender, RoutedEventArgs e)
    {
        _batchDeleteCts?.Cancel();
        CancelBatchDelete.IsEnabled = false;
    }

    private void OnExportRules(object sender, RoutedEventArgs e)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string path = Path.Combine(desktop, $"WinNetControl_FirewallRules_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            var payload = _matchedRules.Select(r => new
            {
                r.Name, r.RuleType, r.Direction, r.Action, r.Protocol,
                r.Enabled, r.Profile, r.RemoteIP, r.RemotePort, r.LocalPort,
                r.Program, r.Grouping, r.Description
            });
            File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            RuleStatus.Text = $"✅ Exported {_matchedRules.Count} rules to: {path}";
            App.MainWindow?.ShowToast("Exported", $"Saved {_matchedRules.Count} firewall rules (JSON).", "success");
        }
        catch (Exception ex) { RuleStatus.Text = $"❌ Export failed: {ex.Message}"; }
    }

    private void OnExportRulesCsv(object sender, RoutedEventArgs e)
    {
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string path = Path.Combine(desktop, $"WinNetControl_FirewallRules_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            static string Esc(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
            var sb = new StringBuilder();
            sb.AppendLine("Name,Type,Direction,Action,Protocol,Enabled,Profile,RemoteIP,RemotePort,LocalPort,Program,Grouping,Description");
            foreach (var r in _matchedRules)
            {
                sb.AppendLine(string.Join(",",
                    Esc(r.Name), Esc(r.RuleType), Esc(r.Direction), Esc(r.Action),
                    Esc(r.Protocol), Esc(r.Enabled), Esc(r.Profile), Esc(r.RemoteIP),
                    Esc(r.RemotePort), Esc(r.LocalPort), Esc(r.Program), Esc(r.Grouping), Esc(r.Description)));
            }
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            RuleStatus.Text = $"✅ Exported {_matchedRules.Count} rules to: {path}";
            App.MainWindow?.ShowToast("Exported", $"Saved {_matchedRules.Count} firewall rules (CSV).", "success");
        }
        catch (Exception ex) { RuleStatus.Text = $"❌ Export failed: {ex.Message}"; }
    }

    private void OnOpenWindowsFirewall(object sender, RoutedEventArgs e)
        => FirewallService.OpenWindowsFirewall();

    private void OnOpenWfpFilters(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw) mw.NavigateTo("WfpFilters");
    }

    private void OnRefreshRules(object sender, RoutedEventArgs e)
    {
        _ = LoadProfileStatesAsync();
        _ = LoadRulesAsync();
    }
}
