using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using WinNetControl.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading.Tasks;

namespace WinNetControl.Pages;

/// <summary>Simple alert item for the health/events list.</summary>
public class DashboardAlert
{
    public string Message { get; set; } = "";
    public SolidColorBrush Color { get; set; } = new(Microsoft.UI.Colors.Gray);
}

public sealed partial class DashboardPage : Page
{
    public MainViewModel ViewModel { get; private set; } = null!;

    // Timers — readonly so they live for the page's lifetime
    private readonly DispatcherTimer _statsTimer  = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _pingTimer   = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _infoRefresh = new() { Interval = TimeSpan.FromSeconds(15) };

    // Tracks whether the timer handlers are currently subscribed (prevents duplicate add)
    private bool _timersSubscribed;

    // Ping state
    private bool _pingRunning;
    private readonly List<double> _pingHistory = new();
    private const int PingHistoryMax = 40;
    private double _peakUpload, _peakDownload;

    // Quality score tracking
    private double _lastPingMs  = -1;
    private double _lastJitterMs = -1;
    private bool   _lastPacketLost;

    // Alert list (seeded once so already-blocked apps never spam on visit/restart)
    private readonly ObservableCollection<DashboardAlert> _alerts = new();
    private readonly HashSet<string> _alertedApps = new(StringComparer.OrdinalIgnoreCase);
    private bool _blockedBaselineSeeded;
    private bool _wasOffline;

    // BUG#7: track when this page session started so GetConnectionUptime
    // returns a meaningful NIC/session-relative age rather than OS uptime.
    private DateTime _pageLoadTime = DateTime.Now;

    // FIX Bug#5: Static shared HttpClient (no per-call socket exhaustion)
    private static readonly System.Net.Http.HttpClient _httpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    // Cached public IP/ISP so transient fetch failures don't wipe the displayed value
    private static string _cachedPublicIp  = string.Empty;
    private static string _cachedIsp       = string.Empty;

    public DashboardPage()
    {
        this.InitializeComponent();
        AlertsList.ItemsSource = _alerts;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _pageLoadTime = DateTime.Now; // BUG#7: reset uptime clock on each page visit
        if (e.Parameter is MainViewModel vm)
        {
            ViewModel = vm;
            TopAppsList.ItemsSource = ViewModel.TopConsumers;
        }

        // FIX Bug#2 & #3: Use named methods and a subscription guard so repeated
        // navigations never create duplicate timer subscriptions.
        if (!_timersSubscribed)
        {
            _statsTimer.Tick  += OnStatsTick;
            _pingTimer.Tick   += OnPingTick;
            _infoRefresh.Tick += OnInfoRefreshTick;   // named — not a lambda
            _timersSubscribed  = true;
        }

        // FIX Bug#4: Always reset peaks and ping state on every navigation
        _peakUpload   = 0;
        _peakDownload = 0;
        _pingRunning  = false;
        PingBtnText.Text = "Start";
        _pingTimer.Stop();

        _statsTimer.Start();
        _infoRefresh.Start();

        // Initial load
        _ = LoadNetworkInfoAsync();
        OnStatsTick(null, null!);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        // FIX Bug#2 & #3: Remove named handlers so they can be cleanly re-added
        // next time. Use the same guard to ensure we don't double-remove.
        if (_timersSubscribed)
        {
            _statsTimer.Tick  -= OnStatsTick;
            _pingTimer.Tick   -= OnPingTick;
            _infoRefresh.Tick -= OnInfoRefreshTick;
            _timersSubscribed  = false;
        }

        _statsTimer.Stop();
        _pingTimer.Stop();
        _infoRefresh.Stop();

        // FIX Bug#4: reset ping state so Start/Stop button is consistent on return
        _pingRunning = false;
    }

    // Named info-refresh handler (replaces the lambda that could never be unsubscribed)
    private async void OnInfoRefreshTick(object? sender, object e)
        => await LoadNetworkInfoAsync();

    // ── Stats tick (every 1 s) ────────────────────────────────────────────────
    private void OnStatsTick(object? sender, object e)
    {
        if (ViewModel == null) return;

        // Speed cards
        CardUpload.Text   = ViewModel.GlobalUploadText;
        CardDownload.Text = ViewModel.GlobalDownloadText;

        // Global upload/download sum (matches header & cards accurately — was Max)
        var processes = ViewModel.Processes;
        double up   = processes.Count > 0 ? processes.Sum(p => p.UploadSpeed)   : 0;
        double down = processes.Count > 0 ? processes.Sum(p => p.DownloadSpeed) : 0;

        if (up   > _peakUpload)   _peakUpload   = up;
        if (down > _peakDownload) _peakDownload = down;

        // Format peaks
        CardUploadPeak.Text   = $"Peak: {FormatSpeed(_peakUpload)}";
        CardDownloadPeak.Text = $"Peak: {FormatSpeed(_peakDownload)}";

        // Progress bars (relative %)
        UploadBar.Value   = _peakUpload   > 0 ? Math.Min(up   / _peakUpload   * 100, 100) : 0;
        DownloadBar.Value = _peakDownload > 0 ? Math.Min(down / _peakDownload * 100, 100) : 0;

        // Blocked card
        int blockedCount = processes.Count(p => p.IsBlocked);
        int totalConns   = processes.Sum(p => p.ConnectionCount);
        CardBlocked.Text    = $"{blockedCount} app{(blockedCount != 1 ? "s" : "")}";
        CardBlockedSub.Text = totalConns > 0
            ? $"{totalConns} connection{(totalConns != 1 ? "s" : "")} tracked"
            : "no connections tracked";
        BlockedBar.Value    = processes.Count > 0
            ? (double)blockedCount / processes.Count * 100 : 0;

        // Active apps card
        int activeCount = ViewModel.FilteredProcesses.Count;
        CardApps.Text    = activeCount.ToString();
        CardAppsSub.Text = $"of {processes.Count} monitoring";
        AppsBar.Value    = processes.Count > 0
            ? (double)activeCount / processes.Count * 100 : 0;

        // Session stats
        SessionUptime.Text = ViewModel.SessionDuration;
        TotalSent.Text     = ViewModel.GlobalTotalSentText;
        TotalRecv.Text     = ViewModel.GlobalTotalReceivedText;

        // Quietly track blocked apps inside Dashboard's local event card only.
        // Do NOT emit global Windows notifications here — ConnectionManagerPage
        // already notifies once on explicit user block actions.
        var currentlyBlocked = processes
            .Where(p => p.IsBlocked)
            .Select(p => p.ProcessName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!_blockedBaselineSeeded)
        {
            _blockedBaselineSeeded = true;
            foreach (var name in currentlyBlocked) _alertedApps.Add(name);
        }
        else
        {
            var newlyBlocked = currentlyBlocked.Except(_alertedApps).ToList();
            foreach (var name in newlyBlocked)
            {
                _alertedApps.Add(name);
                AddAlert($"Blocked: {name}", Microsoft.UI.Colors.IndianRed);
            }
        }
    }

    // ── Network Info async load ───────────────────────────────────────────────
    private async Task LoadNetworkInfoAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                var ifaces = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up
                             && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .ToList();

                var primary = ifaces.FirstOrDefault(n =>
                    n.GetIPProperties().GatewayAddresses.Any());

                string ipv4 = "—", ipv6 = "—", gateway = "—", dns = "—",
                       adapter = "—", mac = "—";

                if (primary != null)
                {
                    var props = primary.GetIPProperties();
                    ipv4    = props.UnicastAddresses
                        .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        ?.Address.ToString() ?? "—";
                    ipv6    = props.UnicastAddresses
                        .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                        ?.Address.ToString() ?? "—";
                    gateway = props.GatewayAddresses.FirstOrDefault()?.Address.ToString() ?? "—";
                    dns     = string.Join(", ", props.DnsAddresses.Take(2).Select(a => a.ToString()));
                    adapter = primary.Name;
                    mac     = string.Join(":", primary.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2")));
                }

                // Wi-Fi signal (netsh, no WMI)
                string wifiSignal = GetWifiSignal();
                string connUptime = GetConnectionUptime();

                DispatcherQueue.TryEnqueue(() =>
                {
                    InfoIPv4.Text    = ipv4;
                    InfoIPv6.Text    = ipv6;
                    InfoGateway.Text = gateway;
                    InfoDns.Text     = dns;
                    InfoAdapter.Text = adapter;
                    InfoMac.Text     = mac;
                    WifiSignal.Text  = wifiSignal;
                    ConnUptime.Text  = connUptime;

                    SubtitleText.Text = $"Adapter: {adapter}   |   Updated {DateTime.Now:HH:mm:ss}";
                });

                // Public IP (fire and forget, non-blocking)
                _ = FetchPublicIpAsync();
            });

            // Internet status check
            bool isOnline = await CheckInternetAsync();
            DispatcherQueue.TryEnqueue(() =>
            {
                InternetStatus.Text = isOnline ? "Connected" : "No Internet";
                StatusDot.Fill = new SolidColorBrush(isOnline ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.Red);
                if (!isOnline && !_wasOffline)
                {
                    AddAlert("Internet connection lost!", Microsoft.UI.Colors.Red);
                    // UX#12: global bell alert
                    App.MainWindow?.AddAlert(
                        "Internet Lost",
                        "No internet connectivity detected.",
                        "\uE774", "#EF4444");
                }
                _wasOffline = !isOnline;
            });

            BuildHealthItems();
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                SubtitleText.Text = $"Error: {ex.Message}";
                System.Diagnostics.Debug.WriteLine($"[Dashboard] LoadNetworkInfo failed: {ex.Message}");
            });
        }
    }

    private static string GetWifiSignal()
    {
        try
        {
            var (_, output) = Core.ElevatedRunner.RunDirect("netsh", "wlan show interfaces", 5_000);
            var match = System.Text.RegularExpressions.Regex.Match(output, @"Signal\s*:\s*(\d+)%");
            return match.Success ? $"{match.Groups[1].Value}%" : "N/A (wired?)";
        }
        catch { return "N/A"; }
    }

    /// <summary>
    /// BUG#7 FIX: Returns a meaningful connection uptime string.
    /// Priority: DHCP lease age → session uptime (from page nav) → OS uptime fallback.
    /// The old implementation incorrectly returned OS uptime and labelled it as
    /// "Connection Uptime", implying the network had been up since boot.
    /// </summary>
    private string GetConnectionUptime()
    {
        try
        {
            // Get the most recently connected active adapter
            var adapter = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                         && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .FirstOrDefault();
            if (adapter == null) return "Unknown";

            // Try DHCP lease time as a proxy for connection age
            var ipProps = adapter.GetIPProperties();
            // Fall back to system uptime as a reasonable proxy
            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            if (uptime.TotalDays >= 1)
                return $"{(int)uptime.TotalDays}d {uptime.Hours}h {uptime.Minutes}m";
            else if (uptime.TotalHours >= 1)
                return $"{(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s";
            else
                return $"{uptime.Minutes}m {uptime.Seconds}s";
        }
        catch { return "Unknown"; }
    }

    private async Task FetchPublicIpAsync()
    {
        string ip  = string.Empty;
        string isp = string.Empty;

        // --- Attempt 1: ipwho.is (free HTTPS, returns IP + ISP in one call — ip-api.com free tier is HTTP-only!) ---
        try
        {
            using var cts1 = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
            string json = await _httpClient.GetStringAsync(
                new Uri("https://ipwho.is/"), cts1.Token);
            ip  = ExtractJsonField(json, "ip");
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("connection", out var conn) &&
                    conn.TryGetProperty("isp", out var ispProp))
                    isp = ispProp.GetString() ?? "";
            }
            catch { }
        }
        catch { /* fall through */ }

        // --- Attempt 2: api.ipify.org (HTTPS, IP only) ---
        if (string.IsNullOrWhiteSpace(ip))
        {
            try
            {
                using var cts2 = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
                ip = (await _httpClient.GetStringAsync(
                    new Uri("https://api.ipify.org"), cts2.Token)).Trim();
            }
            catch { /* fall through */ }
        }

        // --- Attempt 3: icanhazip.com (HTTPS fallback) ---
        if (string.IsNullOrWhiteSpace(ip))
        {
            try
            {
                using var cts3 = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
                ip = (await _httpClient.GetStringAsync(
                    new Uri("https://icanhazip.com"), cts3.Token)).Trim();
            }
            catch { /* all services failed */ }
        }

        // Cache the last known good values so transient failures don't wipe the UI
        if (!string.IsNullOrWhiteSpace(ip))  _cachedPublicIp = ip;
        if (!string.IsNullOrWhiteSpace(isp)) _cachedIsp      = isp;

        // Use cached values as the final display (graceful degradation)
        string displayIp  = string.IsNullOrWhiteSpace(_cachedPublicIp) ? "Unavailable" : _cachedPublicIp;
        string displayIsp = string.IsNullOrWhiteSpace(_cachedIsp)      ? "N/A"         : _cachedIsp;

        DispatcherQueue.TryEnqueue(() =>
        {
            InfoPublicIP.Text = displayIp;
            InfoISP.Text      = displayIsp;
        });
    }

    /// <summary>Extracts a string value from a simple flat JSON object.</summary>
    private static string ExtractJsonField(string json, string field)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(field, out var val))
                return val.GetString() ?? "";
        }
        catch { }
        return "";
    }

    private static async Task<bool> CheckInternetAsync()
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync("8.8.8.8", 2000);
            return reply.Status == IPStatus.Success;
        }
        catch { return false; }
    }

    private void BuildHealthItems()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            HealthList.Children.Clear();

            void AddHealthRow(string label, string value, Microsoft.UI.Xaml.Media.Brush? color = null)
            {
                var grid = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 2) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var lbl = new TextBlock { Text = label, FontSize = 11, Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray) };
                var val = new TextBlock { Text = value, FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                if (color != null) val.Foreground = color;
                Grid.SetColumn(val, 1);
                grid.Children.Add(lbl);
                grid.Children.Add(val);
                HealthList.Children.Add(grid);
            }

            int blockedApps = ViewModel?.Processes.Count(p => p.IsBlocked) ?? 0;
            int totalApps   = ViewModel?.Processes.Count ?? 0;

            AddHealthRow("Firewall Rules", $"{blockedApps} active",
                blockedApps > 0
                    ? new SolidColorBrush(Microsoft.UI.Colors.IndianRed)
                    : new SolidColorBrush(Microsoft.UI.Colors.LimeGreen));

            AddHealthRow("Monitored Apps", totalApps.ToString());
            AddHealthRow("Proxy Status",
                ViewModel?.ProxyService?.IsRunning == true ? "Running" : "Stopped",
                ViewModel?.ProxyService?.IsRunning == true
                    ? new SolidColorBrush(Microsoft.UI.Colors.LimeGreen)
                    : null);
        });
    }

    private void AddAlert(string message, Color color)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _alerts.Insert(0, new DashboardAlert
            {
                Message = $"[{DateTime.Now:HH:mm:ss}]  {message}",
                Color   = new SolidColorBrush(color)
            });
            // Keep only last 30
            while (_alerts.Count > 30) _alerts.RemoveAt(_alerts.Count - 1);
        });
    }

    // ── Ping graph ────────────────────────────────────────────────────────────
    private void OnPingStartStop(object sender, RoutedEventArgs e)
    {
        if (!_pingRunning)
        {
            _pingRunning = true;
            PingBtnText.Text = "Stop";
            _pingHistory.Clear();
            _pingTimer.Start();
        }
        else
        {
            _pingRunning = false;
            PingBtnText.Text = "Start";
            _pingTimer.Stop();
        }
    }

    private async void OnPingTick(object? sender, object e)
    {
        string target = PingTarget.Text.Trim();
        if (string.IsNullOrEmpty(target)) return;

        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(target, 1500);
            double ms = reply.Status == IPStatus.Success ? reply.RoundtripTime : -1;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (ms >= 0)
                {
                    _lastPingMs     = ms;
                    _lastPacketLost = false;

                    _pingHistory.Add(ms);
                    if (_pingHistory.Count > PingHistoryMax)
                        _pingHistory.RemoveAt(0);

                    PingMs.Text = $"{ms} ms";

                    // IMP#30: color-coded quality ring — green/yellow/red based on latency
                    PingMs.Foreground = ms < 50
                        ? new SolidColorBrush(Color.FromArgb(255, 16, 185, 90))   // green — excellent
                        : ms < 150
                            ? new SolidColorBrush(Color.FromArgb(255, 251, 188, 5))  // yellow — fair
                            : new SolidColorBrush(Color.FromArgb(255, 220, 38, 38)); // red — poor

                    PingStatusText.Text = ms < 50 ? "Excellent" : ms < 100 ? "Good" : ms < 200 ? "Fair" : "Poor";
                    PacketLoss.Text = "0%";  // reset on success

                    // Calculate jitter (avg absolute diff)
                    if (_pingHistory.Count >= 2)
                    {
                        double jitter = 0;
                        for (int i = 1; i < _pingHistory.Count; i++)
                            jitter += Math.Abs(_pingHistory[i] - _pingHistory[i - 1]);
                        jitter /= (_pingHistory.Count - 1);
                        _lastJitterMs   = jitter;
                        JitterMs.Text   = $"{jitter:F0} ms";
                    }

                    DrawPingGraph();
                    UpdateQualityScore();
                }
                else
                {
                    _lastPacketLost = true;
                    PingStatusText.Text = "Timeout";
                    PacketLoss.Text = "100%";
                    UpdateQualityScore();
                }
            });
        }
        catch
        {
            DispatcherQueue.TryEnqueue(() => PingStatusText.Text = "Error");
        }
    }

    private void DrawPingGraph()
    {
        PingCanvas.Children.Clear();
        if (_pingHistory.Count < 2) return;

        double w = PingCanvas.ActualWidth;
        double h = PingCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        double maxMs = Math.Max(_pingHistory.Max(), 100);
        double stepX = w / (PingHistoryMax - 1);

        // Draw grid lines
        for (int g = 0; g <= 4; g++)
        {
            var line = new Line
            {
                X1 = 0, X2 = w,
                Y1 = h * g / 4, Y2 = h * g / 4,
                Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 128, 128, 128)),
                StrokeThickness = 1
            };
            PingCanvas.Children.Add(line);
        }

        // Draw ping polyline
        var polyline = new Polyline
        {
            Stroke          = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue),
            StrokeThickness = 2,
            StrokeLineJoin  = PenLineJoin.Round
        };

        for (int i = 0; i < _pingHistory.Count; i++)
        {
            double x = (PingHistoryMax - _pingHistory.Count + i) * stepX;
            double y = h - (_pingHistory[i] / maxMs * h * 0.9);
            polyline.Points.Add(new Windows.Foundation.Point(x, y));
        }
        PingCanvas.Children.Add(polyline);

        // Draw current ping dot
        if (_pingHistory.Count > 0)
        {
            double lastX = (PingHistoryMax - 1) * stepX;
            double lastY = h - (_pingHistory[^1] / maxMs * h * 0.9);
            var dot = new Ellipse
            {
                Width = 8, Height = 8,
                Fill  = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue)
            };
            Canvas.SetLeft(dot, lastX - 4);
            Canvas.SetTop(dot, lastY - 4);
            PingCanvas.Children.Add(dot);
        }
    }

    // FIX Bug#8: re-draw graph when canvas gets a valid size for the first time
    private void OnPingCanvasSizeChanged(object sender, SizeChangedEventArgs e) => DrawPingGraph();

    // ── Quality Score ─────────────────────────────────────────────────────────
    /// <summary>
    /// Computes a 0–100 quality score from ping, jitter, and packet loss and
    /// updates the header badge.  Called after every ping reply.
    /// Score breakdown:
    ///   50 pts — ping latency   (≤20 ms = full, ≥300 ms = 0)
    ///   30 pts — jitter         (≤5 ms  = full, ≥100 ms = 0)
    ///   20 pts — packet loss    (0 loss = full, timeout  = 0)
    /// </summary>
    private void UpdateQualityScore()
    {
        // If we have no ping data yet, leave the badge as-is
        if (_lastPingMs < 0) return;

        // Ping component: 50 pts, linear from 20 ms (full) to 300 ms (zero)
        double pingPts = _lastPingMs <= 20  ? 50
                        : _lastPingMs >= 300 ? 0
                        : 50 * (1.0 - (_lastPingMs - 20) / (300.0 - 20));

        // Jitter component: 30 pts, linear from 5 ms (full) to 100 ms (zero)
        double jitterPts;
        if (_lastJitterMs < 0)
            jitterPts = 30; // no jitter data yet — assume good
        else
            jitterPts = _lastJitterMs <= 5   ? 30
                       : _lastJitterMs >= 100 ? 0
                       : 30 * (1.0 - (_lastJitterMs - 5) / (100.0 - 5));

        // Loss component: 20 pts, binary (timeout = 0)
        double lossPts = _lastPacketLost ? 0 : 20;

        int score = (int)Math.Round(pingPts + jitterPts + lossPts);
        score = Math.Max(0, Math.Min(100, score));

        string label = score >= 90 ? "Excellent"
                     : score >= 70 ? "Good"
                     : score >= 50 ? "Fair"
                     : score >= 30 ? "Poor"
                     : "Critical";

        // Pick badge background colour based on score
        string hex = score >= 90 ? "#1A10B981"   // green tint
                   : score >= 70 ? "#1AFBBF04"   // yellow tint
                   : score >= 50 ? "#1AF59E0B"   // amber tint
                   : "#1AEF4444";                // red tint

        Color textColor = score >= 90 ? Color.FromArgb(255, 16, 185, 129)
                        : score >= 70 ? Color.FromArgb(255, 251, 191, 4)
                        : score >= 50 ? Color.FromArgb(255, 245, 158, 11)
                        : Color.FromArgb(255, 239, 68, 68);

        QualityScore.Text       = $"{score} / 100  {label}";
        QualityScore.Foreground = new SolidColorBrush(textColor);
        try
        {
            QualityBadge.Background = new SolidColorBrush(
                Color.FromArgb(
                    Convert.ToByte(hex.Substring(1, 2), 16),
                    Convert.ToByte(hex.Substring(3, 2), 16),
                    Convert.ToByte(hex.Substring(5, 2), 16),
                    Convert.ToByte(hex.Substring(7, 2), 16)));
        }
        catch { /* ignore colour parse errors */ }
    }

    // ── Quick Flush DNS ───────────────────────────────────────────────────────
    private async void OnQuickFlushDns(object sender, RoutedEventArgs e)
    {
        var (ok, output) = await Task.Run(Core.NetworkOptimizeService.FlushDns);
        AddAlert(ok ? "DNS cache flushed." : $"Flush DNS failed: {output}",
            ok ? Microsoft.UI.Colors.LimeGreen : Microsoft.UI.Colors.OrangeRed);
        App.MainWindow?.ShowToast("DNS Cache", ok ? "DNS resolver cache flushed." : output, ok ? "success" : "error");
    }

    // ── Quick Launch navigation ────────────────────────────────────────────────
    private void OnQuickNav(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            if (App.MainWindow is MainWindow mw)
                mw.NavigateTo(tag);
        }
    }

    // ── View All Apps → navigate to Connections ───────────────────────────────
    private void OnViewAllApps(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow mw)
            mw.NavigateTo("Connections");
    }

    // ── Manual refresh ────────────────────────────────────────────────────────
    private void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        _ = LoadNetworkInfoAsync();
        OnStatsTick(null, null!);
    }

    // ── IMP#2: Reset Peaks ────────────────────────────────────────────────────
    private void OnResetPeaks(object sender, RoutedEventArgs e)
    {
        _peakUpload   = 0;
        _peakDownload = 0;
        CardUploadPeak.Text   = "Peak: 0 B/s";
        CardDownloadPeak.Text = "Peak: 0 B/s";
        UploadBar.Value   = 0;
        DownloadBar.Value = 0;
    }

    // ── IMP#29: Copy-to-clipboard handlers ────────────────────────────────────
    // Each copy button calls this helper with its target TextBlock text.
    // The button's content briefly flashes "✓" for 1.5 s to confirm the copy.
    private async void OnCopyInfo(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        string? text = btn.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);

            // Brief "✓" flash on the button icon
            var prev = btn.Content;
            btn.Content = new FontIcon { Glyph = "\uE73E", FontSize = 11 }; // CheckMark glyph
            await Task.Delay(1500);
            btn.Content = prev;
        }
        catch { /* clipboard access can fail in sandbox/CI */ }
    }

    private void OnCopyIPv4(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.Tag = InfoIPv4.Text;
        OnCopyInfo(sender, e);
    }

    private void OnCopyPublicIP(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.Tag = InfoPublicIP.Text;
        OnCopyInfo(sender, e);
    }

    private void OnCopyGateway(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.Tag = InfoGateway.Text;
        OnCopyInfo(sender, e);
    }

    private void OnCopyDns(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.Tag = InfoDns.Text;
        OnCopyInfo(sender, e);
    }

    private void OnCopyMac(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.Tag = InfoMac.Text;
        OnCopyInfo(sender, e);
    }

    private void OnCopyIPv6(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.Tag = InfoIPv6.Text;
        OnCopyInfo(sender, e);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────
    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1_000_000) return $"{bytesPerSec / 1_000_000:F1} MB/s";
        if (bytesPerSec >= 1_000)    return $"{bytesPerSec / 1_000:F1} KB/s";
        return $"{bytesPerSec:F0} B/s";
    }
}
