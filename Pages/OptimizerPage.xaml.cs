using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinNetControl.Core;
using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WinNetControl.Pages;

public sealed partial class OptimizerPage : Page
{
    private bool _busy;
    private int _detectedMtu;
    private string _detectedMtuAdapter = "";

    public OptimizerPage() => this.InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = CheckStatusAsync();
    }

    private void OnCheckStatus(object sender, RoutedEventArgs e) => _ = CheckStatusAsync();

    private async Task CheckStatusAsync()
    {
        AutotuneStatus.Text = "Checking…";
        var (_, tcpGlobal) = await Task.Run(() => ElevatedRunner.RunDirect("netsh", "interface tcp show global", 10_000));
        var (_, tcpSupp)   = await Task.Run(() => ElevatedRunner.RunDirect("netsh", "interface tcp show supplemental", 10_000));

        string autoVal = MatchValue(tcpGlobal, @"Receive Window Auto-Tuning Level\s*:\s*(.+)");
        AutotuneStatus.Text = string.IsNullOrEmpty(autoVal) ? "Unknown" : $"Current: {autoVal}";

        string tsVal = MatchValue(tcpGlobal, @"RFC 1323 Timestamps\s*:\s*(.+)");
        TimestampsStatus.Text = string.IsNullOrEmpty(tsVal) ? "Unknown" : $"Current: {tsVal}";

        string rssVal = MatchValue(tcpGlobal, @"Receive-Side Scaling State\s*:\s*(.+)");
        RssStatus.Text = string.IsNullOrEmpty(rssVal) ? "Unknown" : $"Current: {rssVal}";

        string ecnVal = MatchValue(tcpGlobal, @"ECN Capability\s*:\s*(.+)");
        EcnStatus.Text = string.IsNullOrEmpty(ecnVal) ? "Unknown" : $"Current: {ecnVal}";

        string rtoVal = MatchValue(tcpGlobal, @"Initial RTO\s*:\s*(.+)");
        string synVal = MatchValue(tcpGlobal, @"Max SYN Retransmissions\s*:\s*(.+)");
        RtoStatus.Text = string.IsNullOrEmpty(rtoVal) ? "Unknown" : $"RTO: {rtoVal} · Max SYN: {synVal}";

        string ccVal = MatchValue(tcpSupp, @"Congestion Control Provider\s*:\s*(.+)");
        CongestionStatus.Text = string.IsNullOrEmpty(ccVal) ? "Default (OS-managed)" : $"Internet template: {ccVal}";

        // Read actual Nagle state from registry
        bool nagleDisabled = await Task.Run(() =>
        {
            try
            {
                using var interfacesKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces");
                if (interfacesKey == null) return false;
                foreach (var subKeyName in interfacesKey.GetSubKeyNames())
                {
                    using var sub = interfacesKey.OpenSubKey(subKeyName);
                    if (sub?.GetValue("TcpAckFrequency") is int i && i == 1)
                        return true;
                }
            }
            catch { }
            return false;
        });
        NagleStatus.Text = nagleDisabled ? "✅ Disabled (low-latency)" : "Default (enabled)";

        // Read DNS Cache TTL
        string dnsTtl = await Task.Run(() =>
        {
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters");
                var val = k?.GetValue("MaxCacheTtl");
                var neg = k?.GetValue("MaxNegativeCacheTtl");
                if (val != null)
                    return $"✅ TTL: {val}s" + (neg != null ? $" · NegTTL: {neg}s" : "");
            }
            catch { }
            return "Default TTL (86400s)";
        });
        DnsCacheStatus.Text = dnsTtl;

        // Read Network Throttling Index directly from registry (accurate for 0xFFFFFFFF / -1)
        string thrStatus = await Task.Run(() =>
        {
            try
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile");
                var val = k?.GetValue("NetworkThrottlingIndex");
                if (val is int iv)
                    return iv == -1 ? "✅ Disabled (0xFFFFFFFF)" : $"Default (value: {iv})";
            }
            catch { }
            return "Default (10)";
        });
        ThrottleStatus.Text = thrStatus;

        // Read live IPv4/IPv6 Default Hop Limit + persistent registry values
        var (_, v4Global) = await Task.Run(() => ElevatedRunner.RunDirect("netsh", "int ipv4 show global", 10_000));
        var (_, v6Global) = await Task.Run(() => ElevatedRunner.RunDirect("netsh", "int ipv6 show global", 10_000));
        string v4Hop = MatchValue(v4Global, @"Default Hop Limit\s*:\s*(\d+)");
        string v6Hop = MatchValue(v6Global, @"Default Hop Limit\s*:\s*(\d+)");
        var (regV4, regV6) = await Task.Run(() =>
        {
            string r4 = "unset", r6 = "unset";
            try
            {
                using var k4 = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters");
                if (k4?.GetValue("DefaultTTL") is int d4) r4 = d4.ToString();
            }
            catch { }
            try
            {
                using var k6 = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters");
                if (k6?.GetValue("DefaultHopLimit") is int d6) r6 = d6.ToString();
            }
            catch { }
            return (r4, r6);
        });

        string v4Show = string.IsNullOrEmpty(v4Hop) ? "?" : v4Hop;
        string v6Show = string.IsNullOrEmpty(v6Hop) ? "?" : v6Hop;
        if (v4Show == "65" && v6Show == "65" && regV4 == "65" && regV6 == "65")
            TtlStatus.Text = "✅ IPv4: 65 (reg: 65) · IPv6: 65 (reg: 65) — Hotspot/Tethering active";
        else if (v4Show == "128" && v6Show == "128" && regV4 == "unset" && regV6 == "unset")
            TtlStatus.Text = "Default — IPv4: 128 · IPv6: 128 (registry: unset)";
        else
            TtlStatus.Text = $"Current — IPv4: {v4Show} (reg: {regV4}) · IPv6: {v6Show} (reg: {regV6})";
    }

    private static string MatchValue(string text, string pattern)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    // ── Individual tweaks ─────────────────────────────────────────────────────
    private async void OnTweak(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button btn) return;
        string tag = btn.Tag?.ToString() ?? "";
        SetBusy(true);
        try
        {
            await ApplyTweakAsync(tag);
            await CheckStatusAsync();
        }
        finally { SetBusy(false); }
    }

    private async Task ApplyTweakAsync(string tag)
    {
        Log($"Applying: {tag}…");
        bool ok = false;
        string msg = "";

        try
        {
            switch (tag)
            {
                case "autotune_normal":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global autotuninglevel=normal");
                    Log(ok ? "✅ TCP Autotuning → Normal" : $"❌ {msg}"); break;
                case "autotune_disabled":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global autotuninglevel=disabled");
                    Log(ok ? "✅ TCP Autotuning → Disabled" : $"❌ {msg}"); break;
                case "autotune_restricted":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global autotuninglevel=restricted");
                    Log(ok ? "✅ TCP Autotuning → Restricted" : $"❌ {msg}"); break;

                case "nagle_disable":
                    (ok, msg) = await ApplyNagleToAllInterfacesAsync(enableNagle: false);
                    Log(ok ? "✅ Nagle disabled on all interfaces (low-latency)" : $"❌ {msg}"); break;
                case "nagle_enable":
                    (ok, msg) = await ApplyNagleToAllInterfacesAsync(enableNagle: true);
                    Log(ok ? "✅ Nagle restored to default" : $"❌ {msg}"); break;

                case "dnscache_max":
                    (ok, msg) = await ElevatedRunner.RunPowerShellAsync(
                        "$p = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Dnscache\\Parameters'\r\n" +
                        "Set-ItemProperty -Path $p -Name MaxCacheTtl -Value 3600 -Type DWord -Force\r\n" +
                        "Set-ItemProperty -Path $p -Name MaxNegativeCacheTtl -Value 0 -Type DWord -Force");
                    Log(ok ? "✅ DNS Cache TTL → 3600s, Negative Cache → 0s" : $"❌ {msg}"); break;
                case "dnscache_low":
                    (ok, msg) = await ElevatedRunner.RunPowerShellAsync(
                        "$p = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Dnscache\\Parameters'\r\n" +
                        "Set-ItemProperty -Path $p -Name MaxCacheTtl -Value 300 -Type DWord -Force");
                    Log(ok ? "✅ DNS Cache TTL → 300s" : $"❌ {msg}"); break;
                case "dnscache_default":
                    (ok, msg) = await ElevatedRunner.RunPowerShellAsync(
                        "$p = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Dnscache\\Parameters'\r\n" +
                        "Remove-ItemProperty -Path $p -Name MaxCacheTtl -Force -ErrorAction SilentlyContinue\r\n" +
                        "Remove-ItemProperty -Path $p -Name MaxNegativeCacheTtl -Force -ErrorAction SilentlyContinue");
                    Log(ok ? "✅ DNS Cache TTL → Windows Default" : $"❌ {msg}"); break;

                case "throttle_off":
                    // FIX: reg.exe handles 0xffffffff cleanly without PowerShell Int32 cast exception!
                    (ok, msg) = await ElevatedRunner.RunExecutableAsync("reg.exe",
                        "add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\" /v NetworkThrottlingIndex /t REG_DWORD /d 0xffffffff /f");
                    Log(ok ? "✅ Network Throttling → Disabled (0xFFFFFFFF)" : $"❌ {msg}"); break;
                case "throttle_on":
                    (ok, msg) = await ElevatedRunner.RunExecutableAsync("reg.exe",
                        "add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\" /v NetworkThrottlingIndex /t REG_DWORD /d 10 /f");
                    Log(ok ? "✅ Network Throttling → Default (10)" : $"❌ {msg}"); break;

                case "timestamps_off":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global timestamps=disabled");
                    Log(ok ? "✅ TCP Timestamps → Disabled" : $"❌ {msg}"); break;
                case "timestamps_on":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global timestamps=enabled");
                    Log(ok ? "✅ TCP Timestamps → Enabled" : $"❌ {msg}"); break;

                case "rss_on":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global rss=enabled");
                    Log(ok ? "✅ Receive Side Scaling → Enabled" : $"❌ {msg}"); break;
                case "rss_off":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global rss=disabled");
                    Log(ok ? "✅ Receive Side Scaling → Disabled" : $"❌ {msg}"); break;

                case "ecn_on":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global ecncapability=enabled");
                    Log(ok ? "✅ ECN Capability → Enabled" : $"❌ {msg}"); break;
                case "ecn_off":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global ecncapability=disabled");
                    Log(ok ? "✅ ECN Capability → Disabled" : $"❌ {msg}"); break;

                case "cc_cubic":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("int tcp set supplemental template=internet congestionprovider=cubic");
                    Log(ok ? "✅ Congestion Provider → CUBIC" : $"❌ {msg}"); break;
                case "cc_ctcp":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("int tcp set supplemental template=internet congestionprovider=ctcp");
                    Log(ok ? "✅ Congestion Provider → CTCP" : $"❌ {msg}"); break;
                case "cc_default":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("int tcp set supplemental template=internet congestionprovider=default");
                    Log(ok ? "✅ Congestion Provider → Default" : $"❌ {msg}"); break;

                case "rto_fast":
                    var (r1, m1) = await ElevatedRunner.RunNetshAsync("int tcp set global initialrto=2000");
                    var (r2, m2) = await ElevatedRunner.RunNetshAsync("int tcp set global maxsynretransmissions=2");
                    ok = r1 && r2;
                    Log(ok ? "✅ Initial RTO → 2000ms, Max SYN Retrans → 2" : $"❌ {m1} {m2}"); break;
                case "rto_default":
                    var (d1, dm1) = await ElevatedRunner.RunNetshAsync("int tcp set global initialrto=1000");
                    var (d2, dm2) = await ElevatedRunner.RunNetshAsync("int tcp set global maxsynretransmissions=4");
                    ok = d1 && d2;
                    Log(ok ? "✅ Initial RTO / SYN Retrans → Default" : $"❌ {dm1} {dm2}"); break;

                case "chimney_off":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global chimney=disabled");
                    Log(ok ? "✅ TCP Chimney Offload → Disabled" : $"⚠ {msg}"); break;
                case "chimney_on":
                    (ok, msg) = await ElevatedRunner.RunNetshAsync("interface tcp set global chimney=enabled");
                    Log(ok ? "✅ TCP Chimney Offload → Enabled" : $"⚠ {msg}"); break;

                case "ttl_65":
                    (ok, msg) = await Task.Run(() => NetworkOptimizeService.SetDefaultTtl(65));
                    Log(ok ? "✅ Default TTL / Hop Limit → 65 (IPv4 & IPv6, live + persistent; arrives as 64 after phone hop)" : $"❌ {msg}");
                    break;
                case "ttl_64":
                    (ok, msg) = await Task.Run(() => NetworkOptimizeService.SetDefaultTtl(64));
                    Log(ok ? "✅ Default TTL / Hop Limit → 64 (IPv4 & IPv6, live + persistent)" : $"❌ {msg}");
                    break;
                case "ttl_default":
                    (ok, msg) = await Task.Run(NetworkOptimizeService.RevertDefaultTtl);
                    Log(ok ? "✅ Default TTL / Hop Limit → Reverted to Windows default (128, registry removed)" : $"❌ {msg}");
                    break;
            }
        }
        catch (Exception ex) { Log($"❌ Error: {ex.Message}"); }
    }

    // ── One-Click Profiles (sequential await — no async void race!) ───────────
    private async void OnApplyProfile(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button btn || btn.Tag is not string profile) return;

        string[] tweaks = profile switch
        {
            "gaming"     => new[] { "autotune_normal", "nagle_disable", "throttle_off", "timestamps_off", "rss_on", "rto_fast", "dnscache_max", "chimney_off" },
            "throughput" => new[] { "autotune_normal", "rss_on", "ecn_on", "cc_cubic", "throttle_off", "dnscache_max", "chimney_off" },
            "balanced"   => new[] { "autotune_normal", "rss_on", "ecn_off", "dnscache_low", "chimney_off" },
            "defaults"   => new[] { "autotune_normal", "nagle_enable", "dnscache_default", "throttle_on", "timestamps_on", "rss_on", "ecn_off", "cc_default", "rto_default", "chimney_off", "ttl_default" },
            _            => Array.Empty<string>()
        };
        if (tweaks.Length == 0) return;

        SetBusy(true);
        try
        {
            Log($"═══ Applying profile: {profile.ToUpperInvariant()} ═══");
            foreach (var t in tweaks)
                await ApplyTweakAsync(t);
            Log($"═══ Profile '{profile}' complete. Restart recommended for registry tweaks. ═══");
            App.MainWindow?.ShowToast("Optimizer", $"Applied '{profile}' optimization profile.", "success");
            await CheckStatusAsync();
        }
        finally { SetBusy(false); }
    }

    // ── Optimal MTU Discovery (binary search, DF=true, no subprocesses) ───────
    private async void OnFindOptimalMtu(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        MtuApplyBtn.IsEnabled = false;
        MtuStatusText.Text = "Probing optimal MTU against 1.1.1.1…";

        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                         && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
                .FirstOrDefault();

            if (nic == null)
            {
                MtuStatusText.Text = "No active network adapter found.";
                return;
            }

            _detectedMtuAdapter = nic.Name;

            int bestPayload = await Task.Run(() =>
            {
                int low = 1200, high = 1472, best = 0;
                var opts = new PingOptions(64, dontFragment: true);
                using var ping = new Ping();

                while (low <= high)
                {
                    int mid = (low + high) / 2;
                    byte[] buf = new byte[mid];
                    try
                    {
                        var reply = ping.Send("1.1.1.1", 1500, buf, opts);
                        if (reply.Status == IPStatus.Success)
                        {
                            best = mid;
                            low = mid + 1;
                        }
                        else
                        {
                            high = mid - 1;
                        }
                    }
                    catch { high = mid - 1; }
                }
                return best;
            });

            if (bestPayload > 0)
            {
                _detectedMtu = bestPayload + 28; // +20 IPv4 header +8 ICMP header
                MtuStatusText.Text = $"✅ Optimal MTU for '{_detectedMtuAdapter}': {_detectedMtu} (max unfragmented payload: {bestPayload} bytes)";
                MtuApplyBtn.IsEnabled = true;
                Log($"MTU Discovery: Optimal MTU for '{_detectedMtuAdapter}' is {_detectedMtu}.");
            }
            else
            {
                MtuStatusText.Text = "⚠ Probe failed (ICMP may be blocked by firewall/router). Standard MTU is 1500 (or 1492 for PPPoE).";
            }
        }
        finally { SetBusy(false); }
    }

    private async void OnApplyOptimalMtu(object sender, RoutedEventArgs e)
    {
        if (_detectedMtu < 1200 || string.IsNullOrEmpty(_detectedMtuAdapter)) return;
        var (ok, msg) = await Task.Run(() => NetworkOptimizeService.SetMtu(_detectedMtuAdapter, _detectedMtu));
        Log(ok ? $"✅ MTU set to {_detectedMtu} on '{_detectedMtuAdapter}'." : $"❌ MTU failed: {msg}");
        App.MainWindow?.ShowToast("Optimizer", ok ? $"MTU set to {_detectedMtu}." : "Failed to set MTU.", ok ? "success" : "error");
    }

    // ── Batched Nagle toggle (1 PowerShell process instead of 20-30!) ─────────
    private static Task<(bool ok, string output)> ApplyNagleToAllInterfacesAsync(bool enableNagle)
    {
        string script = enableNagle
            ? "$root = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces'\r\n" +
              "Get-ChildItem $root | ForEach-Object {\r\n" +
              "  Remove-ItemProperty -Path $_.PSPath -Name 'TcpNoDelay' -Force -ErrorAction SilentlyContinue\r\n" +
              "  Remove-ItemProperty -Path $_.PSPath -Name 'TcpAckFrequency' -Force -ErrorAction SilentlyContinue\r\n" +
              "}"
            : "$root = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters\\Interfaces'\r\n" +
              "Get-ChildItem $root | ForEach-Object {\r\n" +
              "  Set-ItemProperty -Path $_.PSPath -Name 'TcpNoDelay' -Value 1 -Type DWord -Force\r\n" +
              "  Set-ItemProperty -Path $_.PSPath -Name 'TcpAckFrequency' -Value 1 -Type DWord -Force\r\n" +
              "}";
        return ElevatedRunner.RunPowerShellAsync(script);
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        OptProgress.IsIndeterminate = busy;
        OptProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProfileGamingBtn.IsEnabled     = !busy;
        ProfileThroughputBtn.IsEnabled = !busy;
        ProfileBalancedBtn.IsEnabled   = !busy;
        ProfileDefaultBtn.IsEnabled    = !busy;
        MtuFindBtn.IsEnabled           = !busy;
    }

    private void Log(string msg) =>
        DispatcherQueue.TryEnqueue(() => OptLog.Text += $"[{DateTime.Now:HH:mm:ss}] {msg}\n");
}
