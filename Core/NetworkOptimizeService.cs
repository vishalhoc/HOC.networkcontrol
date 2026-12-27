using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace WinNetControl.Core;

/// <summary>Windows TCP/IP stack and internet optimization commands.</summary>
public static class NetworkOptimizeService
{
    // ── TCP Optimizations ─────────────────────────────────────────────────────
    public static (bool ok, string output) SetTcpAutoTuning(string level = "normal")
        => RunNetsh($"int tcp set global autotuninglevel={level}");
    // levels: disabled, highlyrestricted, restricted, normal, experimental

    public static (bool ok, string output) SetCongestionProvider(string provider = "ctcp")
        => RunNetsh($"int tcp set supplemental template=internet congestionprovider={provider}");
    // ctcp (Compound TCP), cubic, DCTCP

    public static (bool ok, string output) EnableRss()
        => RunNetsh("int tcp set global rss=enabled");

    public static (bool ok, string output) DisableRss()
        => RunNetsh("int tcp set global rss=disabled");

    public static (bool ok, string output) EnableChimneyOffload()
        => RunNetsh("int tcp set global chimney=enabled");

    public static (bool ok, string output) DisableChimneyOffload()
        => RunNetsh("int tcp set global chimney=disabled");

    public static (bool ok, string output) SetInitialRto(int ms = 2000)
        => RunNetsh($"int tcp set global initialrto={ms}");

    public static (bool ok, string output) SetMaxSynRetransmissions(int count = 2)
        => RunNetsh($"int tcp set global maxsynretransmissions={count}");

    public static (bool ok, string output) EnableTimestamps()
        => RunNetsh("int tcp set global timestamps=enabled");

    public static (bool ok, string output) DisableTimestamps()
        => RunNetsh("int tcp set global timestamps=disabled");

    public static (bool ok, string output) EnableEcn()
        => RunNetsh("int tcp set global ecncapability=enabled");

    public static (bool ok, string output) DisableEcn()
        => RunNetsh("int tcp set global ecncapability=disabled");

    // ── Query Current TCP state ────────────────────────────────────────────────
    public static (bool ok, string output) QueryTcpGlobal()
        => RunNetsh("int tcp show global");

    public static (bool ok, string output) QueryUdpGlobal()
        => RunNetsh("int udp show global");

    public static (bool ok, string output) QueryIpGlobal()
        => RunNetsh("int ip show global");

    // ── DNS ───────────────────────────────────────────────────────────────────
    public static (bool ok, string output) FlushDns()
        => RunCmd("ipconfig /flushdns");

    public static (bool ok, string output) SetDnsServers(string adapter, string primary, string secondary)
    {
        var (ok1, o1) = RunNetsh($"int ip set dns name=\"{adapter}\" static {primary}");
        var (ok2, o2) = RunNetsh($"int ip add dns name=\"{adapter}\" {secondary} index=2");
        return (ok1 && ok2, o1 + "\n" + o2);
    }

    public static (bool ok, string output) SetDhcpDns(string adapter)
        => RunNetsh($"int ip set dns name=\"{adapter}\" dhcp");

    // ── Internet Fix & Repair helpers ─────────────────────────────────────────
    public static (bool ok, string output) RegisterDns()
        => ElevatedRunner.RunExecutable("ipconfig", "/registerdns");

    public static (bool ok, string output) ReleaseIp()
        => ElevatedRunner.RunExecutable("ipconfig", "/release");

    public static (bool ok, string output) RenewIp()
        => ElevatedRunner.RunExecutable("ipconfig", "/renew");

    public static (bool ok, string output) FlushArpCache()
        => ElevatedRunner.RunExecutable("arp", "-d *");

    public static (bool ok, string output) PurgeNetBiosCache()
        => ElevatedRunner.RunExecutable("nbtstat", "-R");

    public static (bool ok, string output) ResetWinHttpProxy()
        => ElevatedRunner.RunNetsh("winhttp reset proxy");

    public static (bool ok, string output) DisableSystemProxy()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
            if (key == null) return (false, "Could not open Internet Settings registry key.");
            key.SetValue("ProxyEnable", 0, Microsoft.Win32.RegistryValueKind.DWord);
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            return (true, "System proxy disabled (ProxyEnable=0, AutoConfigURL cleared).");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    public static (bool ok, string output) RestartNetworkServices()
        => ElevatedRunner.RunPowerShell(
            "foreach ($svc in @('Dnscache','Dhcp','NlaSvc','netprofm')) {\r\n" +
            "  try { Restart-Service -Name $svc -Force -ErrorAction Stop; Write-Output \"Restarted $svc\" }\r\n" +
            "  catch { Write-Output \"Skipped ${svc}: $($_.Exception.Message)\" }\r\n" +
            "}");

    public static (bool ok, string output) RestartActiveAdapters()
        => ElevatedRunner.RunPowerShell(
            "$adapters = Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and $_.Virtual -eq $false }\r\n" +
            "if (-not $adapters) { $adapters = Get-NetAdapter | Where-Object { $_.Status -eq 'Up' } }\r\n" +
            "foreach ($a in $adapters) {\r\n" +
            "  Write-Output \"Restarting $($a.Name)…\"\r\n" +
            "  Restart-NetAdapter -Name $a.Name -Confirm:$false -ErrorAction SilentlyContinue\r\n" +
            "}\r\n" +
            "Write-Output \"Restarted $($adapters.Count) adapter(s).\"");

    public static (bool ok, string output) ResetIpv6AndTunnels()
    {
        var sb = new StringBuilder();
        bool ok = true;
        foreach (var args in new[]
        {
            "int ipv6 reset",
            "int ipv6 set teredo default",
            "int ipv6 isatap set state default",
            "int ipv6 6to4 set state default"
        })
        {
            var (r, o) = RunNetsh(args);
            ok &= r;
            sb.AppendLine($"[netsh {args}]: {(r ? "OK" : "WARN")} {o}".Trim());
        }
        return (ok, sb.ToString());
    }

    public static (bool ok, string output) ResetTcpIpStackKeepFirewall()
    {
        var sb = new StringBuilder();
        bool ok = true;
        foreach (var (exe, args) in new[]
        {
            ("netsh", "winsock reset"),
            ("netsh", "int ip reset"),
            ("netsh", "int ipv6 reset"),
            ("netsh", "int tcp reset"),
            ("netsh", "winhttp reset proxy"),
            ("ipconfig", "/flushdns"),
            ("ipconfig", "/registerdns"),
            ("arp", "-d *"),
        })
        {
            var (r, o) = ElevatedRunner.RunExecutable(exe, args);
            if (exe == "netsh" && args.Contains("reset")) ok &= r;
            sb.AppendLine($"[{exe} {args}]: {(r ? "OK" : "WARN")}");
            if (!string.IsNullOrWhiteSpace(o)) sb.AppendLine("  " + o.Trim().Replace("\n", "\n  "));
        }
        return (ok, sb.ToString());
    }

    // ── Network Reset (full stack) ────────────────────────────────────────────
    public static (bool ok, string output) ResetAll()
    {
        var sb = new StringBuilder();
        bool ok = true;
        foreach (var (exe, args, critical) in new[]
        {
            ("netsh",    "winsock reset", true),
            ("netsh",    "int ip reset",  true),
            ("netsh",    "int tcp reset", true),
            ("ipconfig", "/release",      false),
            ("ipconfig", "/flushdns",     false),
            ("ipconfig", "/renew",        false),
        })
        {
            var (r, o) = ElevatedRunner.RunExecutable(exe, args);
            if (critical) ok &= r;
            sb.AppendLine($"[{exe} {args}]: {(r ? "OK" : "FAIL")}");
            if (!string.IsNullOrWhiteSpace(o)) sb.AppendLine(o.Trim());
        }
        return (ok, sb.ToString());
    }

    // ── Default TTL / Hop Limit (IPv4 & IPv6) ─────────────────────────────────
    public static (bool ok, string output) SetDefaultTtl(int ttl)
    {
        if (ttl < 1 || ttl > 255)
            return (false, "TTL must be between 1 and 255.");

        string script =
            $"$ttl = {ttl}\r\n" +
            "$ok = $true\r\n" +
            "try {\r\n" +
            "  New-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters' -Name 'DefaultTTL' -Value $ttl -PropertyType DWord -Force | Out-Null\r\n" +
            "  New-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip6\\Parameters' -Name 'DefaultHopLimit' -Value $ttl -PropertyType DWord -Force | Out-Null\r\n" +
            "  netsh int ipv4 set global defaultcurhoplimit=$ttl | Out-Null\r\n" +
            "  if ($LASTEXITCODE -ne 0) { $ok = $false }\r\n" +
            "  netsh int ipv6 set global defaultcurhoplimit=$ttl | Out-Null\r\n" +
            "  if ($LASTEXITCODE -ne 0) { $ok = $false }\r\n" +
            "  if (-not $ok) { exit 1 }\r\n" +
            "  Write-Output \"IPv4 DefaultTTL & IPv6 DefaultHopLimit set to $ttl (live + persistent).\"\r\n" +
            "} catch {\r\n" +
            "  Write-Error $_.Exception.Message\r\n" +
            "  exit 1\r\n" +
            "}";
        return ElevatedRunner.RunPowerShell(script);
    }

    public static (bool ok, string output) RevertDefaultTtl()
    {
        string script =
            "$ok = $true\r\n" +
            "try {\r\n" +
            "  Remove-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip\\Parameters' -Name 'DefaultTTL' -ErrorAction SilentlyContinue\r\n" +
            "  Remove-ItemProperty -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\Tcpip6\\Parameters' -Name 'DefaultHopLimit' -ErrorAction SilentlyContinue\r\n" +
            "  netsh int ipv4 set global defaultcurhoplimit=128 | Out-Null\r\n" +
            "  if ($LASTEXITCODE -ne 0) { $ok = $false }\r\n" +
            "  netsh int ipv6 set global defaultcurhoplimit=128 | Out-Null\r\n" +
            "  if ($LASTEXITCODE -ne 0) { $ok = $false }\r\n" +
            "  if (-not $ok) { exit 1 }\r\n" +
            "  Write-Output 'Reverted IPv4 DefaultTTL & IPv6 DefaultHopLimit to Windows default (128).'\r\n" +
            "} catch {\r\n" +
            "  Write-Error $_.Exception.Message\r\n" +
            "  exit 1\r\n" +
            "}";
        return ElevatedRunner.RunPowerShell(script);
    }

    // ── MTU ───────────────────────────────────────────────────────────────────
    public static (bool ok, string output) ShowMtu()
        => RunNetsh("int ipv4 show subinterfaces");

    public static (bool ok, string output) SetMtu(string ifAlias, int mtu)
        => RunNetsh($"int ipv4 set subinterface \"{ifAlias}\" mtu={mtu} store=persistent");

    // ── Firewall extras ───────────────────────────────────────────────────────
    public static (bool ok, string output) EnableKillSwitch()
    {
        // Block ALL outbound on all profiles — emergency internet off
        var (ok1, o1) = RunNetsh("advfirewall set allprofiles firewallpolicy blockinbound,blockoutbound");
        return (ok1, "⚠ Kill switch ON — all internet blocked!\n" + o1);
    }

    public static (bool ok, string output) DisableKillSwitch()
    {
        var (ok1, o1) = RunNetsh("advfirewall set allprofiles firewallpolicy blockinbound,allowoutbound");
        return (ok1, "Kill switch OFF — internet restored.\n" + o1);
    }

    public static (bool ok, string output) BlockPort(int port, string protocol = "any", string direction = "out")
        => RunNetsh($"advfirewall firewall add rule name=\"WinNetControl_Port_{port}_{direction}\" " +
                    $"dir={direction} action=block protocol={protocol} localport={port}");

    public static (bool ok, string output) UnblockPort(int port, string direction = "out")
        => RunNetsh($"advfirewall firewall delete rule name=\"WinNetControl_Port_{port}_{direction}\"");

    public static (bool ok, string output) ListWinNetControlRules()
        => RunCmd("netsh advfirewall firewall show rule name=all | findstr /C:\"WinNetControl\"");

    public static List<string> GetWinNetControlRuleNames()
    {
        var names = new List<string>();
        try
        {
            var (ok, json) = ElevatedRunner.RunDirect("powershell",
                "-NoProfile -NonInteractive -Command \"@(Get-NetFirewallRule | " +
                "Where-Object { $_.DisplayName -like 'WinNetControl*' } | " +
                "Select-Object -ExpandProperty DisplayName) | ConvertTo-Json -Compress\"",
                15_000);
            if (!ok || string.IsNullOrWhiteSpace(json)) return names;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                    if (el.ValueKind == System.Text.Json.JsonValueKind.String && el.GetString() is string s)
                        names.Add(s);
            }
            else if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.String && doc.RootElement.GetString() is string single)
            {
                names.Add(single);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NetworkOptimizeService] GetWinNetControlRuleNames failed: {ex.Message}");
        }
        return names;
    }

    public static (bool ok, string output) DeleteAllWinNetControlRules()
    {
        var (ok, out_) = ElevatedRunner.RunPowerShell(
            "Get-NetFirewallRule | Where-Object { $_.DisplayName -like 'WinNetControl*' } | Remove-NetFirewallRule -ErrorAction SilentlyContinue");
        return (ok, ok ? "All WinNetControl rules removed.\n" + out_ : out_);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────
    private static (bool ok, string output) RunNetsh(string args)
        => ElevatedRunner.RunNetsh(args);

    private static (bool ok, string output) RunCmd(string command)
        => ElevatedRunner.RunExecutable("cmd.exe", $"/c {command}");
}
