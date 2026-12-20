using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using WinNetControl.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace WinNetControl.Pages;

public sealed partial class NetworkResetPage : Page
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private bool _busy;

    public NetworkResetPage() => this.InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = RunDiagnosisAsync(logResults: false);
    }

    // ── 5-Stage Live Connectivity Diagnosis ───────────────────────────────────
    private async void OnDiagnoseClicked(object sender, RoutedEventArgs e)
        => await RunDiagnosisAsync(logResults: true);

    private async Task<int> RunDiagnosisAsync(bool logResults)
    {
        DiagSpinner.IsActive = true;
        DiagSpinner.Visibility = Visibility.Visible;
        DiagSummaryText.Text = "Checking adapter, gateway, DNS, public IP, and HTTPS…";

        int passed = 0;
        try
        {
            var result = await Task.Run(async () =>
            {
                // Stage 1: Active non-loopback adapter
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up
                             && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                             && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
                    .FirstOrDefault();

                bool nicOk = nic != null;
                string nicMsg = nicOk ? nic!.Name : "No active adapter";
                string gwIp = nic?.GetIPProperties().GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "";

                // Stage 2: Gateway ping
                bool gwOk = false;
                string gwMsg = string.IsNullOrEmpty(gwIp) ? "No gateway IP" : gwIp;
                if (!string.IsNullOrEmpty(gwIp))
                {
                    try
                    {
                        using var ping = new Ping();
                        var reply = await ping.SendPingAsync(gwIp, 2000);
                        gwOk = reply.Status == IPStatus.Success;
                        gwMsg = gwOk ? $"{gwIp} ({reply.RoundtripTime} ms)" : $"{gwIp} ({reply.Status})";
                    }
                    catch (Exception ex) { gwMsg = $"{gwIp} ({ex.Message})"; }
                }

                // Stage 3: DNS resolution
                bool dnsOk = false;
                string dnsMsg = "Failed";
                try
                {
                    var sw = Stopwatch.StartNew();
                    var addrs = await Dns.GetHostAddressesAsync("cloudflare.com");
                    sw.Stop();
                    dnsOk = addrs.Length > 0;
                    dnsMsg = dnsOk ? $"OK ({sw.ElapsedMilliseconds} ms)" : "No records";
                }
                catch { dnsMsg = "Resolution failed"; }

                // Stage 4: Public IP reachability (ICMP)
                bool inetOk = false;
                string inetMsg = "Unreachable";
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync("1.1.1.1", 2500);
                    if (reply.Status != IPStatus.Success)
                        reply = await ping.SendPingAsync("8.8.8.8", 2500);
                    inetOk = reply.Status == IPStatus.Success;
                    inetMsg = inetOk ? $"{reply.Address} ({reply.RoundtripTime} ms)" : reply.Status.ToString();
                }
                catch { inetMsg = "Blocked / offline"; }

                // Stage 5: HTTPS connectivity
                bool httpsOk = false;
                string httpsMsg = "Failed";
                try
                {
                    var sw = Stopwatch.StartNew();
                    using var resp = await _http.GetAsync("https://www.msftconnecttest.com/connecttest.txt");
                    sw.Stop();
                    httpsOk = resp.IsSuccessStatusCode;
                    httpsMsg = httpsOk ? $"HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)" : $"HTTP {(int)resp.StatusCode}";
                }
                catch { httpsMsg = "TLS / proxy error"; }

                return (nicOk, nicMsg, gwOk, gwMsg, dnsOk, dnsMsg, inetOk, inetMsg, httpsOk, httpsMsg);
            });

            SetStage(StageNicDot, StageNicText, result.nicOk, result.nicMsg);
            SetStage(StageGwDot, StageGwText, result.gwOk, result.gwMsg);
            SetStage(StageDnsDot, StageDnsText, result.dnsOk, result.dnsMsg);
            SetStage(StageInetDot, StageInetText, result.inetOk, result.inetMsg);
            SetStage(StageHttpsDot, StageHttpsText, result.httpsOk, result.httpsMsg);

            passed = (result.nicOk ? 1 : 0) + (result.gwOk ? 1 : 0) + (result.dnsOk ? 1 : 0)
                   + (result.inetOk ? 1 : 0) + (result.httpsOk ? 1 : 0);

            string hint = passed == 5 ? "All 5 checks healthy!"
                        : !result.nicOk ? "No active network adapter — try Restart Adapters."
                        : !result.gwOk  ? "Router/gateway unreachable — try Quick Internet Fix or check Wi-Fi/cable."
                        : !result.inetOk ? "Public IP blocked — try Proxy & Kill-Switch Rescue."
                        : !result.dnsOk ? "DNS failing — try Flush DNS or switch to Cloudflare/Google DNS."
                        : "HTTPS blocked — likely proxy, VPN, or firewall rule. Try Proxy Rescue.";

            DiagSummaryText.Text = $"{passed}/5 passed — {hint}";
            if (logResults)
            {
                AppendLog($"── Diagnosis: {passed}/5 passed ──");
                AppendLog($"  Adapter : {(result.nicOk ? "✅" : "❌")} {result.nicMsg}");
                AppendLog($"  Gateway : {(result.gwOk ? "✅" : "❌")} {result.gwMsg}");
                AppendLog($"  DNS     : {(result.dnsOk ? "✅" : "❌")} {result.dnsMsg}");
                AppendLog($"  Public  : {(result.inetOk ? "✅" : "❌")} {result.inetMsg}");
                AppendLog($"  HTTPS   : {(result.httpsOk ? "✅" : "❌")} {result.httpsMsg}");
                AppendLog($"  Hint    : {hint}\n");
            }
        }
        finally
        {
            DiagSpinner.IsActive = false;
            DiagSpinner.Visibility = Visibility.Collapsed;
        }
        return passed;
    }

    private static void SetStage(Ellipse dot, TextBlock label, bool ok, string text)
    {
        dot.Fill = new SolidColorBrush(ok ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Tomato);
        label.Text = text;
        label.Foreground = new SolidColorBrush(ok ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Tomato);
    }

    // ── Smart Repair Modes ────────────────────────────────────────────────────
    private async void OnQuickInternetFix(object sender, RoutedEventArgs e)
    {
        await RunSequenceAsync("Quick Internet Fix", new (string label, Func<(bool ok, string output)> action)[]
        {
            ("Flushing DNS resolver cache",    NetworkOptimizeService.FlushDns),
            ("Clearing ARP cache",             NetworkOptimizeService.FlushArpCache),
            ("Purging NetBIOS cache",          NetworkOptimizeService.PurgeNetBiosCache),
            ("Registering DNS records",        NetworkOptimizeService.RegisterDns),
            ("Releasing DHCP lease",           NetworkOptimizeService.ReleaseIp),
            ("Renewing DHCP lease",            NetworkOptimizeService.RenewIp),
            ("Restarting DNS/DHCP services",   NetworkOptimizeService.RestartNetworkServices),
        }, verifyAfter: true);
    }

    private async void OnProxyRescue(object sender, RoutedEventArgs e)
    {
        await RunSequenceAsync("Proxy & Kill-Switch Rescue", new (string label, Func<(bool ok, string output)> action)[]
        {
            ("Resetting WinHTTP proxy",         NetworkOptimizeService.ResetWinHttpProxy),
            ("Disabling Windows system proxy",  NetworkOptimizeService.DisableSystemProxy),
            ("Restoring outbound firewall policy (Kill-Switch OFF)", NetworkOptimizeService.DisableKillSwitch),
            ("Flushing DNS resolver cache",     NetworkOptimizeService.FlushDns),
        }, verifyAfter: true);
    }

    private async void OnAdapterRefresh(object sender, RoutedEventArgs e)
    {
        await RunSequenceAsync("Adapter & Service Refresh", new (string label, Func<(bool ok, string output)> action)[]
        {
            ("Restarting active network adapters", () => NetworkOptimizeService.RestartActiveAdapters()),
            ("Restarting network services",        () => NetworkOptimizeService.RestartNetworkServices()),
            ("Setting TCP Auto-Tuning to Normal",  () => NetworkOptimizeService.SetTcpAutoTuning("normal")),
            ("Flushing DNS resolver cache",        () => NetworkOptimizeService.FlushDns()),
            ("Clearing ARP cache",                 () => NetworkOptimizeService.FlushArpCache()),
        }, verifyAfter: true);
    }

    private async void OnDeepStackRepair(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title = "Run Deep TCP/IP Stack Repair?",
            Content = "This resets Winsock, IPv4/IPv6 stacks, TCP global settings, WinHTTP proxy, ARP & DNS.\n\nYour Windows Firewall rules will be PRESERVED. A restart is recommended afterwards.",
            PrimaryButtonText = "Run Repair",
            SecondaryButtonText = "Cancel",
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await RunSequenceAsync("Deep TCP/IP Stack Repair (Firewall Preserved)", new (string label, Func<(bool ok, string output)> action)[]
        {
            ("Resetting Winsock catalog",       () => ElevatedRunner.RunNetsh("winsock reset")),
            ("Resetting IPv4 stack",            () => ElevatedRunner.RunNetsh("int ip reset")),
            ("Resetting IPv6 & tunnel stacks",  NetworkOptimizeService.ResetIpv6AndTunnels),
            ("Resetting TCP global parameters", () => ElevatedRunner.RunNetsh("int tcp reset")),
            ("Resetting WinHTTP proxy",         NetworkOptimizeService.ResetWinHttpProxy),
            ("Flushing DNS resolver cache",     NetworkOptimizeService.FlushDns),
            ("Registering DNS records",         NetworkOptimizeService.RegisterDns),
            ("Clearing ARP cache",              NetworkOptimizeService.FlushArpCache),
        }, verifyAfter: true, rebootNote: true);
    }

    // ── Individual Fix Tiles ──────────────────────────────────────────────────
    private async void OnSingleFix(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;

        var steps = new List<(string label, Func<(bool ok, string output)> action)>();
        switch (tag)
        {
            case "flush_dns":        steps.Add(("Flushing DNS cache", NetworkOptimizeService.FlushDns)); break;
            case "register_dns":     steps.Add(("Registering DNS", NetworkOptimizeService.RegisterDns)); break;
            case "flush_arp":        steps.Add(("Clearing ARP cache", NetworkOptimizeService.FlushArpCache)); break;
            case "purge_netbios":    steps.Add(("Purging NetBIOS cache", NetworkOptimizeService.PurgeNetBiosCache)); break;
            case "renew_dhcp":
                steps.Add(("Releasing DHCP lease", NetworkOptimizeService.ReleaseIp));
                steps.Add(("Renewing DHCP lease", NetworkOptimizeService.RenewIp));
                break;
            case "restart_services": steps.Add(("Restarting network services", NetworkOptimizeService.RestartNetworkServices)); break;
            case "reset_winhttp":    steps.Add(("Resetting WinHTTP proxy", NetworkOptimizeService.ResetWinHttpProxy)); break;
            case "disable_sysproxy": steps.Add(("Disabling system proxy", NetworkOptimizeService.DisableSystemProxy)); break;
            case "reset_ipv6":       steps.Add(("Resetting IPv6 / Teredo / ISATAP", NetworkOptimizeService.ResetIpv6AndTunnels)); break;
            case "dns_cloudflare":   await SwitchPrimaryAdapterDnsAsync("Cloudflare", "1.1.1.1", "1.0.0.1"); return;
            case "dns_google":       await SwitchPrimaryAdapterDnsAsync("Google", "8.8.8.8", "8.8.4.4"); return;
            case "dns_quad9":        await SwitchPrimaryAdapterDnsAsync("Quad9", "9.9.9.9", "149.112.112.112"); return;
            case "dns_dhcp":         await SwitchPrimaryAdapterDnsAsync("Automatic (DHCP)", "", ""); return;
            default: return;
        }

        await RunSequenceAsync(btn.Content?.ToString() ?? tag, steps, verifyAfter: false);
    }

    private async Task SwitchPrimaryAdapterDnsAsync(string label, string primary, string secondary)
    {
        string? adapter = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                     && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                     && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
            .FirstOrDefault()?.Name;

        if (string.IsNullOrWhiteSpace(adapter))
        {
            AppendLog("⚠ No active network adapter found.");
            return;
        }

        if (string.IsNullOrEmpty(primary))
        {
            await RunSequenceAsync($"Switch DNS on '{adapter}' → {label}", new (string, Func<(bool, string)>)[]
            {
                ($"Setting DNS to DHCP on '{adapter}'", () => NetworkOptimizeService.SetDhcpDns(adapter)),
                ("Flushing DNS cache", NetworkOptimizeService.FlushDns),
            }, verifyAfter: true);
        }
        else
        {
            await RunSequenceAsync($"Switch DNS on '{adapter}' → {label} ({primary})", new (string, Func<(bool, string)>)[]
            {
                ($"Setting DNS to {primary} / {secondary} on '{adapter}'", () => NetworkOptimizeService.SetDnsServers(adapter, primary, secondary)),
                ("Flushing DNS cache", NetworkOptimizeService.FlushDns),
            }, verifyAfter: true);
        }
    }

    // ── Full Nuclear Reset (separate opt-in with Firewall reset) ──────────────
    private async void OnRunReset(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title               = "⚠ Full Nuclear Network Reset?",
            Content             = "This resets Winsock, TCP/IP, IPv6, DNS, DHCP AND resets Windows Firewall to factory defaults (removing ALL custom rules, including WinNetControl rules).\n\nA restart is required afterwards. Continue?",
            PrimaryButtonText   = "Yes, Reset Everything",
            SecondaryButtonText = "Cancel",
            XamlRoot            = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await RunSequenceAsync("Full Nuclear Network Reset", new (string label, Func<(bool ok, string output)> action)[]
        {
            ("Resetting Winsock catalog",      () => ElevatedRunner.RunNetsh("winsock reset")),
            ("Resetting TCP/IP stack",         () => ElevatedRunner.RunNetsh("int ip reset")),
            ("Resetting IPv6 stack",           () => ElevatedRunner.RunNetsh("int ipv6 reset")),
            ("Resetting WinHTTP proxy",        NetworkOptimizeService.ResetWinHttpProxy),
            ("Flushing DNS resolver cache",    NetworkOptimizeService.FlushDns),
            ("Registering DNS",                NetworkOptimizeService.RegisterDns),
            ("Releasing DHCP",                 NetworkOptimizeService.ReleaseIp),
            ("Renewing DHCP",                  NetworkOptimizeService.RenewIp),
            ("Resetting firewall policy",      () => ElevatedRunner.RunNetsh("advfirewall reset")),
        }, verifyAfter: true, rebootNote: true);
    }

    // ── Core Runner ───────────────────────────────────────────────────────────
    private async Task RunSequenceAsync(
        string title,
        IEnumerable<(string label, Func<(bool ok, string output)> action)> steps,
        bool verifyAfter,
        bool rebootNote = false)
    {
        if (_busy) return;
        SetBusy(true);
        ResetLog.Text = "";
        AppendLog($"═══ {title} ({DateTime.Now:HH:mm:ss}) ═══");

        int okCount = 0, total = 0;
        try
        {
            foreach (var (label, action) in steps)
            {
                total++;
                AppendLog($"▶  {label}…");
                var (ok, output) = await Task.Run(() =>
                {
                    try { return action(); }
                    catch (Exception ex) { return (false, ex.Message); }
                });
                if (ok)
                {
                    okCount++;
                    AppendLog($"   ✅ Done.");
                }
                else
                {
                    AppendLog($"   ⚠ {(string.IsNullOrWhiteSpace(output) ? "Returned non-zero exit code." : output)}");
                }
            }

            AppendLog($"────────────────────────────────");
            AppendLog($"Completed: {okCount}/{total} steps succeeded.");
            if (rebootNote) AppendLog("🔄 A system restart is recommended for full effect.");

            HistoryLogService.AddLog("Internet Repair", title, $"{okCount}/{total} steps OK");
            App.MainWindow?.ShowToast("Internet Repair", $"{title}: {okCount}/{total} OK.", okCount == total ? "success" : "warning");

            if (verifyAfter)
            {
                AppendLog("\nVerifying connectivity…");
                await RunDiagnosisAsync(logResults: true);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ResetProgress.IsIndeterminate = busy;
        ResetProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BtnQuickFix.IsEnabled       = !busy;
        BtnProxyRescue.IsEnabled    = !busy;
        BtnAdapterRefresh.IsEnabled = !busy;
        BtnDeepRepair.IsEnabled     = !busy;
        ResetAllBtn.IsEnabled       = !busy;
        DiagnoseBtn.IsEnabled       = !busy;
    }

    private void AppendLog(string text)
        => DispatcherQueue.TryEnqueue(() =>
        {
            ResetLog.Text += text + "\n";
            _ = LogScroller.ChangeView(null, LogScroller.ScrollableHeight, null);
        });

    private void OnOpenTroubleshooter(object sender, RoutedEventArgs e)
        => FirewallService.OpenNetworkTroubleshooter();

    private void OnCopyLog(object sender, RoutedEventArgs e)
    {
        var dp = new DataPackage();
        dp.SetText(ResetLog.Text);
        Clipboard.SetContent(dp);
        App.MainWindow?.ShowToast("Copied", "Repair log copied to clipboard.", "success");
    }

    private void OnClearLog(object sender, RoutedEventArgs e)
        => ResetLog.Text = "Ready.";
}
