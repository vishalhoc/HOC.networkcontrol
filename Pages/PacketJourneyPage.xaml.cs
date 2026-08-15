using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using WinNetControl.Core;
using WinNetControl.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI;

namespace WinNetControl.Pages;

// ── Hop segment classification ─────────────────────────────────────────────

public enum HopSegment { Local, ISP, Backbone, International, Destination, Unknown }

public class HopRow
{
    public int         HopNum    { get; set; }
    public string      IpAddress { get; set; } = "";
    public string      Hostname  { get; set; } = "";
    public string      GeoLabel  { get; set; } = "";
    public string      Rtt1      { get; set; } = "*";
    public string      Rtt2      { get; set; } = "*";
    public string      Rtt3      { get; set; } = "*";
    public double      AvgMs     { get; set; } = -1;
    public HopSegment  SegmentEnum { get; set; } = HopSegment.Unknown;

    public string AvgLatency => AvgMs < 0 ? "  *" : $"{AvgMs:F0} ms";

    public string Segment => SegmentEnum switch
    {
        HopSegment.Local         => "LAN",
        HopSegment.ISP           => "ISP",
        HopSegment.Backbone      => "Backbone",
        HopSegment.International => "Intl",
        HopSegment.Destination   => "Dest",
        _                        => "?"
    };

    public SolidColorBrush SegmentBrush => SegmentEnum switch
    {
        HopSegment.Local         => new SolidColorBrush(Color.FromArgb(255, 16, 124, 16)),
        HopSegment.ISP           => new SolidColorBrush(Color.FromArgb(255, 0, 120, 212)),
        HopSegment.Backbone      => new SolidColorBrush(Color.FromArgb(255, 118, 66, 255)),
        HopSegment.International => new SolidColorBrush(Color.FromArgb(255, 240, 120, 0)),
        HopSegment.Destination   => new SolidColorBrush(Color.FromArgb(255, 200, 40, 40)),
        _                        => new SolidColorBrush(Color.FromArgb(255, 100, 100, 100))
    };

    public SolidColorBrush LatencyBrush => AvgMs < 0
        ? new SolidColorBrush(Color.FromArgb(255, 128, 128, 128))
        : AvgMs < 30   ? new SolidColorBrush(Color.FromArgb(255, 16, 124, 16))
        : AvgMs < 100  ? new SolidColorBrush(Color.FromArgb(255, 0, 120, 212))
        : AvgMs < 300  ? new SolidColorBrush(Color.FromArgb(255, 251, 188, 5))
                       : new SolidColorBrush(Color.FromArgb(255, 224, 32, 32));

    public SolidColorBrush HopNumBrush => SegmentBrush;

    // Node color for canvas
    public Color NodeColor => SegmentEnum switch
    {
        HopSegment.Local         => Color.FromArgb(255, 16, 124, 16),
        HopSegment.ISP           => Color.FromArgb(255, 0, 120, 212),
        HopSegment.Backbone      => Color.FromArgb(255, 118, 66, 255),
        HopSegment.International => Color.FromArgb(255, 240, 120, 0),
        HopSegment.Destination   => Color.FromArgb(255, 200, 40, 40),
        _                        => Color.FromArgb(255, 130, 130, 130)
    };
}

public sealed partial class PacketJourneyPage : Page
{
    private readonly ObservableCollection<HopRow> _hops = new();
    private CancellationTokenSource? _cts;
    private string _traceTarget = "";

    // Layout constants for the path canvas
    private const double NodeR     = 22;   // node circle radius
    private const double CenterY   = 105;  // vertical center of canvas
    private const double HopSpanX  = 130;  // horizontal spacing between nodes
    private const double CanvasPad = 30;   // left/right padding
    private const double CanvasH   = 210;

    public PacketJourneyPage()
    {
        this.InitializeComponent();
        HopList.ItemsSource = _hops;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _cts?.Cancel();
    }

    public MainViewModel? ViewModel { get; private set; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MainViewModel vm) ViewModel = vm;

        if (ViewModel != null && !string.IsNullOrWhiteSpace(ViewModel.TargetPacketJourneyIp))
        {
            TargetBox.Text = ViewModel.TargetPacketJourneyIp;
            ViewModel.TargetPacketJourneyIp = "";
            OnTrace(this, new RoutedEventArgs());
        }
    }

    private void OnTargetBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) OnTrace(sender, e);
    }

    private void OnTrace(object sender, RoutedEventArgs e)
    {
        string host = TargetBox.Text.Trim();
        if (string.IsNullOrEmpty(host)) { TraceStatus.Text = "Enter a host or IP."; return; }
        _traceTarget = host;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _ = RunTraceAsync(host, _cts.Token);
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        TraceStatus.Text = "Cancelled.";
        TraceProgress.Visibility = Visibility.Collapsed;
    }

    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Network Map / Traceroute: {TargetBox.Text}  — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"{"Hop",-4} {"IP",-16} {"Segment",-12} {"Hostname",-32} {"Geo",-16} {"Avg RTT",8}");
        foreach (var h in _hops)
            sb.AppendLine($"{h.HopNum,-4} {h.IpAddress,-16} {h.Segment,-12} {h.Hostname,-32} {h.GeoLabel,-16} {h.AvgLatency,8}");

        var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
        dp.SetText(sb.ToString());
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
        SummaryText.Text = "Copied to clipboard ✅";
        await Task.Delay(2000);
        SummaryText.Text = "";
    }

    // ── Segment classification ─────────────────────────────────────────────────

    private static bool IsPrivateIp(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr)) return false;
        byte[] b = addr.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || b[0] == 127
                || (b[0] == 169 && b[1] == 254);
        }
        return addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || IPAddress.IsLoopback(addr);
    }

    private static HopSegment ClassifyHop(string ip, string geo, int hopNum, int totalHops, string localCountry)
    {
        if (IsPrivateIp(ip)) return HopSegment.Local;
        if (hopNum == totalHops) return HopSegment.Destination;
        if (!string.IsNullOrEmpty(geo) && !string.IsNullOrEmpty(localCountry)
            && !geo.Contains(localCountry, StringComparison.OrdinalIgnoreCase))
            return HopSegment.International;
        if (hopNum <= 3) return HopSegment.ISP;
        return HopSegment.Backbone;
    }

    // ── Main trace ─────────────────────────────────────────────────────────────

    private async Task RunTraceAsync(string host, CancellationToken ct)
    {
        _hops.Clear();
        PathCanvas.Children.Clear();
        TraceProgress.Visibility = Visibility.Visible;
        TraceStatus.Text   = $"Tracing route to {host}…";
        SummaryText.Text   = "";
        GeoPathText.Text   = "—";
        AnalysisText.Text  = "Tracing…";
        FlowText.Text      = "—";

        // Get local country for segment classification
        string localCountry = "";
        try
        {
            string localIp = await Task.Run(() =>
            {
                using var s = new System.Net.Sockets.UdpClient("8.8.8.8", 80);
                return ((IPEndPoint)s.Client.LocalEndPoint!).Address.ToString();
            });
            localCountry = await GeoIpService.GetCountryLabelAsync(localIp);
        }
        catch { }

        var rows = new List<HopRow>();

        await Task.Run(async () =>
        {
            var psi = new ProcessStartInfo("tracert", $"-d -h 30 {host}")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };

            try
            {
                using var proc = Process.Start(psi)!;

                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
                {
                    if (ct.IsCancellationRequested) { proc.Kill(); break; }

                    var m = Regex.Match(line,
                        @"^\s*(\d+)\s+([\d<*]+\s*ms|[\*]+)\s+([\d<*]+\s*ms|[\*]+)\s+([\d<*]+\s*ms|[\*]+)\s+(\S+)");
                    if (!m.Success) continue;

                    int hopNum = int.Parse(m.Groups[1].Value.Trim());
                    string r1 = m.Groups[2].Value.Trim();
                    string r2 = m.Groups[3].Value.Trim();
                    string r3 = m.Groups[4].Value.Trim();
                    string ip  = m.Groups[5].Value.Trim();

                    double avg = -1;
                    var times = new[] { r1, r2, r3 }
                        .Select(s => { var n = Regex.Match(s, @"\d+"); return n.Success ? (double?)double.Parse(n.Value) : null; })
                        .Where(d => d.HasValue).Select(d => d!.Value).ToList();
                    if (times.Count > 0) avg = times.Average();

                    string geo = await GeoIpService.GetCountryLabelAsync(ip);

                    string hostname = ip;
                    try
                    {
                        if (avg >= 0)
                        {
                            var entry = await Dns.GetHostEntryAsync(ip).WaitAsync(TimeSpan.FromSeconds(2));
                            if (entry.HostName != ip) hostname = entry.HostName;
                        }
                    }
                    catch { }

                    var row = new HopRow
                    {
                        HopNum = hopNum, IpAddress = ip,
                        Hostname = hostname != ip ? hostname : "",
                        GeoLabel = geo, Rtt1 = r1, Rtt2 = r2, Rtt3 = r3, AvgMs = avg,
                        // Segment will be finalized after all hops are known
                        SegmentEnum = IsPrivateIp(ip) ? HopSegment.Local : HopSegment.Unknown
                    };
                    rows.Add(row);

                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _hops.Add(row);
                        // Redraw entire canvas on each hop arrival
                        RedrawPathCanvas(localCountry);
                        TraceStatus.Text = $"Hop {hopNum}: {ip}  {(geo.Length > 0 ? geo : IsPrivateIp(ip) ? "LAN" : "")}";
                    });
                }
                proc.WaitForExit();
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() => TraceStatus.Text = $"Error: {ex.Message}");
            }
        }, ct);

        DispatcherQueue.TryEnqueue(() =>
        {
            TraceProgress.Visibility = Visibility.Collapsed;

            if (_hops.Count == 0)
            {
                TraceStatus.Text = ct.IsCancellationRequested ? "Cancelled." : "No hops found.";
                return;
            }

            // Finalize segment classification now that we know total hops
            int totalHops = _hops.Max(h => h.HopNum);
            foreach (var h in _hops)
                h.SegmentEnum = ClassifyHop(h.IpAddress, h.GeoLabel, h.HopNum, totalHops, localCountry);

            // Trigger UI refresh for segment labels
            var snapshot = _hops.ToList();
            _hops.Clear();
            foreach (var h in snapshot) _hops.Add(h);

            // Final canvas redraw with correct segments
            RedrawPathCanvas(localCountry);

            var responsive = _hops.Where(h => h.AvgMs >= 0).ToList();
            double totalMs = responsive.Sum(h => h.AvgMs);
            double maxMs   = responsive.Any() ? responsive.Max(h => h.AvgMs) : 0;
            int    timeouts= _hops.Count(h => h.AvgMs < 0);

            TraceStatus.Text = $"Done — {_hops.Count} hops to {_traceTarget}";
            SummaryText.Text = $"Total: {totalMs:F0}ms  Max: {maxMs:F0}ms  Timeouts: {timeouts}";

            // Geo path
            var geos = _hops.Where(h => h.GeoLabel.Length > 0).Select(h => h.GeoLabel).Distinct().ToList();
            GeoPathText.Text = geos.Count > 0 ? string.Join(" → ", geos) : "All private hops";

            // Analysis
            var sb = new StringBuilder();
            if (responsive.Any())
            {
                sb.AppendLine($"✅ {_hops.Count} hops to destination");
                sb.AppendLine($"• Total RTT: {totalMs:F0} ms");
                sb.AppendLine($"• Max hop RTT: {maxMs:F0} ms");
                var lanHops = _hops.Count(h => h.SegmentEnum == HopSegment.Local);
                var ispHops = _hops.Count(h => h.SegmentEnum == HopSegment.ISP);
                var bbHops  = _hops.Count(h => h.SegmentEnum == HopSegment.Backbone);
                var intlHops= _hops.Count(h => h.SegmentEnum == HopSegment.International);
                if (lanHops  > 0) sb.AppendLine($"• LAN hops: {lanHops}");
                if (ispHops  > 0) sb.AppendLine($"• ISP hops: {ispHops}");
                if (bbHops   > 0) sb.AppendLine($"• Backbone hops: {bbHops}");
                if (intlHops > 0) sb.AppendLine($"• Intl hops: {intlHops}");
                if (timeouts > 0) sb.AppendLine($"⚠ {timeouts} ICMP timeout(s)");
                var slow = _hops.Where(h => h.AvgMs > 200).ToList();
                if (slow.Count > 0)
                    sb.AppendLine($"⚠ Slow hops: {string.Join(", ", slow.Select(h => $"#{h.HopNum}"))}");
            }
            else sb.AppendLine("❌ All hops timed out. Host unreachable or ICMP blocked.");
            AnalysisText.Text = sb.ToString().TrimEnd();

            // Request/Response flow
            BuildFlowText(localCountry, geos);

            HistoryLogService.AddLog("NetworkMap", _traceTarget, $"{_hops.Count} hops, {totalMs:F0}ms total");
        });
    }

    // ── Request / Response flow description ────────────────────────────────────

    private void BuildFlowText(string localCountry, List<string> geos)
    {
        if (_hops.Count == 0) { FlowText.Text = "—"; return; }
        var sb = new StringBuilder();

        // Request path (outbound)
        sb.AppendLine("⬆ REQUEST (outbound):");
        sb.Append("  Your PC");
        foreach (var h in _hops)
        {
            string seg = h.Segment;
            string label = !string.IsNullOrEmpty(h.GeoLabel) ? $" [{h.GeoLabel}]"
                         : IsPrivateIp(h.IpAddress)           ? " [LAN]" : "";
            string ms = h.AvgMs >= 0 ? $" +{h.AvgMs:F0}ms" : " [?]";
            sb.Append($" →{ms} {seg}{label}");
        }
        sb.AppendLine();
        sb.AppendLine();

        // Response path (inbound — reverse)
        var dest = _hops.LastOrDefault(h => h.AvgMs >= 0);
        sb.AppendLine("⬇ RESPONSE (inbound):");
        sb.Append($"  {_traceTarget}");
        foreach (var h in _hops.Where(h2 => h2.AvgMs >= 0).Reverse())
        {
            sb.Append($" ← {h.Segment}");
        }
        sb.Append(" ← Your PC");

        FlowText.Text = sb.ToString().TrimEnd();
    }

    // ── Canvas: real network path diagram ─────────────────────────────────────

    private void RedrawPathCanvas(string localCountry)
    {
        PathCanvas.Children.Clear();
        if (_hops.Count == 0) return;

        int totalHops = _hops.Max(h => h.HopNum);

        // Total nodes = "You" + each hop
        int nodeCount = _hops.Count + 1;
        double totalW = CanvasPad * 2 + nodeCount * (NodeR * 2) + (nodeCount - 1) * (HopSpanX - NodeR * 2);
        PathCanvas.Width = Math.Max(800, totalW + 40);

        // Draw segment background bands
        DrawSegmentBands();

        // Compute X positions for each node (0 = "You", 1..n = hops)
        var xPositions = new double[nodeCount];
        xPositions[0] = CanvasPad + NodeR;
        for (int i = 1; i < nodeCount; i++)
            xPositions[i] = xPositions[0] + i * HopSpanX;

        // Draw connecting lines first (below nodes)
        for (int i = 0; i < nodeCount - 1; i++)
        {
            var hop = _hops.ElementAtOrDefault(i);
            bool isTimeout = hop?.AvgMs < 0 && i > 0;
            DrawLine(xPositions[i], CenterY, xPositions[i + 1], CenterY,
                hop?.NodeColor ?? Color.FromArgb(255, 100, 100, 100), isTimeout);
        }

        // Draw request arrow (→) on top of the line
        DrawArrow(xPositions[0], CenterY - 16, xPositions[nodeCount - 1], CenterY - 16,
            Color.FromArgb(180, 0, 160, 80), "→ REQUEST", isRequest: true);

        // Draw response arrow (←) below the line
        DrawArrow(xPositions[nodeCount - 1], CenterY + 16, xPositions[0], CenterY + 16,
            Color.FromArgb(180, 200, 60, 0), "← RESPONSE", isRequest: false);

        // Draw "You" node (origin)
        DrawNode(xPositions[0], CenterY, "YOU", Color.FromArgb(255, 30, 160, 100), "🖥", 0);

        // Draw hop nodes
        for (int i = 0; i < _hops.Count; i++)
        {
            var h = _hops[i];
            string topLabel = h.AvgMs >= 0 ? $"{h.AvgMs:F0}ms" : "*";
            string bottomLabel = !string.IsNullOrEmpty(h.GeoLabel) ? h.GeoLabel
                               : IsPrivateIp(h.IpAddress) ? "LAN" : h.Segment;
            DrawNode(xPositions[i + 1], CenterY, topLabel, h.NodeColor, $"#{h.HopNum}", 0,
                bottomLabel, i == _hops.Count - 1);
        }

        // Draw latency delta labels on lines
        for (int i = 1; i < _hops.Count; i++)
        {
            var prev = _hops[i - 1];
            var curr = _hops[i];
            if (prev.AvgMs >= 0 && curr.AvgMs >= 0)
            {
                double delta = curr.AvgMs - prev.AvgMs;
                if (delta > 5)
                {
                    double midX = (xPositions[i] + xPositions[i + 1]) / 2;
                    var dt = new TextBlock
                    {
                        Text = $"+{delta:F0}",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(delta > 100
                            ? Color.FromArgb(255, 240, 80, 0)
                            : Color.FromArgb(255, 160, 160, 160)),
                        Opacity = 0.85
                    };
                    Canvas.SetLeft(dt, midX - 12);
                    Canvas.SetTop(dt, CenterY - 36);
                    PathCanvas.Children.Add(dt);
                }
            }
        }
    }

    private void DrawSegmentBands()
    {
        // Faint horizontal background bands to show segments
        // (visual decoration only — no strict boundaries)
        double w = PathCanvas.Width;
        var bandData = new (string label, Color color, double yTop, double height)[]
        {
            ("Request path", Color.FromArgb(15, 0, 200, 100), CenterY - 40, 26),
            ("Response path", Color.FromArgb(15, 200, 80, 0), CenterY + 14, 26),
        };
        foreach (var (label, color, yTop, height) in bandData)
        {
            var rect = new Rectangle { Width = w - 20, Height = height, Fill = new SolidColorBrush(color) };
            Canvas.SetLeft(rect, 10);
            Canvas.SetTop(rect, yTop);
            PathCanvas.Children.Add(rect);
        }
    }

    private void DrawLine(double x1, double y1, double x2, double y2, Color color, bool dashed)
    {
        var line = new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke = new SolidColorBrush(Color.FromArgb(180, color.R, color.G, color.B)),
            StrokeThickness = 3
        };
        if (dashed)
            line.StrokeDashArray = new DoubleCollection { 4, 3 };
        PathCanvas.Children.Add(line);
    }

    private void DrawArrow(double x1, double y, double x2, double y2, Color color, string label, bool isRequest)
    {
        // Horizontal arrow line
        var line = new Line
        {
            X1 = x1 + (isRequest ? NodeR : -NodeR),
            Y1 = y,
            X2 = x2 + (isRequest ? -NodeR : NodeR),
            Y2 = y,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 5, 3 }
        };
        PathCanvas.Children.Add(line);

        // Label at midpoint
        double midX = (x1 + x2) / 2;
        var tb = new TextBlock
        {
            Text = label, FontSize = 9,
            Foreground = new SolidColorBrush(color),
            Opacity = 0.9
        };
        Canvas.SetLeft(tb, midX - 30);
        Canvas.SetTop(tb, y - 10);
        PathCanvas.Children.Add(tb);
    }

    private void DrawNode(double cx, double cy, string topLabel, Color fillColor,
                          string centerLabel, double opacity,
                          string bottomLabel = "", bool isDestination = false)
    {
        double r = isDestination ? NodeR + 4 : NodeR;

        // Outer glow ring for destination
        if (isDestination)
        {
            var glow = new Ellipse
            {
                Width = (r + 8) * 2, Height = (r + 8) * 2,
                Fill = new SolidColorBrush(Color.FromArgb(40, fillColor.R, fillColor.G, fillColor.B)),
                Stroke = new SolidColorBrush(Color.FromArgb(80, fillColor.R, fillColor.G, fillColor.B)),
                StrokeThickness = 1.5
            };
            Canvas.SetLeft(glow, cx - r - 8);
            Canvas.SetTop(glow, cy - r - 8);
            PathCanvas.Children.Add(glow);
        }

        // Node circle
        var circle = new Ellipse
        {
            Width = r * 2, Height = r * 2,
            Fill = new SolidColorBrush(fillColor),
            Stroke = new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
            StrokeThickness = 2
        };
        Canvas.SetLeft(circle, cx - r);
        Canvas.SetTop(circle, cy - r);
        PathCanvas.Children.Add(circle);

        // Center label (hop #)
        var centerTb = new TextBlock
        {
            Text = centerLabel,
            FontSize = centerLabel.StartsWith("#") ? 10 : 9,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = new SolidColorBrush(Colors.White),
            TextAlignment = TextAlignment.Center,
            Width = r * 2
        };
        Canvas.SetLeft(centerTb, cx - r);
        Canvas.SetTop(centerTb, cy - 8);
        PathCanvas.Children.Add(centerTb);

        // Top label (latency / "YOU")
        var topTb = new TextBlock
        {
            Text = topLabel,
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(fillColor),
            TextAlignment = TextAlignment.Center,
            Width = 100
        };
        Canvas.SetLeft(topTb, cx - 50);
        Canvas.SetTop(topTb, cy - r - 18);
        PathCanvas.Children.Add(topTb);

        // Bottom label (geo / segment)
        if (!string.IsNullOrEmpty(bottomLabel))
        {
            var botTb = new TextBlock
            {
                Text = bottomLabel,
                FontSize = 9,
                Foreground = new SolidColorBrush(Color.FromArgb(200, 180, 180, 180)),
                TextAlignment = TextAlignment.Center,
                Width = 100,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Canvas.SetLeft(botTb, cx - 50);
            Canvas.SetTop(botTb, cy + r + 4);
            PathCanvas.Children.Add(botTb);
        }
    }
}
