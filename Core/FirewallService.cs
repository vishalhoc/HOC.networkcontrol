using System;
using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Threading.Tasks;

namespace WinNetControl.Core;

/// <summary>
/// Wraps netsh advfirewall and Windows shell to manage firewall rules,
/// network tools, and startup tasks.
/// </summary>
public static class FirewallService
{
    // ─────────────────────────────────────────────────────────────────────────
    // Admin / firewall state
    // ─────────────────────────────────────────────────────────────────────────

    public static bool IsAdministrator()
    {
        using var identity  = WindowsIdentity.GetCurrent();
        var       principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static void EnsureFirewallEnabled()
    {
        try { ElevatedRunner.RunNetsh("advfirewall set allprofiles state on"); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FirewallService] {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Returns live enabled state of the Domain, Private, and Public firewall profiles.</summary>
    public static (bool domain, bool priv, bool pub) GetProfileStates()
    {
        bool d = false, p = false, pub = false;
        try
        {
            var (_, output) = ElevatedRunner.RunDirect("netsh", "advfirewall show allprofiles state", 8_000);
            string current = "";
            foreach (var raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("Domain Profile", StringComparison.OrdinalIgnoreCase))  current = "domain";
                else if (line.StartsWith("Private Profile", StringComparison.OrdinalIgnoreCase)) current = "private";
                else if (line.StartsWith("Public Profile", StringComparison.OrdinalIgnoreCase))  current = "public";
                else if (line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
                {
                    bool on = line.Contains("ON", StringComparison.OrdinalIgnoreCase);
                    if (current == "domain") d = on;
                    else if (current == "private") p = on;
                    else if (current == "public") pub = on;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FirewallService] GetProfileStates failed: {ex.Message}");
        }
        return (d, p, pub);
    }

    /// <summary>Strips double quotes and control characters so arguments cannot break netsh quoting.</summary>
    public static string SanitizeNetshValue(string? value)
        => string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("\"", "").Replace("\r", "").Replace("\n", "").Trim();

    // ─────────────────────────────────────────────────────────────────────────
    // App-level block / unblock
    // ─────────────────────────────────────────────────────────────────────────

    public static void BlockApp(string appName, string appPath,
                                bool blockInbound = true, bool blockOutbound = true)
    {
        if (string.IsNullOrWhiteSpace(appPath)) return;
        if (blockInbound)  BlockAppInbound(appName, appPath);
        if (blockOutbound) BlockAppOutbound(appName, appPath);
    }

    public static void UnblockApp(string appName)
    {
        string ruleIn  = $"WinNetControl_Block_{appName}_In";
        string ruleOut = $"WinNetControl_Block_{appName}_Out";

        // Primary: netsh advfirewall
        ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{ruleIn}\"");
        ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{ruleOut}\"");

        // Fallback: PowerShell Remove-NetFirewallRule handles rules stuck with netsh error 0x2
        // (Windows Firewall internal corruption that netsh cannot recover from)
        RemoveRuleViaPowerShell(ruleIn);
        RemoveRuleViaPowerShell(ruleOut);

        HistoryLogService.AddLog("Firewall Rule Removed", appName, "Removed both Inbound and Outbound block rules");
    }

    /// <summary>
    /// Uses PowerShell's Remove-NetFirewallRule as a fallback when netsh returns
    /// "An unrecoverable Windows Defender Firewall error (0x2)".
    /// </summary>
    private static void RemoveRuleViaPowerShell(string ruleName)
    {
        try
        {
            string safe = ruleName.Replace("'", "''");
            ElevatedRunner.RunPowerShell(
                $"Remove-NetFirewallRule -DisplayName '{safe}' -ErrorAction SilentlyContinue; " +
                $"Remove-NetFirewallRule -Name '{safe}' -ErrorAction SilentlyContinue");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[FirewallService] PowerShell fallback failed for '{ruleName}': {ex.Message}");
        }
    }

    /// <summary>Enables or disables an existing Windows Firewall rule by display name.</summary>
    public static (bool ok, string output) SetRuleEnabled(string ruleName, bool enabled)
    {
        string safe = SanitizeNetshValue(ruleName);
        if (string.IsNullOrEmpty(safe)) return (false, "Invalid rule name.");
        string flag = enabled ? "yes" : "no";
        var res = ElevatedRunner.RunNetsh($"advfirewall firewall set rule name=\"{safe}\" new enable={flag}");
        if (res.ok)
            HistoryLogService.AddLog("Firewall Rule Updated", safe, $"Set Enabled = {enabled}");
        return res;
    }

    /// <summary>Adds a custom firewall rule with full direction, action, protocol, port, IP, program, and profile control.</summary>
    public static (bool ok, string output) AddCustomRule(
        string name,
        string direction = "out",
        string action = "block",
        string protocol = "any",
        string remoteIp = "",
        string localPort = "",
        string remotePort = "",
        string program = "",
        string profile = "any",
        string description = "")
    {
        string safeName = SanitizeNetshValue(name);
        if (string.IsNullOrEmpty(safeName)) return (false, "Rule name is required.");

        string safeDir   = direction.Equals("in", StringComparison.OrdinalIgnoreCase) ? "in" : "out";
        string safeAct   = action.Equals("allow", StringComparison.OrdinalIgnoreCase) ? "allow" : "block";
        string safeProto = SanitizeNetshValue(protocol).ToUpperInvariant();
        if (string.IsNullOrEmpty(safeProto)) safeProto = "ANY";

        var sb = new System.Text.StringBuilder();
        sb.Append($"advfirewall firewall add rule name=\"{safeName}\" dir={safeDir} action={safeAct} protocol={safeProto} enable=yes");

        string safeProf = SanitizeNetshValue(profile).ToLowerInvariant();
        if (!string.IsNullOrEmpty(safeProf) && safeProf != "all")
            sb.Append($" profile={safeProf}");

        string safeIp = SanitizeNetshValue(remoteIp);
        if (!string.IsNullOrEmpty(safeIp))
            sb.Append($" remoteip=\"{safeIp}\"");

        // netsh only accepts ports for TCP/UDP
        bool isPortProto = safeProto == "TCP" || safeProto == "UDP";
        if (isPortProto)
        {
            string safeLp = SanitizeNetshValue(localPort);
            string safeRp = SanitizeNetshValue(remotePort);
            if (!string.IsNullOrEmpty(safeLp) && safeLp != "0") sb.Append($" localport={safeLp}");
            if (!string.IsNullOrEmpty(safeRp) && safeRp != "0") sb.Append($" remoteport={safeRp}");
        }

        string safeProg = SanitizeNetshValue(program);
        if (!string.IsNullOrEmpty(safeProg))
            sb.Append($" program=\"{safeProg}\"");

        string safeDesc = SanitizeNetshValue(description);
        if (!string.IsNullOrEmpty(safeDesc))
            sb.Append($" description=\"{safeDesc}\"");

        var res = ElevatedRunner.RunNetsh(sb.ToString());
        if (res.ok)
            HistoryLogService.AddLog("Firewall Rule Added", safeName, $"dir={safeDir}, action={safeAct}, proto={safeProto}");
        return res;
    }

    public static void BlockAppInbound(string appName, string appPath)
    {
        if (string.IsNullOrWhiteSpace(appPath)) return;
        string rule = InboundRuleName(appName);
        DeleteRule(rule);
        ElevatedRunner.RunNetsh($"advfirewall firewall add rule name=\"{rule}\" dir=in action=block program=\"{appPath}\" enable=yes");
        HistoryLogService.AddLog("Firewall Rule Added", appName, $"Direction: Inbound, Path: {appPath}");
    }


    public static void BlockAppOutbound(string appName, string appPath)
    {
        if (string.IsNullOrWhiteSpace(appPath)) return;
        string rule = OutboundRuleName(appName);
        DeleteRule(rule);
        // FIX Bug#2: use ElevatedRunner.RunNetsh (not private RunNetsh) so elevation works when not admin
        ElevatedRunner.RunNetsh($"advfirewall firewall add rule name=\"{rule}\" " +
                 $"dir=out action=block program=\"{appPath}\" enable=yes");
        HistoryLogService.AddLog("Firewall Rule Added", appName, $"Direction: Outbound, Path: {appPath}");
    }

    public static void UnblockAppOutbound(string appName)
    {
        string rule = OutboundRuleName(appName);
        DeleteRule(rule);
        RemoveRuleViaPowerShell(rule);
        HistoryLogService.AddLog("Firewall Rule Removed", appName, "Removed Outbound block rule");
    }

    public static void UnblockAppInbound(string appName)
    {
        string rule = InboundRuleName(appName);
        DeleteRule(rule);
        RemoveRuleViaPowerShell(rule);
        HistoryLogService.AddLog("Firewall Rule Removed", appName, "Removed Inbound block rule");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Per-connection block / unblock  (remote IP + port rules)
    // ─────────────────────────────────────────────────────────────────────────

    public static void BlockConnection(string appPath, string remoteAddress,
                                       int remotePort, int localPort,
                                       bool blockInbound = true, bool blockOutbound = true,
                                       string protocol = "TCP")
    {
        if (string.IsNullOrWhiteSpace(remoteAddress) || remoteAddress == "*") return;
        string safeAddr = SanitizeNetshValue(remoteAddress);
        string safePath = SanitizeNetshValue(appPath);
        string safeProto = string.IsNullOrWhiteSpace(protocol) ? "TCP" : SanitizeNetshValue(protocol).ToUpperInvariant();
        string tag = $"{safeAddr.Replace(':', '-')}_{remotePort}_{localPort}";
        string portPart = remotePort > 0 && (safeProto == "TCP" || safeProto == "UDP")
            ? $"remoteport={remotePort} " : "";
        string progPart = string.IsNullOrWhiteSpace(safePath) ? "" : $"program=\"{safePath}\" ";

        if (blockInbound)
        {
            string rule = $"WinNetControl_ConnIn_{tag}";
            DeleteRule(rule);
            ElevatedRunner.RunNetsh($"advfirewall firewall add rule name=\"{rule}\" dir=in action=block " +
                     $"remoteip=\"{safeAddr}\" {portPart}{progPart}protocol={safeProto} enable=yes");
        }
        if (blockOutbound)
        {
            string rule = $"WinNetControl_ConnOut_{tag}";
            DeleteRule(rule);
            ElevatedRunner.RunNetsh($"advfirewall firewall add rule name=\"{rule}\" dir=out action=block " +
                     $"remoteip=\"{safeAddr}\" {portPart}{progPart}protocol={safeProto} enable=yes");
        }
    }

    public static void UnblockConnection(string appPath, string remoteAddress,
                                         int remotePort, int localPort)
    {
        string safeAddr = SanitizeNetshValue(remoteAddress);
        string tag = $"{safeAddr.Replace(':', '-')}_{remotePort}_{localPort}";
        DeleteRule($"WinNetControl_ConnIn_{tag}");
        DeleteRule($"WinNetControl_ConnOut_{tag}");
        // Also remove legacy un-sanitized tag if present
        string legacyTag = $"{safeAddr}_{remotePort}_{localPort}";
        if (legacyTag != tag)
        {
            DeleteRule($"WinNetControl_ConnIn_{legacyTag}");
            DeleteRule($"WinNetControl_ConnOut_{legacyTag}");
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Generic named outbound block (HTTP Inspector / domain blocking)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Add a named outbound block rule for a remote IP and optional port.</summary>
    public static (bool ok, string error) AddOutboundBlockRule(
        string ruleName, string remoteIp = "", int port = 0)
    {
        string ipPart   = string.IsNullOrWhiteSpace(remoteIp) ? "" : $"remoteip=\"{remoteIp}\" ";
        string portPart = port > 0 ? $"remoteport={port} protocol=TCP " : "";
        string cmd = $"advfirewall firewall add rule name=\"{ruleName}\" " +
                     $"dir=out action=block {ipPart}{portPart}enable=yes";
        return RunNetshResult(cmd);
    }

    public static (bool ok, string error) RemoveRule(string ruleName)
        => RunNetshResult($"advfirewall firewall delete rule name=\"{ruleName}\"");

    public static bool RuleExists(string ruleName)
    {
        string safe = SanitizeNetshValue(ruleName);
        if (string.IsNullOrEmpty(safe)) return false;

        var (ok, output) = ElevatedRunner.RunDirect("netsh", $"advfirewall firewall show rule name=\"{safe}\"", 10_000);
        if (!ok || string.IsNullOrEmpty(output)) return false;

        string pattern = @"^Rule Name:\s*" + System.Text.RegularExpressions.Regex.Escape(safe) + @"\s*$";
        return System.Text.RegularExpressions.Regex.IsMatch(
            output, pattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DNS / network tools
    // ─────────────────────────────────────────────────────────────────────────

    public static (bool ok, string output) FlushDns()
        => RunCmd("ipconfig", "/flushdns");

    public static (bool ok, string output) ResetWinsock()
        => RunNetshResult("winsock reset");

    public static (bool ok, string output) ResetTcpIp()
        => RunNetshResult("int ip reset");

    public static (bool ok, string output) ReleaseIp()
        => RunCmd("ipconfig", "/release");

    public static (bool ok, string output) RenewIp()
        => RunCmd("ipconfig", "/renew");

    public static (bool ok, string output) FlushArpCache()
        => RunCmd("arp", "-d *");

    public static (bool ok, string output) ResetFirewallDefaults()
        => RunNetshResult("advfirewall reset");

    /// <summary>
    /// Deletes only rules whose name starts with "WinNetControl".
    /// FIX Bug#1: the previous implementation ran "delete rule name=all" which
    /// wiped every firewall rule on the system, including built-in Windows rules.
    /// </summary>
    public static void DeleteAllWinNetControlRules()
    {
        var (_, output) = ElevatedRunner.RunDirect("netsh", "advfirewall firewall show rule name=all", 30_000);
        if (string.IsNullOrWhiteSpace(output)) return;
        var blocks = output.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in blocks)
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                block, @"Rule Name:\s*(.+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            string name = match.Groups[1].Value.Trim();
            if (!name.StartsWith("WinNetControl", StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(name)) continue;
            ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{SanitizeNetshValue(name)}\"");
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Open system dialogs
    // ─────────────────────────────────────────────────────────────────────────

    public static void OpenWindowsFirewall()
        => ShellStart("wf.msc");

    public static void OpenNetworkConnections()
        => ShellStart("ncpa.cpl");

    public static void OpenNetworkSettings()
        => ShellStart("ms-settings:network");

    public static void OpenNetworkTroubleshooter()
        => ShellStart("msdt.exe", "/id NetworkDiagnosticsNetworkAdapter");

    // ─────────────────────────────────────────────────────────────────────────
    // Startup task (Registry Run key)
    // ─────────────────────────────────────────────────────────────────────────

    private const string StartupKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "WinNetControl";

    public static string GetCurrentExePath()
        => Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;

    public static void CreateStartupTask(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser
                .OpenSubKey(StartupKeyPath, writable: true);
            key?.SetValue(StartupValueName, $"\"{exePath}\"");
        }
        catch (Exception ex)
{
    System.Diagnostics.Debug.WriteLine($"[FirewallService] {ex.GetType().Name}: {ex.Message}");
}
    }

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser
                .OpenSubKey(StartupKeyPath, writable: false);
            return key?.GetValue(StartupValueName) != null;
        }
        catch { return false; }
    }

    public static void RemoveStartupTask()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser
                .OpenSubKey(StartupKeyPath, writable: true);
            key?.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
{
    System.Diagnostics.Debug.WriteLine($"[FirewallService] {ex.GetType().Name}: {ex.Message}");
}
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DNS resolve (async, used by HTTP Inspector firewall block)
    // ─────────────────────────────────────────────────────────────────────────

    public static async Task<string> ResolveHostAsync(string hostname)
    {
        try
        {
            if (IPAddress.TryParse(hostname, out _)) return hostname;
            var addresses = await Dns.GetHostAddressesAsync(hostname);
            return addresses.Length > 0 ? addresses[0].ToString() : string.Empty;
        }
        catch { return string.Empty; }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Rule name helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static string InboundRuleName(string appName)  => $"WinNetControl_Block_{appName}_In";
    private static string OutboundRuleName(string appName) => $"WinNetControl_Block_{appName}_Out";

    private static void DeleteRule(string ruleName)
        => ElevatedRunner.RunNetsh($"advfirewall firewall delete rule name=\"{SanitizeNetshValue(ruleName)}\"");

    // ─────────────────────────────────────────────────────────────────────────
    // Internal runners (delegated to ElevatedRunner for safe elevation & timeouts)
    // ─────────────────────────────────────────────────────────────────────────

    private static void RunNetsh(string args)
        => ElevatedRunner.RunNetsh(args);

    private static (bool ok, string error) RunNetshResult(string args)
        => ElevatedRunner.RunNetsh(args);

    private static (bool ok, string output) RunCmd(string exe, string args)
        => ElevatedRunner.RunExecutable(exe, args);

    private static void ShellStart(string path, string args = "")
    {
        try
        {
            Process.Start(new ProcessStartInfo(path, args)
                { UseShellExecute = true });
        }
        catch (Exception ex)
{
    System.Diagnostics.Debug.WriteLine($"[FirewallService] {ex.GetType().Name}: {ex.Message}");
}
    }

    // ── Rule Export / Import (#4 / #37) ──────────────────────────────────────

    /// <summary>
    /// Exports current netsh advfirewall rules whose name starts with the
    /// WinNetControl prefix to a JSON file on the Desktop.
    /// Returns the path written, or null on error.
    /// </summary>
    public static string? ExportRules(System.Collections.Generic.IEnumerable<WinNetControl.Models.ProcessNetworkInfo> configs)
    {
        try
        {
            // Collect all blocked entries
            var entries = configs
                .Where(c => c.IsBlocked && !string.IsNullOrEmpty(c.ProcessPath))
                .Select(c => new RuleExportEntry
                {
                    Name         = c.ProcessName,
                    Path         = c.ProcessPath,
                    BlockInbound = c.BlockInbound,
                    BlockOutbound= c.BlockOutbound,
                    DataLimitMb  = c.DataLimitMb,
                    Notes        = c.Notes
                }).ToList();

            string json   = System.Text.Json.JsonSerializer.Serialize(entries,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string path    = System.IO.Path.Combine(desktop,
                $"WinNetControl_Rules_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            System.IO.File.WriteAllText(path, json);
            return path;
        }
        catch { return null; }
    }

    /// <summary>
    /// Imports rules from a JSON file. Returns count of rules applied, or -1 on error.
    /// </summary>
    public static int ImportRules(string filePath,
        System.Action<WinNetControl.Models.ProcessNetworkInfo> onEachRule)
    {
        try
        {
            string json    = System.IO.File.ReadAllText(filePath);
            var    entries = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<RuleExportEntry>>(json);
            if (entries == null) return 0;

            int count = 0;
            foreach (var e in entries)
            {
                if (string.IsNullOrEmpty(e.Path)) continue;
                BlockApp(e.Name, e.Path, e.BlockInbound, e.BlockOutbound);
                onEachRule(new WinNetControl.Models.ProcessNetworkInfo
                {
                    ProcessName   = e.Name,
                    ProcessPath   = e.Path,
                    IsBlocked     = true,
                    BlockInbound  = e.BlockInbound,
                    BlockOutbound = e.BlockOutbound,
                    DataLimitMb   = e.DataLimitMb,
                    Notes         = e.Notes
                });
                count++;
            }
            return count;
        }
        catch { return -1; }
    }

    private sealed class RuleExportEntry
    {
        public string Name          { get; set; } = "";
        public string Path          { get; set; } = "";
        public bool   BlockInbound  { get; set; } = true;
        public bool   BlockOutbound { get; set; } = true;
        public double DataLimitMb   { get; set; }
        public string Notes         { get; set; } = "";
    }
}
