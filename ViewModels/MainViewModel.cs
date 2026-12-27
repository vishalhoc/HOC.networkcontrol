using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinNetControl.Core;
using WinNetControl.Models;

namespace WinNetControl.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly NetworkMonitorService _networkMonitor;
    private readonly NetworkSpeedMonitorService _speedMonitor;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _dispatcherQueue;
    private readonly VirusTotalService _vtService = new();
    private int _speedSortTickCount; // throttles speed-based re-sorts to every ~4.5 s

    // Imp#24: app-wide cancellation — cancelled in Dispose() on window close
    private readonly System.Threading.CancellationTokenSource _appCts = new();
    public System.Threading.CancellationToken AppToken => _appCts.Token;

    // FIX Bug#18: keep a hard reference so the timer is not garbage-collected
    // immediately (local 'var' in the constructor was eligible for GC at the
    // first collection after construction, causing the session clock to stop).
    private System.Threading.Timer? _sessionTimer;

    // FIX Bug#14: track in-flight VT scans by file path so a second button-click
    // while a scan is already running (or queued in the rate-limiter) is a no-op
    // rather than launching another concurrent API call that wastes quota.
    private readonly System.Collections.Generic.HashSet<string> _vtScanningPaths
        = new(StringComparer.OrdinalIgnoreCase);

    // FIX Bug#30: track in-flight block/unblock operations by process name.
    // Rapid double-clicks on the block toggle can fire two parallel firewall
    // rule additions, creating duplicate WinNetControl_Block_<name> rules that
    // are never cleaned up. Drop the second call while the first is in-flight.
    private readonly System.Collections.Generic.HashSet<string> _blockingInProgress
        = new(StringComparer.OrdinalIgnoreCase);


    public AppConfig CurrentConfig { get; internal set; }
    public HttpProxyService ProxyService { get; }
    public WinNetControl.Core.AppIconCache IconCache { get; } = new();

    // Session tracking
    public DateTime SessionStartTime { get; } = DateTime.Now;
    public string SessionDuration => FormatDuration(DateTime.Now - SessionStartTime);

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m {ts.Seconds:D2}s";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m {ts.Seconds:D2}s";
        return $"{ts.Seconds}s";
    }

    // EMA smoothing factor (0 = no smoothing, 1 = use only new value)
    private const double EmaAlpha = 0.3;

    // Self-exclusion: cache our own PID once so we can filter ourselves out of
    // the connection list. WinNetControl opens sockets for IP checks, VT scans,
    // proxy, etc. — they should never appear in the monitored app list.
    private static readonly int _ownPid =
        System.Diagnostics.Process.GetCurrentProcess().Id;

    // ── Connection Hysteresis State Machine ──────────────────────────────────
    // Professional debounce algorithm: connections must be MISSING from N
    // consecutive netstat snapshots before being marked as disconnected.
    // This eliminates rapid add/remove flicker for short-lived local sockets
    // (loopback IPC, SQL named pipes, local HTTP, etc.) that appear/disappear
    // every 1-2 ticks but are logically the same persistent connection.
    //
    // Thresholds are tuned per connection type:
    //   • Local (loopback / RFC-1918 / link-local): 5 misses ≈ 7.5 s
    //   • Internet (routable public IP):             2 misses ≈ 3.0 s
    //
    // Key format: "{pid}|{proto}|{localAddr}:{localPort}|{remoteAddr}:{remotePort}"
    private readonly System.Collections.Generic.Dictionary<string, int> _connMissCount = new();
    private readonly System.Collections.Generic.Dictionary<int, int> _procMissCount = new();

    private const int LocalConnMissThreshold    = 5;   // ticks before local conn → disconnected
    private const int InternetConnMissThreshold = 2;   // ticks before remote conn → disconnected
    private const int ProcessMissThreshold      = 3;   // ticks (~4.5 s) before vanished app is removed

    /// <summary>
    /// Returns true when the remote endpoint is a local-network address
    /// (loopback, RFC-1918 private, link-local, or empty/wildcard).
    /// Used to apply a longer hysteresis window for local connections.
    /// </summary>
    private static bool IsLocalEndpoint(string remoteAddress)
    {
        if (string.IsNullOrWhiteSpace(remoteAddress) ||
            remoteAddress is "0.0.0.0" or "::" or "*") return true;

        if (!System.Net.IPAddress.TryParse(remoteAddress, out var ip)) return true;

        if (System.Net.IPAddress.IsLoopback(ip)) return true;

        // IPv4 private ranges (RFC 1918) and link-local (169.254.x.x)
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
        }

        // IPv6 ULA (fc00::/7) and link-local (fe80::/10)
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;  // ULA fc00::/7
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true; // link-local
        }

        return false;
    }

    /// <summary>Stable fingerprint for the hysteresis dictionary.</summary>
    private static string ConnStabilityKey(int pid, ProcessConnection c)
        => $"{pid}|{c.Protocol}|{c.LocalAddress}:{c.LocalPort}|{c.RemoteAddress}:{c.RemotePort}";

    public MainViewModel()
    {
        CurrentConfig = ConfigService.Load();
        _selectedFilter = CurrentConfig.SelectedFilter;
        _selectedSort   = CurrentConfig.SelectedSort;
        _startWithWindows = CurrentConfig.StartWithWindows;
        _showOfflineBlockedApps = CurrentConfig.ShowOfflineBlockedApps;
        _blockNewApps = CurrentConfig.BlockNewApps;
        _blockNewAppsMode = CurrentConfig.BlockNewAppsMode;

        _dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

        ProxyService = new HttpProxyService(this);
        // Never leave stale per-app capture toggles checked when proxy starts stopped
        if (CurrentConfig.HttpCaptureApps.Count > 0)
        {
            CurrentConfig.HttpCaptureApps.Clear();
            SaveConfig();
        }

        _networkMonitor = new NetworkMonitorService(_dispatcherQueue);

        // Seed phantom blocked entries so they persist even without active internet
        foreach (var name in CurrentConfig.BlockedApps)
            _networkMonitor.KnownBlockedNames.Add(name);

        _networkMonitor.OnConnectionsUpdated += OnConnectionsUpdated;
        _networkMonitor.StartMonitoring();

        _speedMonitor = new NetworkSpeedMonitorService();
        _speedMonitor.OnSpeedUpdated += OnSpeedUpdated;
        _speedMonitor.StartMonitoring();

        // Make sure firewall is enabled once at startup
        RunFirewallTask(() => FirewallService.EnsureFirewallEnabled());

        // Create offline phantom entries for blocked apps not yet seen
        CreatePhantomBlockedEntries();

        LoadNetworkAdapters();

        // FIX Bug#18: assign to a field (not a local var) so the timer is never
        // collected by the GC between constructor return and actual use.
        _sessionTimer = new System.Threading.Timer(_ =>
        {
            _dispatcherQueue?.TryEnqueue(() => OnPropertyChanged(nameof(SessionDuration)));
        }, null, 1000, 1000);

        // IMP#11: Apply saved VT cache TTL from config
        if (CurrentConfig.VtCacheTtlDays > 0)
            _vtService.CacheTtl = TimeSpan.FromDays(CurrentConfig.VtCacheTtlDays);

        // Startup safety: remove this app itself + critical Windows processes from
        // BlockedApps so stale config entries never permanently break the system.
        SanitizeBlockedAppsOnStartup();
    }

    // ── Process names that must NEVER appear in BlockedApps ──────────────────
    private static readonly System.Collections.Generic.HashSet<string> _neverBlockNames =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "WinNetControl",                          // ourselves
            "lsass", "wininit", "winlogon", "csrss",
            "smss", "services", "System", "Idle"
        };

    /// <summary>
    /// Removes entries from BlockedApps that should never be blocked (the app
    /// itself, core Windows processes). Cleans up orphaned firewall rules too.
    /// Called once at startup so a bad config can never break connectivity.
    /// </summary>
    private void SanitizeBlockedAppsOnStartup()
    {
        var toRemove = CurrentConfig.BlockedApps
            .Where(n => _neverBlockNames.Contains(n))
            .ToList();

        if (toRemove.Count == 0) return;

        foreach (var name in toRemove)
        {
            CurrentConfig.BlockedApps.Remove(name);
            CurrentConfig.BlockedAppsInbound.Remove(name);
            CurrentConfig.BlockedAppsOutbound.Remove(name);
            _networkMonitor.KnownBlockedNames.Remove(name);

            // Remove orphaned firewall rules in background
            string snap = name;
            RunFirewallTask(() => FirewallService.UnblockApp(snap));
        }

        SaveConfig();
    }

    // ── Startup phantom entries ───────────────────────────────────────────────
    private void CreatePhantomBlockedEntries()
    {
        foreach (var name in CurrentConfig.BlockedApps)
        {
            if (!Processes.Any(p => string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)))
            {
                var phantom = new ProcessNetworkInfo
                {
                    ProcessId   = -(Processes.Count + 1),
                    ProcessName = name,
                    ProcessPath = string.Empty,
                    AppType     = "Blocked (Offline)",
                    IsBlocked   = true,
                    IsPhantom   = true,
                    BlockInbound  = CurrentConfig.BlockedAppsInbound.Contains(name),
                    BlockOutbound = CurrentConfig.BlockedAppsOutbound.Contains(name),
                    Notes         = CurrentConfig.AppNotes.TryGetValue(name, out string? notes) ? notes : string.Empty
                };
                if (!phantom.BlockInbound && !phantom.BlockOutbound)
                {
                    phantom.BlockInbound  = true;
                    phantom.BlockOutbound = true;
                }
                Processes.Add(phantom);
            }
        }
        ApplyFilterAndSort();
        _blockedCount = Processes.Count(p => p.IsBlocked);
        OnPropertyChanged(nameof(BlockedCountText));
    }

    // ── Network adapters ──────────────────────────────────────────────────────
    private void LoadNetworkAdapters()
    {
        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            {
                try
                {
                    var ipProps = ni.GetIPProperties();
                    if (ipProps?.GetIPv4Properties() != null)
                    {
                        int index = ipProps.GetIPv4Properties().Index;
                        NetworkAdapters.Add(new NetworkAdapterInfo { Name = ni.Name, InterfaceIndex = index, IsSelected = true });
                    }
                }
                catch { }
            }
        }
    }

    // ── Observable properties ─────────────────────────────────────────────────
    [ObservableProperty] public partial ObservableCollection<NetworkAdapterInfo> NetworkAdapters    { get; set; } = new();
    [ObservableProperty] public partial double GlobalUploadSpeed                                    { get; set; }
    [ObservableProperty] public partial double GlobalDownloadSpeed  { get; set; }
    [ObservableProperty] public partial long   GlobalTotalSent      { get; set; }
    [ObservableProperty] public partial Type?  CurrentPageType      { get; set; }

    // Payload for passing IP to PacketJourneyPage
    [ObservableProperty] public partial string TargetPacketJourneyIp { get; set; } = "";

    [ObservableProperty] public partial long GlobalTotalReceived { get; set; } // bytes downloaded this session

    // Pre-formatted stats bar strings
    public string GlobalUploadText        => FormatSpeed(GlobalUploadSpeed);
    public string GlobalDownloadText      => FormatSpeed(GlobalDownloadSpeed);
    public string GlobalTotalText         => FormatSize(GlobalTotalDataUsed);
    private int _blockedCount = 0;
    public string GlobalTotalSentText     => FormatSize(GlobalTotalSent);
    public string GlobalTotalReceivedText => FormatSize(GlobalTotalReceived);
    public string BlockedCountText        => $"{_blockedCount} blocked";

    partial void OnGlobalUploadSpeedChanged(double value)    => OnPropertyChanged(nameof(GlobalUploadText));
    partial void OnGlobalDownloadSpeedChanged(double value)  => OnPropertyChanged(nameof(GlobalDownloadText));
    partial void OnGlobalTotalDataUsedChanged(long value)    => OnPropertyChanged(nameof(GlobalTotalText));
    partial void OnGlobalTotalSentChanged(long value)        => OnPropertyChanged(nameof(GlobalTotalSentText));
    partial void OnGlobalTotalReceivedChanged(long value)    => OnPropertyChanged(nameof(GlobalTotalReceivedText));

    // Last-refreshed indicator — updated at the end of every OnConnectionsUpdated tick
    [ObservableProperty] public partial DateTime LastRefreshed { get; set; } = DateTime.Now;
    public string LastRefreshedText
    {
        get
        {
            var elapsed = DateTime.Now - LastRefreshed;  // use generated property, not backing field
            if (elapsed.TotalSeconds <  5)  return "Updated just now";
            if (elapsed.TotalSeconds < 60)  return $"Updated {(int)elapsed.TotalSeconds}s ago";
            return $"Updated {(int)elapsed.TotalMinutes}m ago";
        }
    }
    partial void OnLastRefreshedChanged(DateTime value) => OnPropertyChanged(nameof(LastRefreshedText));

    /// <summary>Triggers an immediate poll without waiting for the 1.5-second cycle.</summary>
    public void ForceRefresh() => _networkMonitor.ForceRefresh();

    public static string FormatSpeed(double kbps)
    {
        return kbps switch
        {
            >= 1_048_576 => $"{kbps / 1_048_576:F1} GB/s",
            >= 1_024     => $"{kbps / 1_024:F1} MB/s",
            _            => $"{kbps:F0} KB/s"
        };
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024)                 return $"{bytes} B";
        if (bytes < 1024 * 1024)          return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024)  return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    [ObservableProperty] public partial ObservableCollection<ProcessNetworkInfo> Processes         { get; set; } = new();
    [ObservableProperty] public partial ObservableCollection<ProcessNetworkInfo> FilteredProcesses { get; set; } = new();
    [ObservableProperty] public partial long GlobalTotalDataUsed { get; set; }

    /// <summary>Top 5 apps by total data used — updated each refresh cycle (#12).</summary>
    [ObservableProperty] public partial ObservableCollection<ProcessNetworkInfo> TopConsumers { get; set; } = new();

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) ApplyFilterAndSort(); }
    }

    public ObservableCollection<string> Filters { get; } = new()
        { "All", "Active Speed", "Internet Only", "Local Only", "Windows System", "Windows App", "Windows Component", "Windows Service", "Third-Party App", "Blocked Only", "Phantom (Offline)", "Suspicious", "Foreign" };
    public ObservableCollection<string> SortOptions { get; } = new()
        { "Data Used (High-Low)", "Total Speed", "Upload Speed", "Download Speed", "Connections (Most)", "Blocked First", "Name (A-Z)" };

    private string _selectedFilter = "All";
    public string SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value))
            {
                CurrentConfig.SelectedFilter = value;
                SaveConfig();
                ApplyFilterAndSort();
            }
        }
    }

    private string _selectedSort = "Data Used (High-Low)";
    public string SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (SetProperty(ref _selectedSort, value))
            {
                CurrentConfig.SelectedSort = value;
                SaveConfig();
                ApplyFilterAndSort();
            }
        }
    }

    // ── Protocol filter (#9) ──────────────────────────────────────────────────
    public ObservableCollection<string> ProtocolFilters { get; } = new()
        { "All Proto", "TCP only", "UDP only", "Has TCP+UDP" };

    private string _selectedProtocol = "All Proto";
    public string SelectedProtocol
    {
        get => _selectedProtocol;
        set { if (SetProperty(ref _selectedProtocol, value)) ApplyFilterAndSort(); }
    }

    // ── Startup with Windows ──────────────────────────────────────────────────
    private bool _startWithWindows;
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (SetProperty(ref _startWithWindows, value))
            {
                CurrentConfig.StartWithWindows = value;
                SaveConfig();
                if (value)
                    FirewallService.CreateStartupTask(FirewallService.GetCurrentExePath());
                else
                    FirewallService.RemoveStartupTask();
            }
        }
    }

    // ── Show offline blocked apps ─────────────────────────────────────────────
    private bool _showOfflineBlockedApps;
    public bool ShowOfflineBlockedApps
    {
        get => _showOfflineBlockedApps;
        set
        {
            if (SetProperty(ref _showOfflineBlockedApps, value))
            {
                CurrentConfig.ShowOfflineBlockedApps = value;
                SaveConfig();
                ApplyFilterAndSort();
            }
        }
    }

    // ── Block New Apps (auto-block any new process) ───────────────────────────
    private bool _blockNewApps;
    public bool BlockNewApps
    {
        get => _blockNewApps;
        set
        {
            if (SetProperty(ref _blockNewApps, value))
            {
                CurrentConfig.BlockNewApps = value;
                SaveConfig();
            }
        }
    }

    // ── Block New Apps — scope/mode ───────────────────────────────────────────────
    private string _blockNewAppsMode;
    public string BlockNewAppsMode
    {
        get => _blockNewAppsMode;
        set
        {
            if (SetProperty(ref _blockNewAppsMode, value))
            {
                CurrentConfig.BlockNewAppsMode = value;
                SaveConfig();
            }
        }
    }

    private bool ShouldBlockNewApp(ProcessNetworkInfo p)
    {
        if (!BlockNewApps) return false;
        if (p.IsSystemCritical) return false;                    // Never block critical Windows services
        if (_neverBlockNames.Contains(p.ProcessName)) return false; // Never block self or core OS
        if (string.IsNullOrWhiteSpace(p.ProcessPath)) return false;
        return BlockNewAppsMode switch
        {
            "Third-Party Only" => p.AppType == "Third-Party App",
            "Windows Services" => p.AppType == "Windows Service",
            "Windows Apps"     => p.AppType == "Windows App" || p.AppType == "Windows Component",
            "Windows System"   => p.AppType == "Windows System",
            _                  => true   // "All" — block everything (except guards above)
        };
    }

    // ── Connections update handler ────────────────────────────────────────────
    private void OnConnectionsUpdated(System.Collections.Generic.IEnumerable<ProcessNetworkInfo> activeProcesses)
    {
        // Snapshot connections on background thread before dispatching (thread-safety)
        var frozenSnapshot = activeProcesses
            .Select(p => (proc: p, conns: p.CurrentConnections.ToList()))
            .ToList();

        _dispatcherQueue?.TryEnqueue(() =>
        {
            try
            {
                var existingPids = new System.Collections.Generic.HashSet<int>();
                bool anyStructuralChange = false; // tracks add/remove/block visibility change

                foreach (var (newProc, currentConns) in frozenSnapshot)
                {
                    existingPids.Add(newProc.ProcessId);

                    var existingProc = Processes.FirstOrDefault(p =>
                        p.ProcessId == newProc.ProcessId &&
                        string.Equals(p.ProcessName, newProc.ProcessName, StringComparison.OrdinalIgnoreCase));

                    if (existingProc != null)
                    {
                        _procMissCount.Remove(newProc.ProcessId);

                        // Track visibility change (phantom toggle affects filter)
                        if (existingProc.IsPhantom != newProc.IsPhantom)
                        {
                            existingProc.IsPhantom = newProc.IsPhantom;
                            anyStructuralChange = true;
                        }

                        // If app is routed through our bound per-adapter proxy or firewall lock, display that REAL adapter
                        if (CurrentConfig.PreferredAdapters.TryGetValue(existingProc.ProcessName, out string? prefNic)
                            && !string.IsNullOrWhiteSpace(prefNic))
                        {
                            bool isFw = CurrentConfig.PreferredAdapterModes.TryGetValue(existingProc.ProcessName, out var pm)
                                        && string.Equals(pm, AdapterRoutingService.ModeFirewall, StringComparison.OrdinalIgnoreCase);
                            if (isFw)
                            {
                                string fwLabel = $"{prefNic} \uD83D\uDD12";
                                if (existingProc.AdapterName != fwLabel)
                                    existingProc.AdapterName = fwLabel;
                            }
                            else if (AdapterProxyService.IsProxyRunningForAdapter(prefNic))
                            {
                                string routedLabel = $"{prefNic} \u21C4";
                                if (existingProc.AdapterName != routedLabel)
                                    existingProc.AdapterName = routedLabel;
                            }
                        }

                        // FLICKER FIX: skip connection merging for blocked/phantom processes.
                        // Blocked processes have no live TCP connections (firewalled) so
                        // currentConns is empty every tick. Merging would RemoveAt() every
                        // existing connection, firing CollectionChanged repeatedly → shimmer.
                        // Their connections are already correct from when they were active.
                        // Skip mutating/reordering while user has frozen or is hovering this app's list
                        bool freezeOrder = existingProc.IsConnectionsPaused || existingProc.IsConnectionsHovered;

                        if (!existingProc.IsBlocked && !existingProc.IsPhantom && !freezeOrder)
                        {
                            // ── HYSTERESIS STATE MACHINE ─────────────────────────────────
                            // Build a set of all connection fingerprints seen in THIS tick.
                            var snapshotKeys = new System.Collections.Generic.HashSet<string>();
                            foreach (var c in currentConns)
                                snapshotKeys.Add(ConnStabilityKey(newProc.ProcessId, c));

                            // ── PASS 1: Process connections that ARE in the current snapshot ──
                            foreach (var c in currentConns)
                            {
                                string stabKey = ConnStabilityKey(newProc.ProcessId, c);

                                // Reset miss counter — this connection is alive again
                                _connMissCount.Remove(stabKey);

                                var existing = existingProc.Connections.FirstOrDefault(
                                    o => o.Protocol      == c.Protocol      &&
                                         o.LocalPort     == c.LocalPort     &&
                                         o.RemotePort    == c.RemotePort    &&
                                         o.LocalAddress  == c.LocalAddress  &&
                                         o.RemoteAddress == c.RemoteAddress);

                                if (existing != null)
                                {
                                    // Re-activate if it was in the disconnecting window
                                    if (!existing.IsActive || existing.DisconnectedAt != DateTime.MinValue)
                                    {
                                        existing.IsActive       = true;
                                        existing.DisconnectedAt = DateTime.MinValue;
                                    }
                                    existing.State = c.State;
                                }
                                else
                                {
                                    // Append new connections stably instead of Insert(0) so existing
                                    // rows don't constantly jump down while reading or clicking controls.
                                    c.DisconnectedAt = DateTime.MinValue;
                                    c.IsActive       = true;
                                    existingProc.Connections.Add(c);
                                    EnrichGeoIp(c);
                                }
                            }

                            // ── PASS 2: Process connections MISSING from snapshot ─────────
                            // Use hysteresis: increment miss count; only mark disconnected
                            // after the threshold for that connection type is reached.
                            // This prevents short-lived local sockets from flickering.
                            for (int j = 0; j < existingProc.Connections.Count; j++)
                            {
                                var o       = existingProc.Connections[j];
                                string stabKey = ConnStabilityKey(existingProc.ProcessId, o);

                                if (snapshotKeys.Contains(stabKey)) continue;   // still alive
                                if (o.DisconnectedAt != DateTime.MinValue)  continue;   // already in grace period
                                if (o.IsPinned)                            continue;   // pinned — never auto-disconnect

                                // Increment consecutive-miss counter
                                _connMissCount.TryGetValue(stabKey, out int misses);
                                misses++;
                                _connMissCount[stabKey] = misses;

                                // Choose threshold based on remote endpoint type
                                bool isLocal = IsLocalEndpoint(o.RemoteAddress);
                                int threshold = isLocal
                                    ? LocalConnMissThreshold      // 5 ticks ≈ 7.5 s
                                    : InternetConnMissThreshold;  // 2 ticks ≈ 3.0 s

                                if (misses >= threshold)
                                {
                                    // Threshold reached — transition to DISCONNECTED state
                                    _connMissCount.Remove(stabKey);   // clean up counter
                                    o.IsActive       = false;
                                    o.DisconnectedAt = DateTime.Now;  // starts 8 s removal grace

                                    // Update state badge to reflect closure
                                    string ns = o.NormalizedState;
                                    if (ns is "ESTABLISHED" or "SYN_SENT" or "SYN_RCVD" or "OBSERVED")
                                        o.State = "CLOSED";
                                    else if (ns is "LISTEN" or "LISTENING")
                                        o.State = "CLOSED";
                                    // CLOSE_WAIT / TIME_WAIT / FIN_WAIT — preserve their OS state
                                }
                                // else: still within debounce window — connection stays VISIBLE
                                // and IsActive remains true (no visual change to the user)
                            }

                            existingProc.RefreshConnectionStats();
                        }


                    }
                    else
                    {
                        // ── New process ─────────────────────────────────────────────────
                        anyStructuralChange = true;

                        // If PID exists with different name (OS reuse), remove stale entry
                        var stale = Processes.FirstOrDefault(p =>
                            p.ProcessId == newProc.ProcessId && !p.IsPhantom);
                        if (stale != null) Processes.Remove(stale);

                        string name = newProc.ProcessName;
                        newProc.IsPinned             = CurrentConfig.PinnedApps.Contains(name);
                        newProc.IsHttpCaptureEnabled = CurrentConfig.HttpCaptureApps.Contains(name);

                        if (CurrentConfig.PreferredAdapters.TryGetValue(name, out string? newPrefNic)
                            && !string.IsNullOrWhiteSpace(newPrefNic))
                        {
                            bool isFw = CurrentConfig.PreferredAdapterModes.TryGetValue(name, out var npm)
                                        && string.Equals(npm, AdapterRoutingService.ModeFirewall, StringComparison.OrdinalIgnoreCase);
                            if (isFw)
                                newProc.AdapterName = $"{newPrefNic} \uD83D\uDD12";
                            else if (AdapterProxyService.IsProxyRunningForAdapter(newPrefNic))
                                newProc.AdapterName = $"{newPrefNic} \u21C4";
                        }

                        bool isBlocked = CurrentConfig.BlockedApps.Contains(name);
                        newProc.IsBlocked    = isBlocked;
                        newProc.BlockInbound  = CurrentConfig.BlockedAppsInbound.Contains(name);
                        newProc.BlockOutbound = CurrentConfig.BlockedAppsOutbound.Contains(name);
                        if (isBlocked && !newProc.BlockInbound && !newProc.BlockOutbound)
                        {
                            newProc.BlockInbound  = true;
                            newProc.BlockOutbound = true;
                        }

                        if (!isBlocked && ShouldBlockNewApp(newProc))
                        {
                            newProc.IsBlocked    = true;
                            newProc.BlockInbound  = true;
                            newProc.BlockOutbound = true;
                            if (!CurrentConfig.BlockedApps.Contains(name)) CurrentConfig.BlockedApps.Add(name);
                            CurrentConfig.BlockedAppsInbound.Add(name);
                            CurrentConfig.BlockedAppsOutbound.Add(name);
                            _networkMonitor.KnownBlockedNames.Add(name);
                            string snapPath = newProc.ProcessPath;
                            RunFirewallTask(() => FirewallService.BlockApp(name, snapPath, true, true));
                        }
                        else if (!isBlocked)
                        {
                            ShowNewAppToast(name, newProc.ProcessPath ?? "");
                        }

                        foreach (var c in currentConns)
                        {
                            var rec = CurrentConfig.BlockedConnections.FirstOrDefault(r =>
                                string.Equals(r.ProcessName, name, StringComparison.OrdinalIgnoreCase) &&
                                r.RemoteAddress == c.RemoteAddress && r.RemotePort == c.RemotePort);
                            if (rec != null) { c.IsBlocked = true; c.BlockInbound = rec.BlockInbound; c.BlockOutbound = rec.BlockOutbound; }
                        }

                        newProc.Connections.Clear();
                        foreach (var c in currentConns) { newProc.Connections.Add(c); EnrichGeoIp(c); }
                        newProc.RefreshConnectionStats();

                        newProc.IsNewlyDiscovered = true;
                        newProc.DiscoveredAt      = DateTime.Now;

                        var phantom = Processes.FirstOrDefault(p => p.IsPhantom &&
                            string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase));
                        if (phantom != null) Processes.Remove(phantom);

                        if (CurrentConfig.AppNotes.TryGetValue(name, out string? appNotes))
                            newProc.Notes = appNotes;

                        Processes.Add(newProc);

                        // Restore cached VT result (no API call — instant from disk)
                        if (!string.IsNullOrWhiteSpace(newProc.ProcessPath))
                        {
                            var cached = _vtService.TryGetCachedByPath(newProc.ProcessPath);
                            if (cached != null)
                            {
                                newProc.VtStatus = cached.Status;
                                newProc.VtScore  = cached.Message;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(newProc.ProcessPath))
                        {
                            System.Threading.Tasks.Task.Run(async () =>
                            {
                                var img = await IconCache.GetIconAsync(newProc.ProcessPath);
                                if (img != null)
                                    _dispatcherQueue.TryEnqueue(() => newProc.AppIcon = img);
                            });
                        }

                        if (newProc.IsBlocked && !string.IsNullOrWhiteSpace(newProc.ProcessPath))
                        {
                            string snapPath = newProc.ProcessPath;
                            bool snapIn = newProc.BlockInbound, snapOut = newProc.BlockOutbound;
                            RunFirewallTask(() =>
                                FirewallService.BlockApp(name, snapPath, snapIn, snapOut));
                        }
                    }
                }

                // Remove dead non-blocked non-phantom processes ONLY after hysteresis threshold
                // so transient netstat gaps never blink an entire app row out and back in.
                for (int i = Processes.Count - 1; i >= 0; i--)
                {
                    var p = Processes[i];
                    if (existingPids.Contains(p.ProcessId))
                    {
                        _procMissCount.Remove(p.ProcessId);
                        continue;
                    }
                    if (!p.IsBlocked && !p.IsPhantom)
                    {
                        int misses = _procMissCount.TryGetValue(p.ProcessId, out int m) ? m + 1 : 1;
                        if (misses < ProcessMissThreshold)
                        {
                            _procMissCount[p.ProcessId] = misses;
                            continue; // Keep smoothly visible during grace window
                        }

                        _procMissCount.Remove(p.ProcessId);
                        // Clean up hysteresis counters for this process's connections
                        string pidPrefix = $"{p.ProcessId}|";
                        foreach (var k in System.Linq.Enumerable.ToList(
                            System.Linq.Enumerable.Where(_connMissCount, kv => kv.Key.StartsWith(pidPrefix))))
                            _connMissCount.Remove(k.Key);

                        Processes.RemoveAt(i);
                        anyStructuralChange = true;
                    }
                }

                // Expire "NEW" badge after 30 s
                foreach (var p in Processes)
                    if (p.IsNewlyDiscovered && (DateTime.Now - p.DiscoveredAt).TotalSeconds > 30)
                        p.IsNewlyDiscovered = false;

                LastRefreshed = DateTime.Now;
                OnPropertyChanged(nameof(LastRefreshedText));
                if (anyStructuralChange) 
                {
                    _blockedCount = Processes.Count(p => p.IsBlocked);
                    OnPropertyChanged(nameof(BlockedCountText));
                }

                // Speed-sort throttle: re-sorting every tick causes continuous Move() calls
                // on FilteredProcesses → visible row hopping. Structural adds/removes update
                // immediately in-place; dynamic speed/data re-sorts run every 6th tick (~9 s).
                _speedSortTickCount++;
                bool speedSort = (SelectedSort == "Upload Speed" ||
                                  SelectedSort == "Download Speed" ||
                                  SelectedSort == "Total Speed" ||
                                  SelectedSort == "Data Used (High-Low)") &&
                                  _speedSortTickCount % 6 == 0;
                if (anyStructuralChange || speedSort)
                    ApplyFilterAndSort();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ConnectionManager] OnConnectionsUpdated: {ex.Message}\n{ex.StackTrace}");
            }
        });
    }




    // ── Filter & Sort ─────────────────────────────────────────────────────────

    public void ApplyFilterAndSort()
    {
        System.Collections.Generic.IEnumerable<ProcessNetworkInfo> query = Processes;

        // Always exclude our own process — WinNetControl opens sockets for
        // background tasks (IP checks, VT scans, proxy) that must not appear.
        query = query.Where(p => p.ProcessId != _ownPid
                              && !p.ProcessName.Equals("WinNetControl",
                                     StringComparison.OrdinalIgnoreCase));
        if (!ShowOfflineBlockedApps)
            query = query.Where(p => !p.IsPhantom);

        if (!string.IsNullOrWhiteSpace(SearchText))
            query = query.Where(p => MatchesSearch(p, SearchText));

        if (SelectedFilter == "Blocked Only")
            query = query.Where(p => p.IsBlocked);
        else if (SelectedFilter == "Phantom (Offline)")
            query = query.Where(p => p.IsPhantom);
        else if (SelectedFilter == "Suspicious")
            query = query.Where(p => p.IsSuspicious);
        else if (SelectedFilter == "Active Speed")
            query = query.Where(p => p.UploadSpeed > 1 || p.DownloadSpeed > 1);
        else if (SelectedFilter == "Internet Only" || SelectedFilter == "Foreign")
            query = query.Where(p => p.Connections.Any(c =>
                !string.IsNullOrEmpty(c.RemoteAddress) &&
                c.RemoteAddress != "*" &&
                c.RemoteAddress != "0.0.0.0" &&
                c.RemoteAddress != "::" &&
                !IsLocalEndpoint(c.RemoteAddress)));
        else if (SelectedFilter == "Local Only")
            query = query.Where(p => p.Connections.Count > 0 && p.Connections.All(c => IsLocalEndpoint(c.RemoteAddress)));
        else if (SelectedFilter != "All")
            query = query.Where(p => p.AppType == SelectedFilter);

        if (SelectedProtocol == "TCP only")
            query = query.Where(p => p.Connections.Any(c => c.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase))
                                  && !p.Connections.Any(c => c.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase)));
        else if (SelectedProtocol == "UDP only")
            query = query.Where(p => p.Connections.Any(c => c.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase))
                                  && !p.Connections.Any(c => c.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase)));
        else if (SelectedProtocol == "Has TCP+UDP")
            query = query.Where(p => p.Connections.Any(c => c.Protocol.StartsWith("TCP", StringComparison.OrdinalIgnoreCase))
                                  && p.Connections.Any(c => c.Protocol.StartsWith("UDP", StringComparison.OrdinalIgnoreCase)));

        // Quantize speed sort keys to 1 KB/s buckets so tiny sub-KB noise never swaps rows.
        IOrderedEnumerable<ProcessNetworkInfo> orderedQuery = SelectedSort switch
        {
            "Data Used (High-Low)" => query.OrderByDescending(p => p.IsPinned).ThenByDescending(p => p.TotalDataUsed),
            "Total Speed"          => query.OrderByDescending(p => p.IsPinned).ThenByDescending(p => (long)((p.UploadSpeed + p.DownloadSpeed) / 1024.0)).ThenByDescending(p => p.TotalDataUsed),
            "Upload Speed"         => query.OrderByDescending(p => p.IsPinned).ThenByDescending(p => (long)(p.UploadSpeed / 1024.0)).ThenByDescending(p => p.TotalDataUsed),
            "Download Speed"       => query.OrderByDescending(p => p.IsPinned).ThenByDescending(p => (long)(p.DownloadSpeed / 1024.0)).ThenByDescending(p => p.TotalDataUsed),
            "Connections (Most)"   => query.OrderByDescending(p => p.IsPinned).ThenByDescending(p => p.ConnectionCount).ThenByDescending(p => p.TotalDataUsed),
            "Blocked First"        => query.OrderByDescending(p => p.IsPinned).ThenByDescending(p => p.IsBlocked).ThenByDescending(p => p.TotalDataUsed),
            _                      => query.OrderByDescending(p => p.IsPinned).ThenBy(p => p.ProcessName)
        };

        var sortedList = orderedQuery.ToList();

        // Fast O(n) no-op guard: if exact same items in exact same order, touch nothing.
        if (sortedList.Count == FilteredProcesses.Count)
        {
            bool identical = true;
            for (int i = 0; i < sortedList.Count; i++)
            {
                if (!ReferenceEquals(sortedList[i], FilteredProcesses[i])) { identical = false; break; }
            }
            if (identical)
            {
                UpdateTopConsumers();
                return;
            }
        }

        // True O(n) in-place diff using ReferenceEquality:
        // 1. Remove only items no longer in sortedList (preserves all other Expander containers).
        var desiredSet = new System.Collections.Generic.HashSet<ProcessNetworkInfo>(
            sortedList, System.Collections.Generic.ReferenceEqualityComparer.Instance);
        for (int i = FilteredProcesses.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(FilteredProcesses[i]))
                FilteredProcesses.RemoveAt(i);
        }

        // 2. Insert new items or move only out-of-position items (zero Clear(), zero whole-list refresh).
        var posMap = new System.Collections.Generic.Dictionary<ProcessNetworkInfo, int>(
            FilteredProcesses.Count, System.Collections.Generic.ReferenceEqualityComparer.Instance);
        for (int i = 0; i < FilteredProcesses.Count; i++)
            posMap[FilteredProcesses[i]] = i;

        for (int i = 0; i < sortedList.Count; i++)
        {
            var item = sortedList[i];
            if (i < FilteredProcesses.Count && ReferenceEquals(FilteredProcesses[i], item))
                continue;

            if (posMap.TryGetValue(item, out int cur))
            {
                if (cur != i)
                {
                    FilteredProcesses.Move(cur, i);
                    // Update shifted positions in map
                    int lo = Math.Min(cur, i), hi = Math.Max(cur, i);
                    for (int k = lo; k <= hi; k++)
                        posMap[FilteredProcesses[k]] = k;
                }
            }
            else
            {
                FilteredProcesses.Insert(i, item);
                for (int k = i; k < FilteredProcesses.Count; k++)
                    posMap[FilteredProcesses[k]] = k;
            }
        }

        UpdateTopConsumers();
    }

    private bool MatchesSearch(ProcessNetworkInfo p, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        query = query.Trim().ToLowerInvariant();
        
        if (p.ProcessName.ToLowerInvariant().Contains(query)) return true;
        
        if (p.Connections.Any(c =>
            (c.RemoteAddress?.ToLowerInvariant().Contains(query) ?? false) ||
            (c.GeoCountry?.ToLowerInvariant().Contains(query) ?? false) ||
            c.RemotePort.ToString() == query ||
            c.LocalPort.ToString() == query))
            return true;
        
        return false;
    }

    public bool IsTrusted(ProcessNetworkInfo p) 
        => CurrentConfig.TrustedApps.Contains(p.ProcessName);

    public void ToggleTrust(ProcessNetworkInfo p)
    {
        if (CurrentConfig.TrustedApps.Contains(p.ProcessName))
            CurrentConfig.TrustedApps.Remove(p.ProcessName);
        else
            CurrentConfig.TrustedApps.Add(p.ProcessName);
        p.IsTrusted = CurrentConfig.TrustedApps.Contains(p.ProcessName);
        SaveConfig();
    }

    private void UpdateTopConsumers()
    {
        // Update Top 5 consumers
        var top5 = Processes
            .Where(p => !p.IsPhantom && p.TotalDataUsed > 0)
            .OrderByDescending(p => p.TotalDataUsed)
            .Take(5).ToList();
        for (int i = TopConsumers.Count - 1; i >= 0; i--)
            if (!top5.Contains(TopConsumers[i])) TopConsumers.RemoveAt(i);
        for (int i = 0; i < top5.Count; i++)
        {
            var item = top5[i];
            int cur  = TopConsumers.IndexOf(item);
            if (cur == -1) TopConsumers.Insert(i, item);
            else if (cur != i) TopConsumers.Move(cur, i);
        }
    }

    // ── Block / Unblock ───────────────────────────────────────────────────────
    public void ToggleBlock(ProcessNetworkInfo process, bool? blockInbound = null, bool? blockOutbound = null)
    {
        if (process == null) return;

        // Refuse to block system-critical processes (DNS, DHCP, etc.)
        if ((process.IsSystemCritical || _neverBlockNames.Contains(process.ProcessName)) && !process.IsBlocked)
        {
            if (App.MainWindow is MainWindow mw)
                mw.ShowToast("Cannot Block This Process",
                    $"'{process.ProcessName}' is a protected process and cannot be blocked.");
            return;
        }

        string name = process.ProcessName;
        string path = process.ProcessPath;

        // BUG#30: drop duplicate calls while a firewall rule operation is in-flight
        lock (_blockingInProgress)
        {
            if (!_blockingInProgress.Add(name)) return;
        }

        try
        {
            if (process.IsBlocked)
            {
                bool doIn  = blockInbound  ?? process.BlockInbound;
                bool doOut = blockOutbound ?? process.BlockOutbound;

                if (!doIn && !doOut) { doIn = true; doOut = true; }

                process.BlockInbound  = doIn;
                process.BlockOutbound = doOut;

                if (!CurrentConfig.BlockedApps.Contains(name))                  CurrentConfig.BlockedApps.Add(name);
                if (doIn  && !CurrentConfig.BlockedAppsInbound.Contains(name))  CurrentConfig.BlockedAppsInbound.Add(name);
                if (!doIn)  CurrentConfig.BlockedAppsInbound.Remove(name);
                if (doOut && !CurrentConfig.BlockedAppsOutbound.Contains(name)) CurrentConfig.BlockedAppsOutbound.Add(name);
                if (!doOut) CurrentConfig.BlockedAppsOutbound.Remove(name);

                _networkMonitor.KnownBlockedNames.Add(name);

                if (!string.IsNullOrWhiteSpace(path))
                    RunFirewallTask(() =>
                    {
                        try { FirewallService.BlockApp(name, path, doIn, doOut); }
                        finally { lock (_blockingInProgress) _blockingInProgress.Remove(name); }
                    });
                else
                    lock (_blockingInProgress) _blockingInProgress.Remove(name);
            }
            else
            {
                process.BlockInbound  = false;
                process.BlockOutbound = false;

                CurrentConfig.BlockedApps.Remove(name);
                CurrentConfig.BlockedAppsInbound.Remove(name);
                CurrentConfig.BlockedAppsOutbound.Remove(name);
                _networkMonitor.KnownBlockedNames.Remove(name);

                RunFirewallTask(() =>
                {
                    try { FirewallService.UnblockApp(name); }
                    finally { lock (_blockingInProgress) _blockingInProgress.Remove(name); }
                });

                if (process.IsPhantom)
                    _dispatcherQueue?.TryEnqueue(() => { Processes.Remove(process); ApplyFilterAndSort(); });
            }
        }
        catch
        {
            // If we fail before launching the Task, make sure we release the lock
            lock (_blockingInProgress) _blockingInProgress.Remove(name);
            throw;
        }

        _blockedCount += process.IsBlocked ? 1 : -1;
        OnPropertyChanged(nameof(BlockedCountText));
        SaveConfig();
    }

    public void ToggleBlockInbound(ProcessNetworkInfo process)
    {
        if (process == null) return;

        string name = process.ProcessName;
        string path = process.ProcessPath;
        bool   val  = process.BlockInbound;

        bool wasBlocked = process.IsBlocked;
        process.IsBlocked = process.BlockInbound || process.BlockOutbound;
        if (wasBlocked != process.IsBlocked) {
            _blockedCount += process.IsBlocked ? 1 : -1;
        }

        if (process.IsBlocked)
        {
            if (!CurrentConfig.BlockedApps.Contains(name)) CurrentConfig.BlockedApps.Add(name);
            _networkMonitor.KnownBlockedNames.Add(name);
        }
        else
        {
            // Both directions now off — prune from BlockedApps
            CurrentConfig.BlockedApps.Remove(name);
            _networkMonitor.KnownBlockedNames.Remove(name);
        }

        if (val) { if (!CurrentConfig.BlockedAppsInbound.Contains(name)) CurrentConfig.BlockedAppsInbound.Add(name); }
        else CurrentConfig.BlockedAppsInbound.Remove(name);

        OnPropertyChanged(nameof(BlockedCountText));
        SaveConfig();

        if (string.IsNullOrWhiteSpace(path)) return;
        RunFirewallTask(() =>
        {
            if (val) FirewallService.BlockAppInbound(name, path);
            else     FirewallService.UnblockAppInbound(name);
        });
    }

    public void ToggleBlockOutbound(ProcessNetworkInfo process)
    {
        if (process == null) return;

        string name = process.ProcessName;
        string path = process.ProcessPath;
        bool   val  = process.BlockOutbound;

        bool wasBlocked = process.IsBlocked;
        process.IsBlocked = process.BlockInbound || process.BlockOutbound;
        if (wasBlocked != process.IsBlocked) {
            _blockedCount += process.IsBlocked ? 1 : -1;
        }

        if (process.IsBlocked)
        {
            if (!CurrentConfig.BlockedApps.Contains(name)) CurrentConfig.BlockedApps.Add(name);
            _networkMonitor.KnownBlockedNames.Add(name);
        }
        else
        {
            // Both directions now off — prune from BlockedApps
            CurrentConfig.BlockedApps.Remove(name);
            _networkMonitor.KnownBlockedNames.Remove(name);
        }

        if (val) { if (!CurrentConfig.BlockedAppsOutbound.Contains(name)) CurrentConfig.BlockedAppsOutbound.Add(name); }
        else CurrentConfig.BlockedAppsOutbound.Remove(name);

        OnPropertyChanged(nameof(BlockedCountText));
        SaveConfig();

        if (string.IsNullOrWhiteSpace(path)) return;
        RunFirewallTask(() =>
        {
            if (val) FirewallService.BlockAppOutbound(name, path);
            else     FirewallService.UnblockAppOutbound(name);
        });
    }

    public void ToggleConnectionBlock(ProcessConnection connection, bool? blockInbound = null, bool? blockOutbound = null)
    {
        if (connection == null) return;
        var process = Processes.FirstOrDefault(p => p.ProcessId == connection.ProcessId);
        if (process == null) return;

        bool doIn  = blockInbound  ?? connection.BlockInbound;
        bool doOut = blockOutbound ?? connection.BlockOutbound;

        // If toggling the main block switch, align In/Out directions
        if (blockInbound == null && blockOutbound == null)
        {
            if (connection.IsBlocked)
            {
                if (!doIn && !doOut) { doIn = true; doOut = true; }
            }
            else
            {
                doIn = false;
                doOut = false;
            }
        }

        connection.BlockInbound  = doIn;
        connection.BlockOutbound = doOut;
        connection.IsBlocked     = doIn || doOut;

        process.RefreshConnectionStats();

        string procPath   = process.ProcessPath;
        string procName   = process.ProcessName;
        string remoteAddr = connection.RemoteAddress;
        int remotePort    = connection.RemotePort;
        int localPort     = connection.LocalPort;

        if (connection.IsBlocked)
        {
            RunFirewallTask(() =>
                FirewallService.BlockConnection(procPath, remoteAddr, remotePort, localPort, doIn, doOut));

            var rec = CurrentConfig.BlockedConnections.FirstOrDefault(r =>
                r.ProcessName == procName && r.RemoteAddress == remoteAddr &&
                r.RemotePort == remotePort && r.LocalPort == localPort);
            if (rec == null)
            {
                CurrentConfig.BlockedConnections.Add(new BlockedConnectionRecord
                {
                    ProcessName = procName, ProcessPath = procPath,
                    RemoteAddress = remoteAddr, RemotePort = remotePort, LocalPort = localPort,
                    BlockInbound = doIn, BlockOutbound = doOut
                });
            }
            else { rec.BlockInbound = doIn; rec.BlockOutbound = doOut; }
        }
        else
        {
            RunFirewallTask(() =>
                FirewallService.UnblockConnection(procPath, remoteAddr, remotePort, localPort));
            CurrentConfig.BlockedConnections.RemoveAll(r =>
                r.ProcessName == procName && r.RemoteAddress == remoteAddr &&
                r.RemotePort == remotePort && r.LocalPort == localPort);
        }
        SaveConfig();
        BlockedConnectionStore.NotifyBlockChange(procName, remoteAddr, remotePort, localPort, connection.IsBlocked);
    }

    /// <summary>
    /// Keeps the live connection model and persisted state aligned when a
    /// connection rule is removed directly from the Firewall page.
    /// </summary>
    public void RemoveConnectionBlockByEndpoint(string remoteAddress, int remotePort, int localPort)
    {
        if (string.IsNullOrWhiteSpace(remoteAddress)) return;

        CurrentConfig.BlockedConnections.RemoveAll(record =>
            string.Equals(record.RemoteAddress, remoteAddress, StringComparison.OrdinalIgnoreCase) &&
            record.RemotePort == remotePort && record.LocalPort == localPort);

        foreach (var process in Processes)
        {
            foreach (var connection in process.Connections.Where(connection =>
                         string.Equals(connection.RemoteAddress, remoteAddress, StringComparison.OrdinalIgnoreCase) &&
                         connection.RemotePort == remotePort && connection.LocalPort == localPort))
            {
                connection.IsBlocked = false;
                connection.BlockInbound = false;
                connection.BlockOutbound = false;
            }
            process.RefreshConnectionStats();
        }

        SaveConfig();
        // An empty process name intentionally targets every process with this endpoint.
        BlockedConnectionStore.NotifyBlockChange(string.Empty, remoteAddress, remotePort, localPort, false);
    }

    // ── Pin ───────────────────────────────────────────────────────────────────
    public void TogglePin(ProcessNetworkInfo process)
    {
        if (process == null) return;
        if (process.IsPinned) { if (!CurrentConfig.PinnedApps.Contains(process.ProcessName)) CurrentConfig.PinnedApps.Add(process.ProcessName); }
        else CurrentConfig.PinnedApps.Remove(process.ProcessName);
        SaveConfig();
        ApplyFilterAndSort();
    }

    // ── HTTP Capture ──────────────────────────────────────────────────────────
    public void ToggleHttpCapture(ProcessNetworkInfo process)
    {
        if (process == null) return;
        bool enable = process.IsHttpCaptureEnabled;

        // Keep all rows sharing the same ProcessName in sync (e.g. multi-process browsers)
        foreach (var p in Processes)
        {
            if (string.Equals(p.ProcessName, process.ProcessName, StringComparison.OrdinalIgnoreCase))
                p.IsHttpCaptureEnabled = enable;
        }

        if (enable)
        {
            if (!CurrentConfig.HttpCaptureApps.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase))
                CurrentConfig.HttpCaptureApps.Add(process.ProcessName);
            ProxyService.SyncCaptureTargets(Processes);
            try
            {
                // Always enable Windows system proxy when turning on HTTP capture from Connections,
                // otherwise NO traffic ever reaches 127.0.0.1:8899!
                CurrentConfig.EnableSystemProxy = true;
                ProxyService.Start(setSystemProxy: true);

                // Warn if this app is already locked to a separate per-app adapter proxy (bypasses system proxy)
                if (CurrentConfig.PreferredAdapters.TryGetValue(process.ProcessName, out var prefNic)
                    && !string.IsNullOrWhiteSpace(prefNic)
                    && AdapterProxyService.IsProxyRunningForAdapter(prefNic))
                {
                    App.MainWindow?.ShowToast(
                        "HTTP Inspector",
                        $"'{process.ProcessName}' is routed via {prefNic} adapter proxy, which bypasses the system proxy. Set its adapter to 'Default' to capture all HTTP traffic.",
                        "warning");
                }
            }
            catch (Exception ex)
            {
                foreach (var p in Processes)
                    if (string.Equals(p.ProcessName, process.ProcessName, StringComparison.OrdinalIgnoreCase))
                        p.IsHttpCaptureEnabled = false;
                CurrentConfig.HttpCaptureApps.RemoveAll(n => string.Equals(n, process.ProcessName, StringComparison.OrdinalIgnoreCase));
                ProxyService.SyncCaptureTargets(Processes);
                App.MainWindow?.ShowToast("HTTP Inspector", $"Could not start capture proxy: {ex.Message}", "error");
            }
        }
        else
        {
            CurrentConfig.HttpCaptureApps.RemoveAll(n => string.Equals(n, process.ProcessName, StringComparison.OrdinalIgnoreCase));
            ProxyService.SyncCaptureTargets(Processes);

            // Auto-stop proxy & restore Windows system proxy when NO apps remain enabled!
            if (CurrentConfig.HttpCaptureApps.Count == 0 && ProxyService.IsRunning)
            {
                ProxyService.Stop();
            }
        }
        SaveConfig();
    }

    // ── Kill Process ──────────────────────────────────────────────────────────
    public (bool ok, string msg) KillProcess(ProcessNetworkInfo process)
    {
        if (process == null || process.IsPhantom) return (false, "Cannot kill phantom process.");
        try
        {
            var proc = System.Diagnostics.Process.GetProcessById(process.ProcessId);
            proc.Kill(entireProcessTree: false);
            return (true, $"Process '{process.ProcessName}' (PID {process.ProcessId}) terminated.");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to kill process: {ex.Message}");
        }
    }

    // ── Save / Reset ──────────────────────────────────────────────────────────
    public void SaveConfig() => ConfigService.Save(CurrentConfig);

    public void ResetAllData()
    {
        foreach (var p in Processes)
        {
            p.TotalDataUsed = 0; p.UploadSpeed = 0; p.DownloadSpeed = 0;
            foreach (var c in p.Connections) { c.TotalDataUsed = 0; c.UploadSpeed = 0; c.DownloadSpeed = 0; }
        }
        GlobalTotalDataUsed = 0; GlobalUploadSpeed = 0; GlobalDownloadSpeed = 0;
        // Also reset the ETW accumulator so speeds don't jump back on next tick
        _speedMonitor.ResetTotals();
    }

    // ── CSV Export ────────────────────────────────────────────────────────────
    public (bool ok, string path) ExportToCsv()
    {
        try
        {
            string dir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Desktop);
            string file = System.IO.Path.Combine(dir, $"WinNetControl_Export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            using var w = new System.IO.StreamWriter(file, false, System.Text.Encoding.UTF8);
            w.WriteLine("Process Name,PID,Type,Upload KB/s,Download KB/s,Total Data (bytes),Connections,Blocked,Block Inbound,Block Outbound");
            foreach (var p in Processes.OrderByDescending(x => x.TotalDataUsed))
            {
                w.WriteLine($"\"{p.ProcessName}\",{p.ProcessId},\"{p.AppType}\",{p.UploadSpeed:F2},{p.DownloadSpeed:F2},{p.TotalDataUsed},{p.ConnectionCount},{p.IsBlocked},{p.BlockInbound},{p.BlockOutbound}");
            }
            return (true, file);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // ── Windows network tools ─────────────────────────────────────────────────
    public void OpenWindowsFirewall()         => FirewallService.OpenWindowsFirewall();
    public void OpenNetworkConnections()      => FirewallService.OpenNetworkConnections();
    public void OpenNetworkSettings()         => FirewallService.OpenNetworkSettings();
    public void OpenNetworkTroubleshooter()   => FirewallService.OpenNetworkTroubleshooter();

    public (bool ok, string output) RunFlushDns()           => FirewallService.FlushDns();
    public (bool ok, string output) RunResetWinsock()       => FirewallService.ResetWinsock();
    public (bool ok, string output) RunResetTcpIp()         => FirewallService.ResetTcpIp();
    public (bool ok, string output) RunReleaseIp()          => FirewallService.ReleaseIp();
    public (bool ok, string output) RunRenewIp()            => FirewallService.RenewIp();
    public (bool ok, string output) RunFlushArpCache()      => FirewallService.FlushArpCache();
    public (bool ok, string output) RunResetFirewall()      => FirewallService.ResetFirewallDefaults();
    public void ClearAllWinNetControlRules()                 => FirewallService.DeleteAllWinNetControlRules();

    // ── Speed update handler ──────────────────────────────────────────────────
    private void OnSpeedUpdated(System.Collections.Generic.Dictionary<int, NetworkSpeedInfo> speedData,
                                System.Collections.Generic.Dictionary<string, NetworkSpeedInfo> connSpeedData)
    {
        _dispatcherQueue?.TryEnqueue(() =>
        {
            double totalUp = 0, totalDown = 0;
            double maxUp = 1, maxDown = 1;

            foreach (var process in Processes)
            {
                if (process.IsPhantom) continue;

                if (speedData.TryGetValue(process.ProcessId, out var speedInfo))
                {
                    // EMA smoothing to reduce jitter
                    double newUp   = EmaAlpha * speedInfo.UploadSpeedKBps   + (1 - EmaAlpha) * process.UploadSpeed;
                    double newDown = EmaAlpha * speedInfo.DownloadSpeedKBps + (1 - EmaAlpha) * process.DownloadSpeed;

                    process.UploadSpeed   = newUp;
                    process.DownloadSpeed = newDown;
                    process.TotalDataUsed = speedInfo.TotalUploadBytes + speedInfo.TotalDownloadBytes;
                    totalUp   += newUp;
                    totalDown += newDown;
                    if (newUp   > maxUp)   maxUp   = newUp;
                    if (newDown > maxDown) maxDown = newDown;

                    // Push sparkline sample (#13)
                    process.PushSpeedSample(newUp + newDown);

                    // Usage alert (#16) — warn at 500 MB even without a set limit
                    if (process.TotalDataUsed > 500L * 1024 * 1024 && !process.IsDataLimitExceeded
                        && !CurrentConfig.DataLimits.ContainsKey(process.ProcessName))
                    {
                        process.IsDataLimitExceeded = true;
                        ShowDataLimitToast(process.ProcessName, process.TotalDataUsed, 500L * 1024 * 1024);
                    }

                    // Check explicit data limit
                    if (CurrentConfig.DataLimits.TryGetValue(process.ProcessName, out long limit) &&
                        limit > 0 && process.TotalDataUsed > limit && !process.IsDataLimitExceeded)
                    {
                        process.IsDataLimitExceeded = true;
                        ShowDataLimitToast(process.ProcessName, process.TotalDataUsed, limit);
                    }

                    // Suspicious process detector (#26)
                    if (!process.IsSuspicious)
                    {
                        bool noPath   = string.IsNullOrEmpty(process.ProcessPath);
                        bool tempPath = process.ProcessPath?.Contains("\\Temp\\", StringComparison.OrdinalIgnoreCase) == true
                                     || process.ProcessPath?.Contains("\\AppData\\Local\\Temp\\", StringComparison.OrdinalIgnoreCase) == true;
                        bool randName = process.ProcessName.Length >= 8
                                     && System.Text.RegularExpressions.Regex.IsMatch(process.ProcessName, @"^[a-z0-9]{8,}$");
                        process.IsSuspicious = noPath || tempPath || randName;
                    }
                }
                else
                {
                    // SPARKLINE FIX: always push a 0-speed sample for processes not seen
                    // in this ETW window. Without this, idle processes skip ticks entirely
                    // and the 30-point ring buffer advances unevenly — making the graph
                    // look like it updates at an irregular rate.
                    process.UploadSpeed   = 0;
                    process.DownloadSpeed = 0;
                    process.PushSpeedSample(0);
                }


                bool freezeConnList = process.IsConnectionsPaused || process.IsConnectionsHovered;

                // Register ETW-observed connections (handles IPv4/IPv6, capped, skipped while frozen/hovered)
                if (!freezeConnList && process.Connections.Count < 120)
                {
                    foreach (var kvp in connSpeedData)
                    {
                        if (process.Connections.Count >= 120) break;
                        string[] parts = kvp.Key.Split('|');
                        if (parts.Length != 4) continue;
                        if (!int.TryParse(parts[0], out int pid) || pid != process.ProcessId) continue;

                        string protocol = parts[1];
                        int lColon = parts[2].LastIndexOf(':');
                        int rColon = parts[3].LastIndexOf(':');
                        if (lColon <= 0 || rColon <= 0) continue;

                        string localAddr  = parts[2][..lColon];
                        string remoteAddr = parts[3][..rColon];
                        if (!int.TryParse(parts[2][(lColon + 1)..], out int localPort))  continue;
                        if (!int.TryParse(parts[3][(rColon + 1)..], out int remotePort)) continue;

                        var ec = process.Connections.FirstOrDefault(c =>
                            c.Protocol == protocol && c.LocalAddress == localAddr && c.LocalPort == localPort &&
                            c.RemoteAddress == remoteAddr && c.RemotePort == remotePort);

                        if (ec == null)
                        {
                            var newConn = new ProcessConnection
                            {
                                ProcessId      = pid,
                                Protocol       = protocol,
                                LocalAddress   = localAddr,
                                LocalPort      = localPort,
                                RemoteAddress  = remoteAddr,
                                RemotePort     = remotePort,
                                State          = "Observed",
                                IsActive       = true,
                                DisconnectedAt = DateTime.MinValue,
                                LastActiveTime = DateTime.Now
                            };

                            if (CurrentConfig.BlockedConnections.Count > 0)
                            {
                                var rec = CurrentConfig.BlockedConnections.FirstOrDefault(r =>
                                    string.Equals(r.ProcessName, process.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(r.RemoteAddress, remoteAddr, StringComparison.OrdinalIgnoreCase) &&
                                    r.RemotePort == remotePort);
                                if (rec != null)
                                {
                                    newConn.IsBlocked     = true;
                                    newConn.BlockInbound  = rec.BlockInbound;
                                    newConn.BlockOutbound = rec.BlockOutbound;
                                }
                            }

                            process.Connections.Add(newConn);
                            if (newConn.IsInternetConnection) EnrichGeoIp(newConn);
                        }
                    }
                }

                // ── Per-connection speed (EMA smoothed) + age-out ────────────────
                // Track whether the sort order meaningfully changed this tick
                // so we can skip Move() calls on quiet ticks.
                int prevCount = process.Connections.Count;

                for (int i = process.Connections.Count - 1; i >= 0; i--)
                {
                    var conn    = process.Connections[i];
                    string cKey = $"{process.ProcessId}|{conn.Protocol}|{conn.LocalAddress}:{conn.LocalPort}|{conn.RemoteAddress}:{conn.RemotePort}";

                    if (connSpeedData.TryGetValue(cKey, out var cs) && (cs.UploadSpeedKBps > 0 || cs.DownloadSpeedKBps > 0))
                    {
                        // EMA smoothing per connection — same alpha as process-level smoothing
                        conn.UploadSpeed   = EmaAlpha * cs.UploadSpeedKBps   + (1 - EmaAlpha) * conn.UploadSpeed;
                        conn.DownloadSpeed = EmaAlpha * cs.DownloadSpeedKBps + (1 - EmaAlpha) * conn.DownloadSpeed;
                        conn.TotalDataUsed = cs.TotalUploadBytes + cs.TotalDownloadBytes;
                        conn.LastActiveTime = DateTime.Now;
                        conn.IsActive = true;
                        if (conn.State == "Inactive") conn.State = "Observed";
                    }
                    else
                    {
                        // Decay speed toward 0 with EMA rather than snapping to 0
                        // — prevents visible speed flash when packets arrive in bursts
                        conn.UploadSpeed   = conn.UploadSpeed   * (1 - EmaAlpha);
                        conn.DownloadSpeed = conn.DownloadSpeed * (1 - EmaAlpha);
                        // Snap to zero below noise floor
                        if (conn.UploadSpeed   < 0.5) conn.UploadSpeed   = 0;
                        if (conn.DownloadSpeed < 0.5) conn.DownloadSpeed = 0;
                    }

                    double ageSeconds = (DateTime.Now - conn.LastActiveTime).TotalSeconds;
                    if (!conn.IsPinned && !freezeConnList)
                    {
                        bool isExplicitlyDisconnected = conn.DisconnectedAt != DateTime.MinValue;

                        if (isExplicitlyDisconnected)
                        {
                            // Connection was explicitly removed from OS socket table.
                            // Keep it visible for the grace period, then remove.
                            double disconnectAge = (DateTime.Now - conn.DisconnectedAt).TotalSeconds;
                            if (disconnectAge >= 8.0)
                                process.Connections.RemoveAt(i);
                            // else: keep it; it's in the fade-out window (opacity=0.4 from IsActive=false)
                        }
                        else if (ageSeconds > 120)
                        {
                            // Fallback: connection never explicitly closed but went totally silent
                            // (e.g. UDP socket abandoned, or ETW missed the close event)
                            process.Connections.RemoveAt(i);
                        }
                        else if (ageSeconds > 5 && conn.IsActive)
                        {
                            // No ETW traffic for 5 s — mark visually inactive but keep in list
                            conn.IsActive = false;
                            if (conn.State == "Observed") conn.State = "Inactive";
                        }
                    }
                    // Only refresh countdown text on closing rows or every 4th tick (avoids UI event storms)
                    if (conn.DisconnectedAt != DateTime.MinValue || _speedSortTickCount % 4 == 0)
                        conn.RefreshLastActive();
                }

                // ── Calm, stable sorting ──
                // Never reorder while paused or hovered. Otherwise sort at most every ~20 s
                // using 5 KB/s speed buckets so tiny keep-alive/DNS bursts never shuffle rows.
                bool countChanged = process.Connections.Count != prevCount;
                bool periodicSort = (_speedSortTickCount % 13 == 0);
                if (countChanged)
                    process.RefreshConnectionStats();

                if (!freezeConnList && process.Connections.Count > 1 && (countChanged || periodicSort))
                {
                    var sorted = process.Connections
                        .OrderByDescending(c => c.IsPinned)
                        .ThenBy(c => c.DisconnectedAt != DateTime.MinValue)
                        .ThenByDescending(c => (long)((c.UploadSpeed + c.DownloadSpeed) / 5120.0))
                        .ThenByDescending(c => c.TotalDataUsed)
                        .ThenBy(c => c.IsInbound ? 1 : 0)
                        .ThenBy(c => c.IsLocalConnection ? 1 : 0)
                        .ToList();

                    bool sameOrder = sorted.Count == process.Connections.Count;
                    if (sameOrder)
                    {
                        for (int i = 0; i < sorted.Count; i++)
                        {
                            if (!ReferenceEquals(sorted[i], process.Connections[i])) { sameOrder = false; break; }
                        }
                    }

                    if (!sameOrder)
                    {
                        var cPos = new System.Collections.Generic.Dictionary<ProcessConnection, int>(
                            process.Connections.Count, System.Collections.Generic.ReferenceEqualityComparer.Instance);
                        for (int i = 0; i < process.Connections.Count; i++)
                            cPos[process.Connections[i]] = i;

                        for (int i = 0; i < sorted.Count; i++)
                        {
                            var item = sorted[i];
                            if (i < process.Connections.Count && ReferenceEquals(process.Connections[i], item))
                                continue;
                            if (cPos.TryGetValue(item, out int cur) && cur != i)
                            {
                                process.Connections.Move(cur, i);
                                int lo = Math.Min(cur, i), hi = Math.Max(cur, i);
                                for (int k = lo; k <= hi; k++)
                                    cPos[process.Connections[k]] = k;
                            }
                        }
                    }
                }

            }

            // Update speed ratios for all processes (mini speed bars)
            foreach (var p in Processes)
                p.SetMaxSpeeds(maxUp, maxDown);

            GlobalUploadSpeed   = totalUp;
            GlobalDownloadSpeed = totalDown;
            // Exclude phantoms from total data (they have no real traffic)
            long used = 0, sent = 0, recv = 0;
            foreach (var p in Processes)
            {
                if (p.IsPhantom) continue;
                used += p.TotalDataUsed;
                if (speedData.TryGetValue(p.ProcessId, out var si))
                {
                    sent += si.TotalUploadBytes;
                    recv += si.TotalDownloadBytes;
                }
            }
            GlobalTotalDataUsed = used;
            GlobalTotalSent     = sent;
            GlobalTotalReceived = recv;
            // Note: speed-based re-sort is handled by the throttle in OnConnectionsUpdated
        });
    }

    // ── VirusTotal ───────────────────────────────────────────────────────────────

    /// <summary>VirusTotal API key — read from AppConfig, editable in Settings.</summary>
    public string VtApiKey
    {
        get => CurrentConfig?.VirusTotalApiKey ?? string.Empty;
        set
        {
            if (CurrentConfig != null)
            {
                CurrentConfig.VirusTotalApiKey = value;
                OnPropertyChanged(nameof(VtApiKey));
            }
        }
    }

    /// <summary>
    /// VT cache TTL in days (Imp#11). Changing this updates the live service
    /// and persists to config so the next launch loads the user preference.
    /// </summary>
    public int VtCacheTtlDays
    {
        get => CurrentConfig?.VtCacheTtlDays ?? 30;
        set
        {
            int days = Math.Max(1, Math.Min(365, value));
            if (CurrentConfig != null)
            {
                CurrentConfig.VtCacheTtlDays = days;
                _vtService.CacheTtl = TimeSpan.FromDays(days);
                OnPropertyChanged(nameof(VtCacheTtlDays));
            }
        }
    }

    /// <summary>
    /// Wipes the in-memory and on-disk VT cache. All files will be re-scanned
    /// on the next VirusTotal check. Called from the Settings "Clear Cache" button.
    /// </summary>
    public void ClearVtCache() => _vtService.ClearCache();

    /// <summary>
    /// Kicks off a VirusTotal scan for the given process.
    /// - Cache hit  → instant result, no API call, no spinner.
    /// - Cache miss → shows Checking…, fires API, updates to real result.
    /// - Error/NotFound cache → forces a fresh API call so user can retry.
    /// </summary>
    public async System.Threading.Tasks.Task CheckVirusTotalAsync(Models.ProcessNetworkInfo process)
    {
        if (process == null || string.IsNullOrWhiteSpace(process.ProcessPath)) return;
        if (string.IsNullOrWhiteSpace(VtApiKey))
        {
            process.VtStatus = Core.VtStatus.Error;
            process.VtScore  = "No API key — add one in Settings";
            return;
        }

        // Fast-path: return cached result for clean/suspicious/malicious hits
        // (skip cache for Error/NotFound so the user can force a retry by clicking again)
        var cached = _vtService.TryGetCachedByPath(process.ProcessPath);
        if (cached != null &&
            cached.Status != Core.VtStatus.Error &&
            cached.Status != Core.VtStatus.NotFound)
        {
            process.VtStatus = cached.Status;
            process.VtScore  = cached.Message;
            return;
        }

        // FIX Bug#14: bail if an in-flight scan for the same file is already running.
        // Without this guard a rapid double-click would queue two concurrent API calls
        // for the same hash, wasting one of the 4 req/min quota slots.
        string filePath = process.ProcessPath;
        lock (_vtScanningPaths)
        {
            if (_vtScanningPaths.Contains(filePath)) return;
            _vtScanningPaths.Add(filePath);
        }

        // Show checking state synchronously (already on UI thread via async void caller)
        process.VtStatus = Core.VtStatus.Checking;
        process.VtScore  = string.Empty;

        VtResult result;
        try
        {
            result = await _vtService.CheckFileAsync(filePath, VtApiKey);
        }
        catch (Exception ex)
        {
            result = new VtResult { Status = Core.VtStatus.Error, Message = $"Unexpected: {ex.Message}" };
        }
        finally
        {
            // Always release the scan lock so the user can retry later
            lock (_vtScanningPaths) _vtScanningPaths.Remove(filePath);
        }

        // Friendly score labels for non-numeric statuses
        string displayScore = result.Status switch
        {
            Core.VtStatus.NotFound => "Not in DB",
            Core.VtStatus.Error    => result.Message switch
            {
                var m when m.Contains("Rate limit") => "Quota exceeded",
                var m when m.Contains("Invalid API") => "Bad API key",
                var m when m.Contains("Network")    => "Network error",
                _                                   => result.Message
            },
            _ => result.Message
        };

        _dispatcherQueue?.TryEnqueue(() =>
        {
            process.VtStatus = result.Status;
            process.VtScore  = displayScore;

            // UX#12: push to alerts center for malicious/suspicious findings
            if (result.Status == Core.VtStatus.Malicious)
                App.MainWindow?.AddAlert(
                    "⚠ Malware Detected",
                    $"{process.ProcessName} — {displayScore}",
                    "\uE814", "#EF4444");
            else if (result.Status == Core.VtStatus.Suspicious)
                App.MainWindow?.AddAlert(
                    "Suspicious File",
                    $"{process.ProcessName} flagged as suspicious by VirusTotal.",
                    "\uE7BA", "#F59E0B");
        });
    }

    private static void ShowDataLimitToast(string processName, long usedBytes, long limitBytes)
    {
        double usedMB = usedBytes / (1024.0 * 1024);
        double limitMB = limitBytes / (1024.0 * 1024);
        System.Diagnostics.Debug.WriteLine($"[DataLimit] {processName}: {usedMB:F0} MB / {limitMB:F0} MB");

        var mainWindow = App.MainWindow as MainWindow;
        if (mainWindow != null)
        {
            mainWindow.DispatcherQueue.TryEnqueue(() =>
                mainWindow.AddAlert("Data Limit Reached", $"{processName} has used {usedMB:F0} MB (limit: {limitMB:F0} MB)", "\uE7BA", "#EF4444", processName)
            );
        }
    }

    // ── New-app alert toast (#30) ─────────────────────────────────────────────
    private static readonly System.Collections.Generic.HashSet<string> _toastedApps = new();
    private static void ShowNewAppToast(string processName, string path)
    {
        // Only alert once per app per session
        if (!_toastedApps.Add(processName)) return;
        
        System.Diagnostics.Debug.WriteLine($"[NewApp] Detected: {processName}");
        var mainWindow = App.MainWindow as MainWindow;
        if (mainWindow != null)
        {
            mainWindow.DispatcherQueue.TryEnqueue(() =>
                mainWindow.AddAlert("New Network App", $"{processName} is accessing the network for the first time", "\uE7EF", "#0078D4", processName)
            );
        }
    }

    private void RunFirewallTask(Action action)
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { action(); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Firewall] operation failed: {ex.Message}");
                _dispatcherQueue?.TryEnqueue(() => 
                    (App.MainWindow as MainWindow)?.AddAlert("Firewall Error", ex.Message, "\uE7BA", "#EF4444"));
            }
        }, AppToken);
    }

    // ── Geo-IP enrichment (#18) ───────────────────────────────────────────────
    private void EnrichGeoIp(WinNetControl.Models.ProcessConnection conn)
    {
        // Only enrich routable public internet IPs (skip loopback, LAN, listening sockets)
        if (!conn.IsInternetConnection) return;
        string ip = conn.RemoteAddress;
        if (string.IsNullOrEmpty(ip)) return;

        // Synchronous fast-path from cache
        string cached = WinNetControl.Core.GeoIpService.GetCountryLabel(ip);
        if (!string.IsNullOrEmpty(cached)) { conn.GeoCountry = cached; return; }

        // Async fetch → marshal to UI thread
        System.Threading.Tasks.Task.Run(async () =>
        {
            string label = await WinNetControl.Core.GeoIpService.GetCountryLabelAsync(ip);
            if (!string.IsNullOrEmpty(label))
                _dispatcherQueue?.TryEnqueue(() => conn.GeoCountry = label);
        }, AppToken);
    }

    // Imp#24: cancel background work and release resources on app exit
    public void Dispose()
    {
        try
        {
            _speedMonitor.OnSpeedUpdated -= OnSpeedUpdated;
            _networkMonitor.OnConnectionsUpdated -= OnConnectionsUpdated;
        }
        catch { /* handlers may already be detached */ }

        _appCts.Cancel();
        _appCts.Dispose();
    }
}
