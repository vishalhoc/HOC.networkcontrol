using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using WinNetControl.Models;

namespace WinNetControl.Core;

/// <summary>
/// Creates persistent Windows QoS policies for a process (app-level) or an individual
/// connection destination (IP + port + protocol). Writes to BOTH:
///   1. -PolicyStore ActiveStore  (takes effect immediately without reboot)
///   2. -PolicyStore localhost    (Windows Group Policy persistent store across reboots)
/// Plus AppConfig.QosPolicies is re-applied automatically on startup as a guarantee
/// for Windows Home editions.
/// </summary>
public static class QosPolicyService
{
    public const int LowPriorityDscp      = 8;
    public const int StandardPriorityDscp = 16;
    public const int HighPriorityDscp     = 46;

    public static async Task<(bool Success, string Message)> SetPriorityAsync(
        string processPath,
        string processName,
        int dscp,
        string? destinationIp = null,
        int destinationPort = 0,
        int throttleKbps = 0,
        string? policyName = null,
        bool allowAllTraffic = false,
        string? protocol = null,
        bool persist = true)
    {
        if (dscp is < 0 or > 63)
            return (false, "DSCP must be between 0 and 63.");

        bool hasApp  = !string.IsNullOrWhiteSpace(processPath);
        bool hasDest = !string.IsNullOrWhiteSpace(destinationIp) || destinationPort > 0;

        if (!hasApp && !hasDest && !allowAllTraffic)
            return (false, "Provide an application path, a destination IP/port, or enable 'Apply to all traffic'.");

        // Windows QoS cannot combine app path + destination in one rule
        if (hasApp && hasDest)
            return (false, "Windows QoS cannot combine an application path with a destination IP or port. Create either an app policy or a destination-only policy.");

        string proto = NormalizeProtocol(protocol);
        string name = string.IsNullOrWhiteSpace(policyName)
            ? BuildPolicyName(processName, destinationIp, destinationPort, proto)
            : policyName.Trim();

        // Build one atomic PowerShell script writing to both ActiveStore (instant) and localhost (persistent across reboot)
        var sb = new StringBuilder();
        sb.AppendLine($"$n = {Ps(name)}");
        string stores = persist ? "@('ActiveStore', 'localhost')" : "@('ActiveStore')";
        sb.AppendLine($"foreach ($store in {stores}) {{");
        sb.AppendLine("  Get-NetQosPolicy -Name $n -PolicyStore $store -ErrorAction SilentlyContinue | Remove-NetQosPolicy -PolicyStore $store -Confirm:$false -ErrorAction SilentlyContinue");
        sb.AppendLine("}");

        string BuildNewCmd(string store)
        {
            var c = new StringBuilder();
            c.Append($"New-NetQosPolicy -Name $n -DSCPAction {dscp}");
            if (hasApp) c.Append($" -AppPathNameMatchCondition {Ps(processPath)}");
            if (!string.IsNullOrWhiteSpace(destinationIp)) c.Append($" -IPDstPrefixMatchCondition {Ps(destinationIp)}");
            if (destinationPort is > 0 and <= 65535) c.Append($" -IPDstPortMatchCondition {destinationPort}");
            if (proto is "TCP" or "UDP") c.Append($" -IPProtocolMatchCondition {proto}");
            if (throttleKbps > 0) c.Append($" -ThrottleRateActionBitsPerSecond {throttleKbps * 1000L}");
            c.Append($" -NetworkProfile All -PolicyStore {store}");
            return c.ToString();
        }

        // ActiveStore must succeed for immediate effect
        sb.AppendLine($"{BuildNewCmd("ActiveStore")} -ErrorAction Stop | Out-Null");
        if (persist)
        {
            // Persistent localhost GPO store (best-effort on Home editions; AppConfig re-applies on startup too)
            sb.AppendLine($"try {{ {BuildNewCmd("localhost")} -ErrorAction Stop | Out-Null }} catch {{ }}");
        }

        var (success, detail) = await RunElevatedAsync(sb.ToString());
        if (!success) return (false, detail);

        // Save in AppConfig for guaranteed re-application on every restart
        if (persist && App.MainWindow?.ViewModel != null)
        {
            var cfg = App.MainWindow.ViewModel.CurrentConfig;
            cfg.QosPolicies.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            cfg.QosPolicies.Add(new SavedQosPolicy
            {
                Name            = name,
                ProcessName     = processName ?? "",
                ProcessPath     = hasApp ? processPath : "",
                DestinationIp   = destinationIp ?? "",
                DestinationPort = destinationPort,
                Protocol        = proto,
                Dscp            = dscp,
                ThrottleKbps    = throttleKbps
            });
            App.MainWindow.ViewModel.SaveConfig();
        }

        string scope = hasDest
            ? $"{destinationIp}{(destinationPort > 0 ? $":{destinationPort}" : "")}{(proto is "TCP" or "UDP" ? $"/{proto}" : "")}"
            : (processName ?? "policy");
        string persistNote = persist ? " (permanent across restarts)" : "";
        return (true, $"{PriorityLabel(dscp)} priority applied to {scope}{persistNote}.");
    }

    public static async Task<(bool Success, string Message)> RemovePolicyAsync(string policyName)
    {
        if (string.IsNullOrWhiteSpace(policyName)) return (false, "Choose a policy name to remove.");
        string name = policyName.Trim();

        string command =
            $"$n = {Ps(name)}; $removed = $false; " +
            "foreach ($store in @('localhost', 'ActiveStore')) { " +
            "  $policy = Get-NetQosPolicy -Name $n -PolicyStore $store -ErrorAction SilentlyContinue; " +
            "  if ($policy) { $policy | Remove-NetQosPolicy -PolicyStore $store -Confirm:$false -ErrorAction SilentlyContinue; $removed = $true } " +
            "}; " +
            "if (-not $removed) { Write-Output 'NotFound' }";

        var (ok, msg) = await RunElevatedAsync(command);

        if (App.MainWindow?.ViewModel != null)
        {
            var cfg = App.MainWindow.ViewModel.CurrentConfig;
            int removedCfg = cfg.QosPolicies.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (removedCfg > 0)
            {
                App.MainWindow.ViewModel.SaveConfig();
                if (!ok) return (true, $"Removed saved QoS policy '{name}'.");
            }
        }

        return ok ? (true, $"Removed QoS policy '{name}'.") : (false, msg);
    }

    /// <summary>Re-applies all saved persistent QoS policies on startup (guarantees persistence even after reboot on Windows Home).</summary>
    public static async Task ReapplySavedPoliciesAsync(IEnumerable<SavedQosPolicy> policies)
    {
        foreach (var p in policies)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(p.Name)) continue;
                bool hasApp = !string.IsNullOrWhiteSpace(p.ProcessPath);
                await SetPriorityAsync(
                    processPath: hasApp ? p.ProcessPath : "",
                    processName: p.ProcessName,
                    dscp: p.Dscp,
                    destinationIp: hasApp ? null : p.DestinationIp,
                    destinationPort: hasApp ? 0 : p.DestinationPort,
                    throttleKbps: p.ThrottleKbps,
                    policyName: p.Name,
                    allowAllTraffic: false,
                    protocol: p.Protocol,
                    persist: false); // already saved in AppConfig
            }
            catch { }
        }
    }

    public static string BuildPolicyName(string processName, string? destinationIp = null, int destinationPort = 0, string? protocol = null)
    {
        string app = Regex.Replace(Path.GetFileNameWithoutExtension(processName ?? "app"), "[^a-zA-Z0-9_]", "_");
        string target = string.IsNullOrWhiteSpace(destinationIp) ? "app" : Regex.Replace(destinationIp, "[^a-zA-Z0-9]", "_");
        string proto = NormalizeProtocol(protocol);
        string pfx = proto is "TCP" or "UDP" ? $"_{proto}" : "";
        return $"WNC_QoS_{app}_{target}{(destinationPort > 0 ? "_" + destinationPort : "")}{pfx}";
    }

    public static string PriorityLabel(int dscp) => dscp switch
    {
        HighPriorityDscp     => "High",
        LowPriorityDscp      => "Low",
        StandardPriorityDscp => "Standard",
        _                    => $"DSCP {dscp}"
    };

    private static string NormalizeProtocol(string? protocol)
    {
        if (string.IsNullOrWhiteSpace(protocol)) return "";
        string u = protocol.Trim().ToUpperInvariant();
        if (u.StartsWith("TCP")) return "TCP";
        if (u.StartsWith("UDP")) return "UDP";
        return "";
    }

    private static string Ps(string value) => $"'{value.Replace("'", "''")}'";

    private static async Task<(bool Success, string Message)> RunElevatedAsync(string command)
    {
        var (ok, error) = await ElevatedRunner.RunPowerShellWithErrorAsync(command);
        return (ok, error);
    }
}
