using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.UI;
using WinNetControl.Models;
using WinUIEx;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Diagnostics;
using Windows.UI;

namespace WinNetControl;

/// <summary>
/// Full network path visualizer. Draws a layered topology showing:
///   App → [Proxy?] → Firewall → [VPN?] → [AdGuard?] → Adapter → Gateway → [Internet cloud] → Remote servers
/// Arrows are drawn first (behind nodes) for correct z-ordering.
/// Canvas auto-sizes to fit the number of remote servers.
/// </summary>
public sealed partial class NetworkMapWindow : Window
{
    private ProcessNetworkInfo? _process;

    private static readonly SolidColorBrush _dotGridBrush = CreateFrozenDotBrush();
    private static SolidColorBrush CreateFrozenDotBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(18, 150, 150, 150));
        return b;
    }

    private Dictionary<string, SolidColorBrush> _brushCache = new();
    private SolidColorBrush GetBrush(string hex)
    {
        if (!_brushCache.TryGetValue(hex, out var brush))
            _brushCache[hex] = brush = new SolidColorBrush(HexColor(hex));
        return brush;
    }

    // ── Layout constants ────────────────────────────────────────────────────
    private const double NodeW   = 156;
    private const double NodeH   = 68;
    private const double ColGap  = 72;
    private const double RowGap  = 16;
    private const double PadX    = 24;
    private const double PadY    = 40;

    // Collected draw actions: arrows first, nodes second (z-ordering)
    private readonly List<Action> _arrowDrawActions = new();
    private readonly List<Action> _nodeDrawActions  = new();

    public NetworkMapWindow(ProcessNetworkInfo process)
    {
        this.InitializeComponent();
        _process = process;
        this.SetWindowSize(1500, 820);
        this.Title = $"Network Map — {process.ProcessName}";
        try { this.SetIcon("Assets\\AppIcon.ico"); } catch { }

        AppNameHeader.Text = $"Network Map — {process.ProcessName}";
        AppSubtitle.Text   = $"PID {process.ProcessId}  ·  {process.Connections?.Count ?? 0} connection(s)  ·  {process.AdapterName}";

        BuildMap();
    }

    private void OnRefreshClicked(object sender, RoutedEventArgs e) => BuildMap();

    // ═══════════════════════════════════════════════════════════════════════
    //  Map builder
    // ═══════════════════════════════════════════════════════════════════════
    private void BuildMap()
    {
        MapCanvas.Children.Clear();
        _arrowDrawActions.Clear();
        _nodeDrawActions.Clear();
        if (_process == null) return;

        // ── Detect network environment ──────────────────────────────────
        string  adapterName = _process.AdapterName ?? GetAdapterName();
        string  gateway     = GetDefaultGateway();
        string  dnsServer   = GetDnsServer();
        bool    firewallOn  = IsFirewallEnabled();
        bool    adguardOn   = IsAdGuardRunning();
        bool    vpnOn       = IsVpnActive(out string vpnName);
        bool    proxyOn     = IsProxyRunning(out string proxyInfo);
        bool    appBlocked  = _process.IsBlocked;

        // ── Build remote host list ──────────────────────────────────────
        var remoteHosts = (_process.Connections ?? new())
            .Where(c => !string.IsNullOrEmpty(c.RemoteAddress)
                     && c.RemoteAddress != "0.0.0.0"
                     && c.RemoteAddress != "*"
                     && c.RemoteAddress != "::")
            .GroupBy(c => c.RemoteAddress + ":" + c.RemotePort)
            .Take(12)
            .Select(g =>
            {
                var first = g.First();
                return (
                    ip:        first.RemoteAddress ?? "",
                    port:      first.RemotePort,
                    blocked:   first.IsBlocked,
                    suspicious:first.IsSuspicious,
                    state:     first.NormalizedState ?? "UNKNOWN",
                    country:   first.GeoCountry ?? "",
                    inbound:   first.IsInbound
                );
            })
            .ToList();

        ConnectionCountText.Text = $"{remoteHosts.Count} remote endpoint(s)  ·  Firewall: {(firewallOn ? "ON" : "OFF")}" +
                                   (vpnOn ? $"  ·  VPN: {vpnName}" : "") +
                                   (proxyOn ? $"  ·  Proxy: {proxyInfo}" : "");

        // ── Calculate canvas geometry ────────────────────────────────────
        // Build ordered column list dynamically
        var columns = new List<(string id, string icon, string title, string subtitle, string color, string status, string tip)>();

        // Col 0: App
        columns.Add(("app",
            "\uE8EF",
            _process.ProcessName,
            $"PID {_process.ProcessId}",
            appBlocked ? "#EF4444" : "#10B981",
            appBlocked ? "BLOCKED" : "ACTIVE",
            _process.ProcessPath ?? ""));

        // Col 1: Proxy (optional)
        if (proxyOn)
            columns.Add(("proxy",
                "\uE8EF",
                "HTTP Proxy",
                proxyInfo,
                "#F59E0B",
                "ACTIVE",
                "WinNetControl proxy intercept"));

        // Col 2: Firewall
        columns.Add(("fw",
            "\uE7BA",
            "Windows Firewall",
            firewallOn ? "Enabled" : "⚠ Disabled",
            !firewallOn ? "#F59E0B" : appBlocked ? "#EF4444" : "#10B981",
            appBlocked ? "BLOCKING" : firewallOn ? "PASS" : "OFF",
            "Windows Defender Firewall"));

        // Col 3: VPN (optional)
        if (vpnOn)
            columns.Add(("vpn",
                "\uE836",
                vpnName,
                "VPN Tunnel",
                "#8B5CF6",
                "ACTIVE",
                "VPN encrypts and tunnels traffic"));

        // Col 4: AdGuard (optional)
        if (adguardOn)
            columns.Add(("ag",
                "\uE736",
                "AdGuard",
                "DNS Filter",
                "#10B981",
                "FILTERING",
                "AdGuard blocks ads & trackers via DNS"));

        // Col 5: Adapter
        columns.Add(("adapter",
            "\uE839",
            adapterName,
            "Network Adapter",
            "#10B981",
            "UP",
            $"Active adapter: {adapterName}"));

        // Col 6: Gateway
        columns.Add(("gw",
            "\uE968",
            string.IsNullOrEmpty(gateway) ? "Router" : gateway,
            "Default Gateway",
            "#10B981",
            "ONLINE",
            $"Gateway: {gateway}"));

        // Col 7: Internet cloud node
        columns.Add(("inet",
            "\uE774",
            "Internet",
            string.IsNullOrEmpty(dnsServer) ? "DNS unknown" : $"DNS: {dnsServer}",
            "#3B82F6",
            "CONNECTED",
            $"DNS Server: {dnsServer}"));

        // ── Canvas sizing ────────────────────────────────────────────────
        int    remCount    = Math.Max(1, remoteHosts.Count);
        double totalRemH   = remCount * (NodeH + RowGap) - RowGap;
        double centerY     = PadY + Math.Max(totalRemH / 2 + NodeH, NodeH * 2);
        double canvasH     = Math.Max(700, centerY + totalRemH / 2 + NodeH + PadY + 80);
        // Fix Bug-C: clamp remStartY so nodes never render off-canvas top
        double remStartY   = Math.Max(PadY + 20, centerY - totalRemH / 2);

        double totalW = PadX + columns.Count * (NodeW + ColGap) + NodeW + ColGap + NodeW + PadX;
        MapCanvas.Width  = Math.Max(1480, totalW);
        MapCanvas.Height = canvasH;

        // ── Compute X positions ──────────────────────────────────────────
        var colX = new double[columns.Count];
        for (int i = 0; i < columns.Count; i++)
            colX[i] = PadX + i * (NodeW + ColGap);

        double remX = colX[columns.Count - 1] + NodeW + ColGap;

        // ── Draw dot-grid background for professional look ───────────────
        DrawDotGrid(canvasH);

        // ── Draw direction labels (queued — will render on top of nodes) ──
        QueueLabel("OUTBOUND →", PadX, PadY - 22, "#0078D4");
        QueueLabel("← INBOUND",  PadX, Math.Min(canvasH - 28, centerY + totalRemH / 2 + NodeH / 2 + 24), "#107C10");

        // ── Draw arrows first (behind nodes) ────────────────────────────
        // Spine arrows between columns
        for (int i = 0; i < columns.Count - 1; i++)
        {
            double x1 = colX[i] + NodeW;
            double x2 = colX[i + 1];
            bool isBlocking = columns[i].id == "fw" && appBlocked;
            string arrowColor = isBlocking ? "#EF4444" : "#0078D4";
            string proto = i == 0 ? "TCP/UDP" : i == columns.Count - 2 ? "LAN" : "";
            QueueArrow(x1, centerY, x2, centerY, arrowColor, proto);
        }

        // Internet → remote servers (fan-out)
        double inetRight = colX[columns.Count - 1] + NodeW;
        for (int i = 0; i < remoteHosts.Count; i++)
        {
            double remY = remStartY + i * (NodeH + RowGap) + NodeH / 2;
            string c = remoteHosts[i].blocked ? "#EF4444"
                     : remoteHosts[i].suspicious ? "#F59E0B"
                     : "#10B981";
            QueueArrow(inetRight, centerY, remX, remY, c,
                       i == remoteHosts.Count / 2 ? "Internet" : "");
        }

        // No connections placeholder arrow
        if (remoteHosts.Count == 0)
            QueueArrow(inetRight, centerY, remX, centerY, "#6B7280", "No connections");

        // Fix Bug-B: compute gwX by index, not value-type tuple equality
        int gwIdx  = columns.FindIndex(c => c.id == "gw");
        double gwRight = gwIdx >= 0 ? colX[gwIdx] + NodeW : colX[columns.Count - 1] + NodeW;
        double retY    = Math.Min(canvasH - 28, centerY + totalRemH / 2 + NodeH / 2 + 18);
        for (int i = 0; i < remoteHosts.Count; i++)
        {
            double remNodeY = remStartY + i * (NodeH + RowGap) + NodeH / 2;
            string rc = remoteHosts[i].blocked ? "#EF4444" : "#107C10";
            // Draw a simple elbow: down from remote then left along return lane
            QueueDashedLine(remX + NodeW / 2, remNodeY + NodeH / 2, remX + NodeW / 2, retY + i * 4, rc);
        }
        if (remoteHosts.Count > 0)
        {
            QueueDashedArrow(remX + NodeW / 2, retY, PadX, retY, "#107C10", "Response");
        }

        // ── Draw column nodes ────────────────────────────────────────────
        for (int i = 0; i < columns.Count; i++)
        {
            var (id, icon, title, subtitle, color, status, tip) = columns[i];
            QueueNode(colX[i], centerY - NodeH / 2, icon, title, subtitle, color, status, tip);
        }

        // ── Draw remote server nodes ─────────────────────────────────────
        if (remoteHosts.Count == 0)
        {
            QueueNode(remX, centerY - NodeH / 2,
                      "\uE704", "No active connections", "No remote endpoints",
                      "#6B7280", "IDLE", "");
        }
        else
        {
            for (int i = 0; i < remoteHosts.Count; i++)
            {
                var (ip, port, blocked, suspicious, state, country, inbound) = remoteHosts[i];
                double remY = remStartY + i * (NodeH + RowGap);
                // Improved state-based colors:
                // ESTABLISHED = green, TIME_WAIT = gray, CLOSE_WAIT = orange,
                // BLOCKED = red, SUSPICIOUS = amber, else dim
                string nc = blocked     ? "#EF4444"
                          : suspicious  ? "#F59E0B"
                          : state == "ESTABLISHED" ? "#10B981"
                          : state == "TIME_WAIT"   ? "#6B7280"
                          : state == "CLOSE_WAIT"  ? "#F97316"
                          : "#3B82F6";
                string stateLabel = blocked    ? "BLOCKED"
                                  : suspicious ? "SUSPECT"
                                  : state;
                string icon = inbound ? "\uE8F4" : "\uE704";
                string sub  = $":{port}" + (!string.IsNullOrEmpty(country) ? $"  {country}" : "");
                string tip  = $"IP: {ip}\nPort: {port}\nState: {state}"
                            + (!string.IsNullOrEmpty(country) ? $"\nLocation: {country}" : "")
                            + $"\nDirection: {(inbound ? "Inbound" : "Outbound")}";
                QueueNode(remX, remY, icon, ip, sub, nc, stateLabel, tip);
            }
        }

        // ── Flush: arrows first, then nodes, then labels on very top ────
        foreach (var a in _arrowDrawActions) a();
        foreach (var n in _nodeDrawActions)  n();

        // Column labels — queued after node flush so they are always on top.
        // Snapshot the current count so we only re-flush the newly added labels.
        int labelStartIdx = _nodeDrawActions.Count;

        for (int i = 0; i < columns.Count; i++)
            QueueLabel(
                columns[i].id switch {
                    "app"     => "Application",
                    "proxy"   => "Proxy",
                    "fw"      => "Firewall",
                    "vpn"     => "VPN",
                    "ag"      => "DNS Filter",
                    "adapter" => "Adapter",
                    "gw"      => "Gateway",
                    "inet"    => "Internet",
                    _         => columns[i].title
                },
                colX[i] + NodeW / 2 - 28,
                centerY + NodeH / 2 + 6,
                "#888888");
        QueueLabel("Remote Servers", remX + NodeW / 2 - 40, remStartY - 20, "#888888");

        // Flush only the newly queued label actions (they render on top of nodes)
        for (int i = labelStartIdx; i < _nodeDrawActions.Count; i++)
            _nodeDrawActions[i]();
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Deferred draw queue helpers
    // ═══════════════════════════════════════════════════════════════════════
    private void QueueNode(double x, double y, string icon, string title,
                           string subtitle, string color, string status, string tip)
        => _nodeDrawActions.Add(() => DrawNode(x, y, icon, title, subtitle, color, status, tip));

    private void QueueArrow(double x1, double y1, double x2, double y2,
                            string color, string label = "")
        => _arrowDrawActions.Add(() => DrawArrow(x1, y1, x2, y2, color, label));

    private void QueueDashedArrow(double x1, double y1, double x2, double y2,
                                  string color, string label = "")
        => _arrowDrawActions.Add(() => DrawDashedArrow(x1, y1, x2, y2, color, label));

    private void QueueDashedLine(double x1, double y1, double x2, double y2, string color)
        => _arrowDrawActions.Add(() =>
        {
            var l = new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke          = GetBrush(color),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Opacity = 0.45
            };
            MapCanvas.Children.Add(l);
        });

    // Fix Bug-A: QueueLabel defers into _nodeDrawActions so labels render
    // AFTER all nodes, appearing on top. Direct Canvas.Add removed.
    private void QueueLabel(string text, double x, double y, string color)
        => _nodeDrawActions.Add(() =>
        {
            var tb = new TextBlock
            {
                Text       = text,
                FontSize   = 10,
                Foreground = GetBrush(color),
                Opacity    = 0.75
            };
            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            MapCanvas.Children.Add(tb);
        });

    // Background dot grid for professional look
    private void DrawDotGrid(double canvasH)
    {
        const double spacing = 28;
        for (double gx = spacing; gx < MapCanvas.Width;  gx += spacing)
        for (double gy = spacing; gy < canvasH;           gy += spacing)
        {
            var dot = new Ellipse
            {
                Width  = 1.5,
                Height = 1.5,
                Fill   = _dotGridBrush
            };
            Canvas.SetLeft(dot, gx);
            Canvas.SetTop(dot,  gy);
            MapCanvas.Children.Add(dot);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Drawing primitives
    // ═══════════════════════════════════════════════════════════════════════
    private void DrawNode(double x, double y,
                          string icon, string title, string subtitle,
                          string statusColor, string statusText, string tooltip = "")
    {
        var nodeColor = HexColor(statusColor);
        var brush = GetBrush(statusColor);
        var border = new Border
        {
            Width           = NodeW,
            Height          = NodeH,
            CornerRadius    = new CornerRadius(10),
            BorderThickness = new Thickness(1.5),
            BorderBrush     = brush,
            Background      = new SolidColorBrush(
                Color.FromArgb(18, nodeColor.R, nodeColor.G, nodeColor.B)),
        };
        if (!string.IsNullOrEmpty(tooltip))
            ToolTipService.SetToolTip(border, tooltip);

        var inner = new Grid { Padding = new Thickness(8) };
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBlock = new FontIcon
        {
            Glyph             = icon,
            FontSize          = 18,
            Foreground        = brush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(iconBlock, 0);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text         = title,
            FontSize     = 11,
            FontWeight   = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth     = NodeW - 46
        });
        textStack.Children.Add(new TextBlock
        {
            Text         = subtitle,
            FontSize     = 9.5,
            Foreground   = new SolidColorBrush(Color.FromArgb(180, 140, 140, 140)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth     = NodeW - 46
        });

        var pill = new Border
        {
            CornerRadius        = new CornerRadius(5),
            Padding             = new Thickness(5, 1, 5, 1),
            Background          = brush,
            Margin              = new Thickness(0, 4, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        pill.Child = new TextBlock
        {
            Text       = statusText,
            FontSize   = 8,
            Foreground = new SolidColorBrush(Colors.White),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        textStack.Children.Add(pill);

        Grid.SetColumn(textStack, 1);
        inner.Children.Add(iconBlock);
        inner.Children.Add(textStack);
        border.Child = inner;

        Canvas.SetLeft(border, x);
        Canvas.SetTop(border, y);
        MapCanvas.Children.Add(border);
    }

    private void DrawArrow(double x1, double y1, double x2, double y2,
                           string color, string label = "")
    {
        var line = new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke          = GetBrush(color),
            StrokeThickness = 1.8,
            Opacity         = 0.75
        };
        MapCanvas.Children.Add(line);
        DrawArrowhead(x2, y2, Math.Atan2(y2 - y1, x2 - x1), 9, 0.38, color);

        if (!string.IsNullOrEmpty(label))
        {
            double midX = (x1 + x2) / 2;
            double midY = Math.Min(y1, y2) - 14;
            var tb = new TextBlock
            {
                Text       = label,
                FontSize   = 9,
                Foreground = GetBrush(color),
                Opacity    = 0.65
            };
            Canvas.SetLeft(tb, midX - 18);
            Canvas.SetTop(tb, midY);
            MapCanvas.Children.Add(tb);
        }
    }

    private void DrawDashedArrow(double x1, double y1, double x2, double y2,
                                 string color, string label = "")
    {
        var line = new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            Stroke          = GetBrush(color),
            StrokeThickness = 1.4,
            StrokeDashArray = new DoubleCollection { 6, 4 },
            Opacity         = 0.55
        };
        MapCanvas.Children.Add(line);
        DrawArrowhead(x2, y2, Math.Atan2(y2 - y1, x2 - x1), 8, 0.35, color);

        if (!string.IsNullOrEmpty(label))
        {
            var tb = new TextBlock
            {
                Text = label, FontSize = 9,
                Foreground = GetBrush(color), Opacity = 0.6
            };
            Canvas.SetLeft(tb, (x1 + x2) / 2 - 18);
            Canvas.SetTop(tb, y1 - 14);
            MapCanvas.Children.Add(tb);
        }
    }

    private void DrawArrowhead(double x, double y, double angle, double len,
                               double spread, string color)
    {
        foreach (int sign in new[] { -1, 1 })
        {
            MapCanvas.Children.Add(new Line
            {
                X1 = x, Y1 = y,
                X2 = x - len * Math.Cos(angle + sign * spread),
                Y2 = y - len * Math.Sin(angle + sign * spread),
                Stroke = GetBrush(color), StrokeThickness = 1.8, Opacity = 0.75
            });
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  Environment detection (all real, no hardcoded data)
    // ═══════════════════════════════════════════════════════════════════════
    private static bool IsFirewallEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", "advfirewall show allprofiles state")
            {
                RedirectStandardOutput = true,
                UseShellExecute        = false,
                CreateNoWindow         = true
            };
            using var p = Process.Start(psi);
            return (p?.StandardOutput.ReadToEnd() ?? "").Contains("ON",
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    private static bool IsAdGuardRunning()
        => Process.GetProcesses().Any(p =>
               p.ProcessName.Contains("adguard", StringComparison.OrdinalIgnoreCase));

    private static bool IsVpnActive(out string vpnName)
    {
        // 1. Check for common VPN client processes
        var vpnProcesses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["openvpn"]         = "OpenVPN",
            ["wireguard"]       = "WireGuard",
            ["nordvpn"]         = "NordVPN",
            ["expressvpn"]      = "ExpressVPN",
            ["vpnui"]           = "Cisco AnyConnect",
            ["protonvpn"]       = "ProtonVPN",
            ["mullvad"]         = "Mullvad",
            ["surfshark"]       = "Surfshark",
            ["privateinternetaccess"] = "PIA VPN",
            ["pia"]             = "PIA VPN",
            ["globalprotect"]   = "GlobalProtect",
        };
        foreach (var proc in Process.GetProcesses())
        {
            if (vpnProcesses.TryGetValue(proc.ProcessName, out string? name))
            {
                vpnName = name;
                return true;
            }
        }

        // 2. Check for TAP/TUN virtual adapters (common VPN tunnel interfaces)
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            string desc = ni.Description.ToLowerInvariant();
            if (desc.Contains("tap") || desc.Contains("tun") ||
                desc.Contains("vpn") || desc.Contains("wg") ||
                desc.Contains("mullvad") || desc.Contains("nordlynx"))
            {
                vpnName = ni.Name;
                return true;
            }
        }

        vpnName = string.Empty;
        return false;
    }

    private static bool IsProxyRunning(out string proxyInfo)
    {
        try
        {
            var svc = App.MainWindow?.ViewModel?.ProxyService;
            if (svc != null && svc.IsRunning)
            {
                proxyInfo = $"Port {WinNetControl.Core.HttpProxyService.ProxyPort}";
                return true;
            }
        }
        catch { }

        proxyInfo = string.Empty;
        return false;
    }

    private static string GetDefaultGateway()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var gw in ni.GetIPProperties().GatewayAddresses)
            {
                if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                    return gw.Address.ToString();
            }
        }
        return string.Empty;
    }

    private static string GetDnsServer()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var dns = ni.GetIPProperties().DnsAddresses
                        .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.ToString())
                        .FirstOrDefault();
            if (!string.IsNullOrEmpty(dns)) return dns;
        }
        return string.Empty;
    }

    private static string GetAdapterName()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            return ni.Name;
        }
        return "Network Adapter";
    }

    // ── Color helper ─────────────────────────────────────────────────────
    private static Color HexColor(string hex)
    {
        hex = hex.TrimStart('#');
        return Color.FromArgb(
            hex.Length == 8 ? Convert.ToByte(hex[..2], 16) : (byte)255,
            Convert.ToByte(hex.Length == 8 ? hex[2..4] : hex[0..2], 16),
            Convert.ToByte(hex.Length == 8 ? hex[4..6] : hex[2..4], 16),
            Convert.ToByte(hex.Length == 8 ? hex[6..8] : hex[4..6], 16));
    }
}
