using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace WinNetControl.Core;

public sealed class AdapterRouteInfo
{
    public string Name           { get; set; } = "";
    public string Description    { get; set; } = "";
    public int    InterfaceIndex { get; set; }
    public string IPv4           { get; set; } = "";
    public string Gateway        { get; set; } = "";
    public int    Metric         { get; set; }
    public bool   HasGateway     => !string.IsNullOrEmpty(Gateway);
    public bool   IsDefault      { get; set; }

    public string DisplayLabel
    {
        get
        {
            string star = IsDefault ? " ★" : "";
            string ip = string.IsNullOrEmpty(IPv4) ? "no IP" : IPv4;
            string gw = HasGateway ? "" : " (local)";
            return $"{Name}  [{ip}]{gw}{star}";
        }
    }

    public override string ToString() => DisplayLabel;
}

/// <summary>
/// Manages:
/// 1. Global Default Network Adapter via Windows IPv4/IPv6 Interface Metric (native OS routing).
/// 2. Per-App Network Adapter Lock via Windows Firewall InterfaceAlias block rules
///    (blocks the app on every adapter EXCEPT the chosen one — zero DLL injection, persists cleanly).
/// </summary>
public static class AdapterRoutingService
{
    private const string NicLockPrefix = "WinNetControl_NicLock_";

    /// <summary>Returns all active, non-loopback network adapters sorted by gateway/metric.</summary>
    public static List<AdapterRouteInfo> GetActiveAdapters()
    {
        var list = new List<AdapterRouteInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var ipProps = nic.GetIPProperties();
                var v4Props = ipProps.GetIPv4Properties();
                string ipv4 = ipProps.UnicastAddresses
                    .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "";
                string gw = ipProps.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "";

                list.Add(new AdapterRouteInfo
                {
                    Name           = nic.Name,
                    Description    = nic.Description,
                    InterfaceIndex = v4Props?.Index ?? 0,
                    IPv4           = ipv4,
                    Gateway        = gw,
                    Metric         = v4Props?.Index > 0 ? GetInterfaceMetric(v4Props.Index) : 999
                });
            }

            // Mark the lowest-metric adapter WITH a gateway as the active default
            var def = list.Where(a => a.HasGateway).OrderBy(a => a.Metric).FirstOrDefault();
            if (def != null) def.IsDefault = true;

            list = list.OrderByDescending(a => a.IsDefault)
                       .ThenByDescending(a => a.HasGateway)
                       .ThenBy(a => a.Metric)
                       .ThenBy(a => a.Name)
                       .ToList();
        }
        catch { }
        return list;
    }

    private static int GetInterfaceMetric(int ifIndex)
    {
        try
        {
            var (ok, output) = ElevatedRunner.RunDirect("netsh", $"interface ipv4 show interfaces {ifIndex}", 5_000);
            if (ok)
            {
                var m = System.Text.RegularExpressions.Regex.Match(output, @"Metric\s*:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value, out int val)) return val;
            }
        }
        catch { }
        return 100;
    }

    /// <summary>
    /// Sets the system-wide default internet adapter using Windows Interface Metrics.
    /// Pass null, empty, or "Automatic" to restore Windows automatic metric selection.
    /// </summary>
    public static (bool ok, string message) SetSystemDefaultAdapter(string? adapterName)
    {
        var adapters = GetActiveAdapters();
        if (adapters.Count == 0)
            return (false, "No active network adapters found.");

        bool auto = string.IsNullOrWhiteSpace(adapterName)
                 || adapterName.Equals("Automatic", StringComparison.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        if (auto)
        {
            foreach (var a in adapters.Where(x => x.InterfaceIndex > 0))
            {
                sb.AppendLine($"Set-NetIPInterface -InterfaceIndex {a.InterfaceIndex} -AutomaticMetric Enabled -ErrorAction SilentlyContinue");
            }
            var (ok, outp) = ElevatedRunner.RunPowerShell(sb.ToString());
            if (ok)
            {
                HistoryLogService.AddLog("Default Adapter", "System", "Restored Automatic Metric");
                return (true, "Default adapter restored to Automatic (Windows managed).");
            }
            return (false, string.IsNullOrWhiteSpace(outp) ? "Failed to restore automatic metric." : outp);
        }

        var chosen = adapters.FirstOrDefault(a => string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase));
        if (chosen == null || chosen.InterfaceIndex <= 0)
            return (false, $"Adapter '{adapterName}' is not currently connected.");

        // Lowest metric (5) wins as system default; bump other active adapters to 50.
        sb.AppendLine($"Set-NetIPInterface -InterfaceIndex {chosen.InterfaceIndex} -AutomaticMetric Disabled -InterfaceMetric 5 -ErrorAction Stop");
        foreach (var other in adapters.Where(x => x.InterfaceIndex > 0 && x.InterfaceIndex != chosen.InterfaceIndex))
        {
            sb.AppendLine($"Set-NetIPInterface -InterfaceIndex {other.InterfaceIndex} -AutomaticMetric Disabled -InterfaceMetric 50 -ErrorAction SilentlyContinue");
        }

        var (resOk, err) = ElevatedRunner.RunPowerShell(sb.ToString());
        if (resOk)
        {
            HistoryLogService.AddLog("Default Adapter", chosen.Name, $"Set InterfaceMetric=5 (others=50)");
            return (true, $"System default internet adapter set to '{chosen.Name}'.");
        }
        return (false, string.IsNullOrWhiteSpace(err) ? "Failed to change interface metric." : err);
    }

    /// <summary>
    /// Configures an app to route over the specified adapter WITHOUT breaking it with
    /// ERR_NETWORK_ACCESS_DENIED:
    ///   1. Always removes old blocking WinNetControl_NicLock_* rules (unless strictFirewallBlock=true).
    ///   2. Starts a kernel-bound local proxy on 127.0.0.1:&lt;port&gt; bound to the target adapter's IP &amp; IP_UNICAST_IF.
    /// </summary>
    public static (bool ok, int proxyPort, string message) SetAppPreferredAdapter(
        string appName, string appPath, string? preferredAdapter, bool strictFirewallBlock = false)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return (false, 0, "Invalid application name.");

        bool clear = string.IsNullOrWhiteSpace(preferredAdapter)
                  || preferredAdapter.Equals("Default", StringComparison.OrdinalIgnoreCase)
                  || preferredAdapter.Equals("Any Adapter", StringComparison.OrdinalIgnoreCase);

        // Always remove any prior adapter-lock firewall block rules for this app first
        var safePrefix = EscapePs($"{NicLockPrefix}{appName}_");
        var cleanupScript = $"Get-NetFirewallRule | Where-Object {{ $_.DisplayName -like '{safePrefix}*' }} | Remove-NetFirewallRule -ErrorAction SilentlyContinue";
        ElevatedRunner.RunPowerShell(cleanupScript);

        if (clear)
        {
            HistoryLogService.AddLog("App Adapter Routing", appName, "Cleared (Any Adapter)");
            return (true, 0, $"Cleared adapter lock & firewall blocks for '{appName}'. It can now use any adapter.");
        }

        // Start a real kernel-bound HTTP/HTTPS CONNECT proxy on the chosen adapter
        var (proxyOk, port, proxyErr) = AdapterProxyService.EnsureProxyForAdapter(preferredAdapter!);
        if (!proxyOk)
            return (false, 0, proxyErr);

        if (strictFirewallBlock && !string.IsNullOrWhiteSpace(appPath))
        {
            var others = GetActiveAdapters()
                .Where(a => !string.Equals(a.Name, preferredAdapter, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (others.Count > 0)
            {
                var sb = new StringBuilder();
                string safeProg = EscapePs(appPath);
                int idx = 0;
                foreach (var other in others)
                {
                    idx++;
                    string safeAlias = EscapePs(other.Name);
                    string ruleOut = EscapePs($"{NicLockPrefix}{appName}_Out_{idx}");
                    string ruleIn  = EscapePs($"{NicLockPrefix}{appName}_In_{idx}");
                    sb.AppendLine($"New-NetFirewallRule -DisplayName '{ruleOut}' -Direction Outbound -Action Block -Program '{safeProg}' -InterfaceAlias '{safeAlias}' -Profile Any -Enabled True -ErrorAction Stop | Out-Null");
                    sb.AppendLine($"New-NetFirewallRule -DisplayName '{ruleIn}'  -Direction Inbound  -Action Block -Program '{safeProg}' -InterfaceAlias '{safeAlias}' -Profile Any -Enabled True -ErrorAction Stop | Out-Null");
                }
                ElevatedRunner.RunPowerShell(sb.ToString());
            }
        }

        HistoryLogService.AddLog("App Adapter Routing", appName, $"Bound proxy 127.0.0.1:{port} -> {preferredAdapter}");
        return (true, port, $"Routing '{appName}' via '{preferredAdapter}' (proxy 127.0.0.1:{port}). Click 'Launch on Adapter' to start it through this adapter.");
    }

    /// <summary>
    /// Launches an app routed through the specified adapter's bound local proxy
    /// (uses --proxy-server for Chromium/Electron apps, plus HTTP_PROXY/HTTPS_PROXY env vars).
    /// </summary>
    public static (bool ok, string message) LaunchAppOnAdapter(
        string appName, string appPath, string adapterName, bool closeExisting = false)
    {
        if (string.IsNullOrWhiteSpace(appPath) || !System.IO.File.Exists(appPath))
            return (false, $"Executable path not found for '{appName}'.");

        var (ok, port, err) = AdapterProxyService.EnsureProxyForAdapter(adapterName);
        if (!ok) return (false, err);

        if (closeExisting)
        {
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(appName))
                {
                    try { p.Kill(entireProcessTree: false); } catch { }
                }
                System.Threading.Thread.Sleep(700);
            }
            catch { }
        }

        try
        {
            bool isChromium = IsChromiumOrElectronApp(appName);
            string proxyUrl = $"http://127.0.0.1:{port}";
            var psi = new System.Diagnostics.ProcessStartInfo(appPath)
            {
                UseShellExecute = false
            };

            if (isChromium)
            {
                psi.Arguments = $"--proxy-server=\"{proxyUrl}\" --proxy-bypass-list=\"localhost;127.0.0.1;<-loopback>\"";
            }

            psi.Environment["HTTP_PROXY"]  = proxyUrl;
            psi.Environment["HTTPS_PROXY"] = proxyUrl;
            psi.Environment["ALL_PROXY"]   = proxyUrl;
            psi.Environment["NO_PROXY"]    = "localhost,127.0.0.1";

            System.Diagnostics.Process.Start(psi);
            HistoryLogService.AddLog("App Launched on Adapter", appName, $"{adapterName} via {proxyUrl}");
            return (true, $"Launched '{appName}' routed through '{adapterName}' ({proxyUrl}).");
        }
        catch (Exception ex)
        {
            return (false, $"Launch failed: {ex.Message}");
        }
    }

    private static bool IsChromiumOrElectronApp(string name)
    {
        string n = name.ToLowerInvariant();
        return n is "chrome" or "msedge" or "brave" or "opera" or "vivaldi" or "chromium" or "discord" or "code" or "slack" or "spotify";
    }

    /// <summary>Removes all WinNetControl_NicLock_* firewall rules across all apps (rescues blocked browsers).</summary>
    public static void ClearAllNicLockRules()
    {
        try
        {
            ElevatedRunner.RunPowerShell(
                $"Get-NetFirewallRule | Where-Object {{ $_.DisplayName -like '{NicLockPrefix}*' }} | Remove-NetFirewallRule -ErrorAction SilentlyContinue");
        }
        catch { }
    }

    public static (bool ok, int port, string message) ClearAllAdapterLocksForApp(string appName)
        => SetAppPreferredAdapter(appName, "", null);

    private static string EscapePs(string s) => s.Replace("'", "''");
}
