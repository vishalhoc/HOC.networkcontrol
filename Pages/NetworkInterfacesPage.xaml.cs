using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using WinNetControl.Core;
using WinNetControl.ViewModels;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WinNetControl.Pages;

/// <summary>View model for a network adapter list item.</summary>
public class AdapterItem
{
    public string Name          { get; set; } = "";
    public string Description   { get; set; } = "";
    public string StatusLabel   { get; set; } = "";
    public string TypeGlyph     { get; set; } = "\uE839";
    public string Id            { get; set; } = "";
    public string IPv4Display   { get; set; } = "";   // shown below name in list
    public NetworkInterfaceType InterfaceType { get; set; }
    public bool   IsUp          { get; set; }

    // FIX Bug#3: cached brushes — created once, not on every binding read
    // FIX Bug#9: icon brush is always accent-blue; status brush drives only the label/dot
    private static readonly SolidColorBrush _upGreen   = new(Windows.UI.Color.FromArgb(255,  16, 124,  16));
    private static readonly SolidColorBrush _downGray  = new(Windows.UI.Color.FromArgb(255, 150, 150, 150));
    private static readonly SolidColorBrush _downRed   = new(Windows.UI.Color.FromArgb(255, 200,  50,  50));
    private static readonly SolidColorBrush _iconBlue  = new(Windows.UI.Color.FromArgb(255,   0, 120, 212));
    private static readonly SolidColorBrush _iconMuted = new(Windows.UI.Color.FromArgb(180, 150, 150, 150));

    // Icon: accent blue when up, muted gray when down — always readable
    public SolidColorBrush IconBrush      => IsUp ? _iconBlue  : _iconMuted;
    // Status text: green / gray
    public SolidColorBrush StatusBrush    => IsUp ? _upGreen   : _downGray;
    // Status dot: green / red
    public SolidColorBrush StatusDotBrush => IsUp ? _upGreen   : _downRed;
}

public sealed partial class NetworkInterfacesPage : Page
{
    private MainViewModel? _vm;

    // Adapter list
    private readonly ObservableCollection<AdapterItem> _adapters         = new();
    private readonly ObservableCollection<AdapterItem> _filteredAdapters = new();
    private AdapterItem? _selected;

    // Right-click context menu target (may differ from _selected when user right-clicks another row)
    private AdapterItem? _ctxAdapter;

    // Currently displayed detail values (for copy/ping)
    private string _currentGateway = "";
    private string _currentIPv4    = "";
    private string _currentIPv6    = "";
    private string _currentMAC     = "";
    private string _currentDns     = "";
    private bool   _isWifiAdapter  = false;

    // FIX Bug#7: auto-clear status labels
    private CancellationTokenSource? _actionStatusCts;
    private CancellationTokenSource? _quickStatusCts;

    // Auto-refresh
    private readonly DispatcherTimer _autoRefreshTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _autoRefreshEnabled = false;

    // Operation lock — disables buttons during async operations
    private bool _isBusy = false;

    public NetworkInterfacesPage()
    {
        this.InitializeComponent();
        AdapterListView.ItemsSource = _filteredAdapters;
        _autoRefreshTimer.Tick += (_, _) =>
        {
            // Re-read _selected at fire time safely (captured by reference)
            var current = _selected;
            string? prevId = current?.Id;
            RefreshAdapters(preserveId: prevId);
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MainViewModel vm) _vm = vm;
        RefreshAdapters();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _autoRefreshTimer.Stop();
    }

    // ── Refresh adapter list ──────────────────────────────────────────────────
    private void OnRefreshAdapters(object sender, RoutedEventArgs e) => RefreshAdapters(preserveId: _selected?.Id);

    /// <summary>
    /// FIX Bug#4: accepts an ID to re-select after clear+rebuild so the detail
    /// panel doesn't go blank after Enable / Disable / Restart.
    /// </summary>
    private void RefreshAdapters(string? preserveId = null)
    {
        _adapters.Clear();
        int total = 0, up = 0;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderBy(n => n.OperationalStatus != OperationalStatus.Up)
            .ThenBy(n => n.Name))
        {
            total++;
            bool isUp = ni.OperationalStatus == OperationalStatus.Up;
            if (isUp) up++;

            string glyph = ni.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "\uEC3B",
                NetworkInterfaceType.Ethernet      => "\uE839",
                NetworkInterfaceType.Tunnel        => "\uE701",
                NetworkInterfaceType.Ppp           => "\uE701",
                _                                  => "\uE839"
            };

            // Get IPv4 for sub-label in list
            string ipv4Display = "";
            try
            {
                var addr = ni.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                if (addr != null) ipv4Display = addr.Address.ToString();
            }
            catch { }

            _adapters.Add(new AdapterItem
            {
                Id            = ni.Id,
                Name          = ni.Name,
                Description   = ni.Description,
                IsUp          = isUp,
                StatusLabel   = ni.OperationalStatus.ToString(),
                InterfaceType = ni.NetworkInterfaceType,
                TypeGlyph     = glyph,
                IPv4Display   = ipv4Display,
            });
        }

        // Update header badge
        AdapterCountBadge.Text = $"{up} up / {total} total";

        // Apply current search filter
        ApplySearch(AdapterSearchBox?.Text ?? "");

        // FIX Bug#4: restore selection by adapter ID
        if (preserveId != null)
        {
            var match = _filteredAdapters.FirstOrDefault(a => a.Id == preserveId);
            if (match != null)
                AdapterListView.SelectedItem = match;
        }
    }

    // ── Adapter search ────────────────────────────────────────────────────────
    private void OnAdapterSearch(object sender, TextChangedEventArgs e)
        => ApplySearch(AdapterSearchBox.Text);

    private void ApplySearch(string query)
    {
        var q = query.Trim().ToLowerInvariant();
        _filteredAdapters.Clear();
        foreach (var a in _adapters)
            if (q.Length == 0 || a.Name.ToLowerInvariant().Contains(q)
                               || a.Description.ToLowerInvariant().Contains(q)
                               || a.IPv4Display.Contains(q))
                _filteredAdapters.Add(a);
    }

    // ── Auto-refresh toggle ───────────────────────────────────────────────────
    private void OnAutoRefreshToggled(object sender, RoutedEventArgs e)
    {
        _autoRefreshEnabled = AutoRefreshToggle.IsOn;
        if (_autoRefreshEnabled) _autoRefreshTimer.Start();
        else _autoRefreshTimer.Stop();
    }

    // ── Selection changed ─────────────────────────────────────────────────────
    private void OnAdapterSelected(object sender, SelectionChangedEventArgs e)
    {
        if (AdapterListView.SelectedItem is not AdapterItem item) return;
        _selected = item;

        NoSelectionPlaceholder.Visibility = Visibility.Collapsed;
        DetailContent.Visibility          = Visibility.Visible;

        AdapterNameText.Text = item.Name;
        AdapterDescText.Text = item.Description;
        _isWifiAdapter = item.InterfaceType == NetworkInterfaceType.Wireless80211;

        SetButtonStates(item.IsUp);
        _ = LoadAdapterDetailsAsync(item);
    }

    private void SetButtonStates(bool isUp)
    {
        EnableBtn.IsEnabled    = !isUp && !_isBusy;
        DisableBtn.IsEnabled   = isUp && !_isBusy;
        RestartBtn.IsEnabled   = !_isBusy;
        RenewDhcpBtn.IsEnabled = isUp && !_isBusy;
        SetMtuBtn.IsEnabled    = !_isBusy;
        PingGatewayBtn.IsEnabled = !_isBusy;
    }

    // ── Load adapter details (async — FIX Bug#1 & Bug#2) ─────────────────────
    private async Task LoadAdapterDetailsAsync(AdapterItem item)
    {
        DetailProgress.IsActive  = true;
        DetailProgress.Visibility = Visibility.Visible;

        // Clear fields while loading
        InfoIPv4.Text = InfoSubnet.Text = InfoIPv6.Text = InfoGateway.Text = "…";
        InfoMac.Text  = InfoDns.Text    = InfoSpeed.Text = InfoType.Text   = "…";
        InfoMtu.Text  = "…";
        WifiSignalRow.Visibility = Visibility.Collapsed;

        try
        {
            // All property reads off-thread — no UI freeze
            var data = await Task.Run(() =>
            {
                var ni = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => n.Id == item.Id);
                if (ni == null) return null;

                var props = ni.GetIPProperties();

                string ipv4 = props.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "—";

                string subnet = props.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.IPv4Mask.ToString() ?? "—";

                string ipv6 = props.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6
                             && !a.Address.IsIPv6LinkLocal)
                    .Select(a => a.Address.ToString())
                    .FirstOrDefault() ?? "—";

                string gw = props.GatewayAddresses
                    .Select(g => g.Address.ToString())
                    .FirstOrDefault(a => !a.Contains(':')) // prefer IPv4 gateway
                    ?? props.GatewayAddresses.FirstOrDefault()?.Address.ToString()
                    ?? "—";

                byte[] macBytes = ni.GetPhysicalAddress().GetAddressBytes();
                string mac = macBytes.Length > 0
                    ? string.Join(":", macBytes.Select(b => b.ToString("X2")))
                    : "—";

                string dns = props.DnsAddresses.Any()
                    ? string.Join("  ·  ", props.DnsAddresses.Select(a => a.ToString()))
                    : "—";

                string speed = ni.Speed > 0
                    ? (ni.Speed >= 1_000_000_000
                        ? $"{ni.Speed / 1_000_000_000} Gbps"
                        : $"{ni.Speed / 1_000_000} Mbps")
                    : "—";

                // FIX Bug#8: better MTU parse — match first all-digit token on data line
                // FIX Bug#1: read both stdout+stderr concurrently to prevent deadlock
                int mtu = 1500;
                try
                {
                    var psi = new ProcessStartInfo("netsh",
                        $"interface ipv4 show subinterface \"{item.Name}\"")
                    {
                        RedirectStandardOutput = true,
                        RedirectStandardError  = true,
                        UseShellExecute        = false,
                        CreateNoWindow         = true
                    };
                    using var proc = Process.Start(psi)!;
                    var stderrTask = Task.Run(() => proc.StandardError.ReadToEnd());
                    string output = proc.StandardOutput.ReadToEnd();
                    string error = stderrTask.Result;
                    proc.WaitForExit(8_000);

                    // FIX Bug#8: match the MTU column specifically — it's the FIRST
                    // number on a line that starts with optional whitespace + digits only
                    // (the data row, not the header row which starts with dashes)
                    var mtuMatch = Regex.Match(output,
                        @"^\s*(\d+)\s+\d+\b", RegexOptions.Multiline);
                    if (mtuMatch.Success && int.TryParse(mtuMatch.Groups[1].Value, out int parsed))
                        mtu = parsed;
                }
                catch { }

                // Wi-Fi signal
                string signal = "";
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    try
                    {
                        var wpsi = new ProcessStartInfo("netsh", "wlan show interfaces")
                        {
                            RedirectStandardOutput = true, RedirectStandardError = true,
                            UseShellExecute = false, CreateNoWindow = true
                        };
                        using var wp = Process.Start(wpsi)!;
                        var stderrTask = Task.Run(() => wp.StandardError.ReadToEnd());
                        string output = wp.StandardOutput.ReadToEnd();
                        string error = stderrTask.Result;
                        wp.WaitForExit(5_000);

                        var sigMatch = Regex.Match(output,
                            @"Signal\s*:\s*(\d+)%", RegexOptions.IgnoreCase);
                        if (sigMatch.Success) signal = $"{sigMatch.Groups[1].Value}%";
                    }
                    catch { }
                }

                return new
                {
                    ipv4, subnet, ipv6, gw, mac, dns, speed,
                    type = ni.NetworkInterfaceType.ToString(),
                    mtu, signal
                };
            });

            if (data == null) { SetStatus(ActionStatus, "Could not read adapter details."); return; }

            // Cache values for copy/ping
            _currentIPv4    = data.ipv4 == "—" ? "" : data.ipv4;
            _currentIPv6    = data.ipv6 == "—" ? "" : data.ipv6;
            _currentGateway = data.gw   == "—" ? "" : data.gw;
            _currentMAC     = data.mac  == "—" ? "" : data.mac;
            _currentDns     = data.dns  == "—" ? "" : data.dns;

            // Load Windows Profile / Metric / Metered info in background
            _ = LoadWindowsControlsStatusAsync(item);

            // Update UI
            InfoIPv4.Text    = data.ipv4;
            InfoSubnet.Text  = data.subnet;
            InfoIPv6.Text    = data.ipv6.Length > 42 ? data.ipv6[..42] + "…" : data.ipv6;
            InfoGateway.Text = data.gw;
            InfoMac.Text     = data.mac;
            InfoDns.Text     = data.dns;
            InfoSpeed.Text   = data.speed;
            InfoType.Text    = data.type;
            InfoMtu.Text     = data.mtu.ToString();
            MtuBox.Value     = data.mtu;

            // Copy button enable states
            CopyIPv4Btn.IsEnabled    = _currentIPv4.Length > 0;
            CopyIPv6Btn.IsEnabled    = _currentIPv6.Length > 0;
            CopyMACBtn.IsEnabled     = _currentMAC.Length  > 0;
            CopyGWBtn.IsEnabled      = _currentGateway.Length > 0;
            PingGatewayBtn.IsEnabled = _currentGateway.Length > 0;

            // Wi-Fi signal
            if (_isWifiAdapter && data.signal.Length > 0)
            {
                WifiSignalRow.Visibility = Visibility.Visible;
                InfoSignal.Text = data.signal;
                int pct = int.TryParse(data.signal.TrimEnd('%'), out int s) ? s : 0;
                SignalBar.Value = pct;
                SignalBar.Foreground = new SolidColorBrush(pct >= 70
                    ? Windows.UI.Color.FromArgb(255, 16, 124, 16)
                    : pct >= 40
                        ? Windows.UI.Color.FromArgb(255, 255, 165, 0)
                        : Windows.UI.Color.FromArgb(255, 200, 50, 50));
            }

            // Pre-fill static IP fields with current values
            if (StaticIpBox.Text.Length == 0 && _currentIPv4.Length > 0)
            {
                StaticIpBox.Text  = _currentIPv4;
                StaticGwBox.Text  = _currentGateway;
                if (!string.IsNullOrEmpty(data.dns) && data.dns != "—")
                {
                    var dnsparts = data.dns.Split(new[] { "  ·  " }, StringSplitOptions.RemoveEmptyEntries);
                    if (dnsparts.Length > 0) StaticDns1Box.Text = dnsparts[0].Trim();
                    if (dnsparts.Length > 1) StaticDns2Box.Text = dnsparts[1].Trim();
                }
                string mask = "255.255.255.0";
                try
                {
                    var ni2 = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == item.Id);
                    var msk = ni2?.GetIPProperties().UnicastAddresses
                        .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        ?.IPv4Mask.ToString();
                    if (!string.IsNullOrEmpty(msk)) mask = msk;
                }
                catch { }
                StaticMaskBox.Text = mask;
            }
        }
        catch (Exception ex)
        {
            SetStatus(ActionStatus, $"Error: {ex.Message}");
        }
        finally
        {
            DetailProgress.IsActive   = false;
            DetailProgress.Visibility = Visibility.Collapsed;
        }
    }

    // ── Copy to clipboard ─────────────────────────────────────────────────────
    private void OnCopyIPv4(object sender, RoutedEventArgs e)    => CopyText(_currentIPv4,    "IPv4 copied");
    private void OnCopyIPv6(object sender, RoutedEventArgs e)    => CopyText(_currentIPv6,    "IPv6 copied");
    private void OnCopyMAC(object sender, RoutedEventArgs e)     => CopyText(_currentMAC,     "MAC copied");
    private void OnCopyGateway(object sender, RoutedEventArgs e) => CopyText(_currentGateway, "Gateway copied");
    private void OnCopyDns(object sender, RoutedEventArgs e)     => CopyText(_currentDns,     "DNS copied");

    private void CopyText(string text, string message)
    {
        if (string.IsNullOrEmpty(text)) return;
        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
        pkg.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        SetStatus(ActionStatus, $"✓ {message}");
    }

    // ── Ping gateway ──────────────────────────────────────────────────────────
    private async void OnPingGateway(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentGateway)) return;
        SetStatus(QuickActionStatus, $"Pinging {_currentGateway}…");
        try
        {
            var results = await Task.Run(() =>
            {
                using var ping = new Ping();
                var sb = new StringBuilder();
                for (int i = 0; i < 4; i++)
                {
                    var reply = ping.Send(_currentGateway, 3000);
                    sb.Append(reply.Status == IPStatus.Success
                        ? $"{reply.RoundtripTime}ms  "
                        : "timeout  ");
                }
                return sb.ToString().Trim();
            });
            SetStatus(QuickActionStatus, $"Ping {_currentGateway}: {results}");
        }
        catch (Exception ex)
        {
            SetStatus(QuickActionStatus, $"Ping failed: {ex.Message}");
        }
    }

    // ── Enable / Disable / Restart ────────────────────────────────────────────
    private async void OnEnable(object sender, RoutedEventArgs e)  => await RunAdapterCmd("enable");
    private async void OnDisable(object sender, RoutedEventArgs e) => await RunAdapterCmd("disable");

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        await RunNetshAsync($"interface set interface \"{_selected!.Name}\" disable");
        await Task.Delay(1500);
        await RunNetshAsync($"interface set interface \"{_selected!.Name}\" enable");
        await Task.Delay(1200);
        RefreshAdapters(preserveId: _selected?.Id);
        if (_selected != null) await LoadAdapterDetailsAsync(_selected);
        SetStatus(ActionStatus, "Adapter restarted.");
        SetBusy(false);
    }

    private async Task RunAdapterCmd(string action)
    {
        if (_selected == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, $"{char.ToUpper(action[0])}{action[1..]}ing adapter…");
        await RunNetshAsync($"interface set interface \"{_selected.Name}\" {action}");
        await Task.Delay(1200);
        RefreshAdapters(preserveId: _selected?.Id);
        if (_selected != null) await LoadAdapterDetailsAsync(_selected);
        SetStatus(ActionStatus, $"Adapter {action}d.");
        SetBusy(false);
    }

    // ── DHCP / Static IP ──────────────────────────────────────────────────────
    private void OnIpModeChanged(object sender, RoutedEventArgs e)
    {
        if (StaticIpPanel == null || StaticRadio == null) return;
        StaticIpPanel.Visibility = StaticRadio.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnApplyStaticIp(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        string ip   = StaticIpBox.Text.Trim();
        string mask = StaticMaskBox.Text.Trim();
        string gw   = StaticGwBox.Text.Trim();
        string dns1 = StaticDns1Box.Text.Trim();
        string dns2 = StaticDns2Box.Text.Trim();

        // FIX Bug#6: validate before calling netsh
        if (!System.Net.IPAddress.TryParse(ip, out _))
        { SetStatus(ActionStatus, "Invalid IP address."); return; }
        if (!System.Net.IPAddress.TryParse(mask, out _))
        { SetStatus(ActionStatus, "Invalid subnet mask."); return; }
        if (gw.Length > 0 && !System.Net.IPAddress.TryParse(gw, out _))
        { SetStatus(ActionStatus, "Invalid gateway address."); return; }
        if (dns1.Length > 0 && !System.Net.IPAddress.TryParse(dns1, out _))
        { SetStatus(ActionStatus, "Invalid primary DNS."); return; }
        if (dns2.Length > 0 && !System.Net.IPAddress.TryParse(dns2, out _))
        { SetStatus(ActionStatus, "Invalid secondary DNS."); return; }

        SetBusy(true);
        SetStatus(ActionStatus, "Applying static IP…");
        string gwPart = gw.Length > 0 ? $" {gw}" : "";
        await RunNetshAsync($"interface ip set address name=\"{_selected.Name}\" static {ip} {mask}{gwPart}");
        if (dns1.Length > 0)
            await RunNetshAsync($"interface ip set dns name=\"{_selected.Name}\" static {dns1}");
        if (dns2.Length > 0)
            await RunNetshAsync($"interface ip add dns name=\"{_selected.Name}\" {dns2} index=2");

        SetStatus(ActionStatus, "Static IP applied.");
        await LoadAdapterDetailsAsync(_selected);
        SetBusy(false);
    }

    private async void OnRenewDhcp(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, "Switching to DHCP…");
        await RunNetshAsync($"interface ip set address name=\"{_selected.Name}\" dhcp");
        await RunNetshAsync($"interface ip set dns name=\"{_selected.Name}\" dhcp");
        await Task.Delay(800);
        // FIX Bug#5: ipconfig runs as a direct process, not through RunPowerShell
        await RunIpconfigAsync($"/release \"{_selected.Name}\"");
        await Task.Delay(600);
        await RunIpconfigAsync($"/renew \"{_selected.Name}\"");
        SetStatus(ActionStatus, "DHCP renewed.");
        await LoadAdapterDetailsAsync(_selected);
        SetBusy(false);
    }

    // ── DNS presets ───────────────────────────────────────────────────────────
    private void OnDnsPreset(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var parts = tag.Split('|');
        if (parts.Length >= 1) StaticDns1Box.Text = parts[0];
        if (parts.Length >= 2) StaticDns2Box.Text = parts[1];
        // Auto-switch to Static mode
        StaticRadio.IsChecked   = true;
        StaticIpPanel.Visibility = Visibility.Visible;
    }

    private async void OnClearDns(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, "Clearing DNS to DHCP…");
        await RunNetshAsync($"interface ip set dns name=\"{_selected.Name}\" dhcp");
        SetStatus(ActionStatus, "DNS reset to DHCP.");
        await LoadAdapterDetailsAsync(_selected);
        SetBusy(false);
    }

    // ── MTU ───────────────────────────────────────────────────────────────────
    private void OnMtuPreset(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string val && int.TryParse(val, out int mtu))
            MtuBox.Value = mtu;
    }

    private async void OnSetMtu(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        int mtu = (int)MtuBox.Value;
        SetBusy(true);
        SetStatus(ActionStatus, $"Setting MTU to {mtu}…");
        await RunNetshAsync($"interface ipv4 set subinterface \"{_selected.Name}\" mtu={mtu} store=persistent");
        InfoMtu.Text = $"{mtu}";
        SetStatus(ActionStatus, $"MTU set to {mtu}.");
        SetBusy(false);
    }

    // ── Advanced: IPv6 toggle ─────────────────────────────────────────────────
    private async void OnDisableIPv6(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, "Disabling IPv6…");
        await Task.Run(() => ElevatedRunner.RunPowerShell(
            $"Disable-NetAdapterBinding -Name '{_selected.Name.Replace("'", "''")}' -ComponentID ms_tcpip6"));
        SetStatus(ActionStatus, "IPv6 disabled on this adapter.");
        SetBusy(false);
    }

    private async void OnEnableIPv6(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, "Enabling IPv6…");
        await Task.Run(() => ElevatedRunner.RunPowerShell(
            $"Enable-NetAdapterBinding -Name '{_selected.Name.Replace("'", "''")}' -ComponentID ms_tcpip6"));
        SetStatus(ActionStatus, "IPv6 enabled on this adapter.");
        await LoadAdapterDetailsAsync(_selected);
        SetBusy(false);
    }

    // ── Advanced: Reset TCP/IP ────────────────────────────────────────────────
    private async void OnResetTcpIp(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title               = "Reset TCP/IP Stack?",
            Content             = "This resets the TCP/IP stack (netsh int ip reset). A system restart may be needed. Continue?",
            PrimaryButtonText   = "Reset",
            SecondaryButtonText = "Cancel",
            XamlRoot            = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        SetBusy(true);
        SetStatus(QuickActionStatus, "Resetting TCP/IP stack…");
        await RunNetshAsync("int ip reset");
        SetStatus(QuickActionStatus, "TCP/IP stack reset. Restart recommended.");
        SetBusy(false);
    }

    // ── Quick actions ─────────────────────────────────────────────────────────
    private async void OnFlushDns(object sender, RoutedEventArgs e)
    {
        SetStatus(QuickActionStatus, "Flushing DNS cache…");
        await RunIpconfigAsync("/flushdns");
        SetStatus(QuickActionStatus, "✓ DNS cache flushed.");
    }

    private async void OnReleaseRenew(object sender, RoutedEventArgs e)
    {
        // FIX Bug#5: run ipconfig directly, not through RunPowerShell
        SetStatus(QuickActionStatus, "Releasing IP…");
        await RunIpconfigAsync("/release");
        await Task.Delay(800);
        SetStatus(QuickActionStatus, "Renewing IP…");
        await RunIpconfigAsync("/renew");
        SetStatus(QuickActionStatus, "✓ Release + Renew complete.");
    }

    private async void OnResetWinsock(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title               = "Reset Winsock?",
            Content             = "This will reset Winsock and may require a system restart. Continue?",
            PrimaryButtonText   = "Reset",
            SecondaryButtonText = "Cancel",
            XamlRoot            = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        SetStatus(QuickActionStatus, "Resetting Winsock…");
        await RunNetshAsync("winsock reset");
        SetStatus(QuickActionStatus, "✓ Winsock reset. Please restart your PC.");
    }

    // ── Export adapter info ───────────────────────────────────────────────────
    private void OnExportAdapterInfo(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var sb = new StringBuilder();
        sb.AppendLine($"Adapter:   {_selected.Name}");
        sb.AppendLine($"Desc:      {_selected.Description}");
        sb.AppendLine($"Status:    {_selected.StatusLabel}");
        sb.AppendLine($"Type:      {_selected.InterfaceType}");
        sb.AppendLine($"IPv4:      {InfoIPv4.Text}");
        sb.AppendLine($"Subnet:    {InfoSubnet.Text}");
        sb.AppendLine($"IPv6:      {InfoIPv6.Text}");
        sb.AppendLine($"Gateway:   {InfoGateway.Text}");
        sb.AppendLine($"MAC:       {InfoMac.Text}");
        sb.AppendLine($"DNS:       {InfoDns.Text}");
        sb.AppendLine($"Speed:     {InfoSpeed.Text}");
        sb.AppendLine($"MTU:       {InfoMtu.Text}");
        if (_isWifiAdapter) sb.AppendLine($"Signal:    {InfoSignal.Text}");

        var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
        pkg.SetText(sb.ToString());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
        SetStatus(QuickActionStatus, "✓ Adapter info copied to clipboard.");
    }

    // ── Busy state ────────────────────────────────────────────────────────────
    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        if (_selected != null) SetButtonStates(_selected.IsUp);
    }

    // ── Status with auto-clear (FIX Bug#7) ────────────────────────────────────
    private void SetStatus(TextBlock label, string msg, int clearMs = 6000)
    {
        label.Text = msg;
        // Cancel previous auto-clear for this label
        if (ReferenceEquals(label, ActionStatus))
        {
            _actionStatusCts?.Cancel();
            _actionStatusCts = new CancellationTokenSource();
            AutoClearLabel(label, msg, clearMs, _actionStatusCts.Token);
        }
        else
        {
            _quickStatusCts?.Cancel();
            _quickStatusCts = new CancellationTokenSource();
            AutoClearLabel(label, msg, clearMs, _quickStatusCts.Token);
        }
    }

    private static async void AutoClearLabel(TextBlock label, string expected, int ms, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ms, ct);
            if (label.Text == expected) label.Text = "";
        }
        catch (OperationCanceledException) { }
    }

    // ── Shell helpers ─────────────────────────────────────────────────────────
    private static Task RunNetshAsync(string args)
        => Task.Run(() => ElevatedRunner.RunNetsh(args));

    /// <summary>
    /// FIX Bug#5: runs ipconfig directly (not via PowerShell) and drains both streams.
    /// </summary>
    private static Task RunIpconfigAsync(string args) => Task.Run(() =>
    {
        try
        {
            var psi = new ProcessStartInfo("ipconfig", args)
            {
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true
            };
            using var p = Process.Start(psi);
            if (p == null) return;
            var stderrTask = Task.Run(() => p.StandardError.ReadToEnd());
            string output = p.StandardOutput.ReadToEnd();
            string error = stderrTask.Result;
            p.WaitForExit(15_000);
        }
        catch { }
    });

    // ── Adapter right-click context menu ──────────────────────────────────────
    /// <summary>
    /// Fired when the context menu opens on a list item. Captures which adapter
    /// was right-clicked (may be different from _selected).
    /// </summary>
    private void OnAdapterContextMenuOpening(object sender, object e)
    {
        // The MenuFlyout is attached as a Setter on ListViewItem.ContextFlyout,
        // so the DataContext flows through the container. Walk up to find the item.
        if (sender is MenuFlyout mf && mf.Target is FrameworkElement fe
            && fe.DataContext is AdapterItem adapter)
        {
            _ctxAdapter = adapter;
        }
        else
        {
            // Fallback: use whatever the user last selected
            _ctxAdapter = _selected;
        }
    }

    /// <summary>
    /// Opens the native Windows "Adapter Properties" dialog via ncpa.cpl.
    /// Windows doesn't expose a per-adapter deep-link, so we open ncpa.cpl
    /// (the Network Connections control panel) which shows all adapters —
    /// the user can double-click theirs to open Properties.
    /// </summary>
    private void OnCtxOpenAdapterSettings(object sender, RoutedEventArgs e)
        => OpenShell("ncpa.cpl");

    private void OnCtxOpenNcpa(object sender, RoutedEventArgs e)
        => OpenShell("ncpa.cpl");

    private void OnCtxOpenNetworkSettings(object sender, RoutedEventArgs e)
        => OpenShell("ms-settings:network");

    private void OnCtxOpenDeviceManager(object sender, RoutedEventArgs e)
        => OpenShell("devmgmt.msc");

    private static void OpenShell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { }
    }

    // ── Windows Profile, Metered & Priority Controls ──────────────────────────
    private async Task LoadWindowsControlsStatusAsync(AdapterItem item)
    {
        string safeName = item.Name.Replace("'", "''");
        bool isWifi = item.InterfaceType == NetworkInterfaceType.Wireless80211;
        var (profText, metricText, meteredText) = await Task.Run(() =>
        {
            string p = "—", m = "—", mt = isWifi ? "Checking Wi-Fi cost…" : "Applies to active Wi-Fi profile or Ethernet cost.";
            try
            {
                var (ok, outp) = ElevatedRunner.RunDirect("powershell",
                    $"-NoProfile -NonInteractive -Command \"$cp=Get-NetConnectionProfile -InterfaceAlias '{safeName}' -ErrorAction SilentlyContinue; $ip=Get-NetIPInterface -InterfaceAlias '{safeName}' -AddressFamily IPv4 -ErrorAction SilentlyContinue; if($cp){{Write-Output ('PROF='+$cp.NetworkCategory+'|'+$cp.Name)}}; if($ip){{Write-Output ('METRIC='+$ip.InterfaceMetric+'|'+$ip.AutomaticMetric)}}\"",
                    8_000);
                if (ok && !string.IsNullOrWhiteSpace(outp))
                {
                    foreach (var line in outp.Split('\n'))
                    {
                        var ln = line.Trim();
                        if (ln.StartsWith("PROF="))
                        {
                            var parts = ln[5..].Split('|', 2);
                            p = parts.Length == 2 ? $"{parts[0]} ({parts[1]})" : parts[0];
                        }
                        else if (ln.StartsWith("METRIC="))
                        {
                            var parts = ln[7..].Split('|', 2);
                            m = parts.Length == 2 ? $"Metric: {parts[0]} ({(parts[1] == "Enabled" ? "Auto" : "Manual")})" : $"Metric: {parts[0]}";
                        }
                    }
                }
                if (isWifi)
                {
                    var (_, wlan) = ElevatedRunner.RunDirect("netsh", "wlan show interfaces", 5_000);
                    var ssidM = Regex.Match(wlan, @"Profile\s*:\s*(.+)", RegexOptions.IgnoreCase);
                    if (ssidM.Success)
                    {
                        string profName = ssidM.Groups[1].Value.Trim().Replace("\"", "\\\"");
                        var (_, pInfo) = ElevatedRunner.RunDirect("netsh", $"wlan show profile name=\"{profName}\"", 5_000);
                        var costM = Regex.Match(pInfo, @"Cost\s*:\s*(.+)", RegexOptions.IgnoreCase);
                        mt = costM.Success ? $"Wi-Fi Cost: {costM.Groups[1].Value.Trim()}" : "Wi-Fi Cost: Unrestricted";
                    }
                }
            }
            catch { }
            return (p, m, mt);
        });

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_selected?.Id != item.Id) return;
            InfoNetProfile.Text = profText;
            InfoMetric.Text     = metricText;
            InfoMetered.Text    = meteredText;
        });
    }

    private async void OnSetProfilePrivate(object sender, RoutedEventArgs e)
        => await SetNetworkCategoryAsync("Private");

    private async void OnSetProfilePublic(object sender, RoutedEventArgs e)
        => await SetNetworkCategoryAsync("Public");

    private async Task SetNetworkCategoryAsync(string category)
    {
        var target = _selected;
        if (target == null) return;
        WinCtrlStatus.Text = $"Switching '{target.Name}' profile to {category}…";
        string safe = target.Name.Replace("'", "''");
        var (ok, outp) = await ElevatedRunner.RunPowerShellAsync(
            $"Set-NetConnectionProfile -InterfaceAlias '{safe}' -NetworkCategory {category} -ErrorAction Stop");
        WinCtrlStatus.Text = ok
            ? $"✅ '{target.Name}' set to {category}."
            : $"❌ Failed: {outp}";
        await LoadWindowsControlsStatusAsync(target);
    }

    private async void OnSetMeteredOn(object sender, RoutedEventArgs e)
        => await SetMeteredAsync(metered: true);

    private async void OnSetMeteredOff(object sender, RoutedEventArgs e)
        => await SetMeteredAsync(metered: false);

    private async Task SetMeteredAsync(bool metered)
    {
        var target = _selected;
        if (target == null) return;
        string cost = metered ? "Fixed" : "Unrestricted";
        WinCtrlStatus.Text = $"Setting metered connection to {(metered ? "On" : "Off")}…";

        if (target.InterfaceType == NetworkInterfaceType.Wireless80211)
        {
            var (_, wlan) = await Task.Run(() => ElevatedRunner.RunDirect("netsh", "wlan show interfaces", 5_000));
            var ssidM = Regex.Match(wlan, @"Profile\s*:\s*(.+)", RegexOptions.IgnoreCase);
            if (!ssidM.Success)
            {
                WinCtrlStatus.Text = "⚠ Connect to a Wi-Fi network first to change its metered state.";
                return;
            }
            string prof = ssidM.Groups[1].Value.Trim().Replace("\"", "\\\"");
            var (ok, outp) = await ElevatedRunner.RunExecutableAsync("netsh", $"wlan set profileparameter name=\"{prof}\" cost={cost}");
            WinCtrlStatus.Text = ok
                ? $"✅ Wi-Fi '{ssidM.Groups[1].Value.Trim()}' metered mode: {(metered ? "ON (Fixed)" : "OFF (Unrestricted)")}."
                : $"❌ Failed: {outp}";
        }
        else
        {
            // Global Ethernet default media cost (1=Unrestricted, 2=Fixed)
            int val = metered ? 2 : 1;
            var (ok, outp) = await ElevatedRunner.RunExecutableAsync("reg.exe",
                $"add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\NetworkList\\DefaultMediaCost\" /v Ethernet /t REG_DWORD /d {val} /f");
            WinCtrlStatus.Text = ok
                ? $"✅ Ethernet metered mode set to {(metered ? "ON (Fixed)" : "OFF (Unrestricted)")}."
                : $"❌ Failed: {outp}";
        }
        await LoadWindowsControlsStatusAsync(target);
    }

    private async void OnSetAsDefaultAdapter(object sender, RoutedEventArgs e)
    {
        var target = _selected;
        if (target == null) return;
        WinCtrlStatus.Text = $"Making '{target.Name}' the system default internet adapter…";
        var (ok, msg) = await Task.Run(() => AdapterRoutingService.SetSystemDefaultAdapter(target.Name));
        if (ok && _vm != null)
        {
            _vm.CurrentConfig.DefaultNetworkAdapter = target.Name;
            _vm.SaveConfig();
        }
        WinCtrlStatus.Text = ok ? $"✅ {msg}" : $"❌ {msg}";
        await LoadWindowsControlsStatusAsync(target);
    }

    private async void OnRestoreAutoMetric(object sender, RoutedEventArgs e)
    {
        var target = _selected;
        if (target == null) return;
        WinCtrlStatus.Text = "Restoring Automatic Metric on all adapters…";
        var (ok, msg) = await Task.Run(() => AdapterRoutingService.SetSystemDefaultAdapter("Automatic"));
        if (ok && _vm != null)
        {
            _vm.CurrentConfig.DefaultNetworkAdapter = "Automatic";
            _vm.SaveConfig();
        }
        WinCtrlStatus.Text = ok ? $"✅ {msg}" : $"❌ {msg}";
        await LoadWindowsControlsStatusAsync(target);
    }

    private void OnOpenWinNetworkSettings(object sender, RoutedEventArgs e) => OpenShell("ms-settings:network-status");
    private void OnOpenMobileHotspot(object sender, RoutedEventArgs e)      => OpenShell("ms-settings:network-mobilehotspot");
    private void OnOpenNcpa(object sender, RoutedEventArgs e)               => OpenShell("ncpa.cpl");
    private void OnOpenProxySettings(object sender, RoutedEventArgs e)      => OpenShell("ms-settings:network-proxy");

    private async void OnCtxEnable(object sender, RoutedEventArgs e)
    {
        if (_ctxAdapter == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, $"Enabling {_ctxAdapter.Name}…");
        await RunNetshAsync($"interface set interface \"{_ctxAdapter.Name}\" enable");
        await Task.Delay(1200);
        RefreshAdapters(preserveId: _selected?.Id);
        if (_selected != null) await LoadAdapterDetailsAsync(_selected);
        SetStatus(ActionStatus, $"{_ctxAdapter.Name} enabled.");
        SetBusy(false);
    }

    private async void OnCtxDisable(object sender, RoutedEventArgs e)
    {
        if (_ctxAdapter == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, $"Disabling {_ctxAdapter.Name}…");
        await RunNetshAsync($"interface set interface \"{_ctxAdapter.Name}\" disable");
        await Task.Delay(1200);
        RefreshAdapters(preserveId: _selected?.Id);
        if (_selected != null) await LoadAdapterDetailsAsync(_selected);
        SetStatus(ActionStatus, $"{_ctxAdapter.Name} disabled.");
        SetBusy(false);
    }

    private async void OnCtxRestart(object sender, RoutedEventArgs e)
    {
        if (_ctxAdapter == null) return;
        SetBusy(true);
        SetStatus(ActionStatus, $"Restarting {_ctxAdapter.Name}…");
        await RunNetshAsync($"interface set interface \"{_ctxAdapter.Name}\" disable");
        await Task.Delay(1500);
        await RunNetshAsync($"interface set interface \"{_ctxAdapter.Name}\" enable");
        await Task.Delay(1200);
        RefreshAdapters(preserveId: _selected?.Id);
        if (_selected != null) await LoadAdapterDetailsAsync(_selected);
        SetStatus(ActionStatus, $"{_ctxAdapter.Name} restarted.");
        SetBusy(false);
    }

    // Right-click copy helpers
    private void OnCtxCopyAdapterName(object sender, RoutedEventArgs e)
        => CopyText(_ctxAdapter?.Name ?? "", "Adapter name copied");

    private void OnCtxCopyIPv4(object sender, RoutedEventArgs e)
        => CopyText(_ctxAdapter?.Id == _selected?.Id ? _currentIPv4 : _ctxAdapter?.IPv4Display ?? "",
                    "IPv4 copied");

    private void OnCtxCopyMAC(object sender, RoutedEventArgs e)
    {
        // If context target matches selected, use already-loaded value; otherwise read it now.
        if (_ctxAdapter?.Id == _selected?.Id)
        { CopyText(_currentMAC, "MAC copied"); return; }

        if (_ctxAdapter == null) return;
        try
        {
            var ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == _ctxAdapter.Id);
            if (ni == null) return;
            byte[] bytes = ni.GetPhysicalAddress().GetAddressBytes();
            string mac = string.Join(":", bytes.Select(b => b.ToString("X2")));
            CopyText(mac, "MAC copied");
        }
        catch { }
    }
}
