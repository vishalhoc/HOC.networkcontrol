using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PacketDotNet;
using SharpPcap;
using SharpPcap.LibPcap;
using WinDivertSharp;
using Windows.ApplicationModel.DataTransfer;

namespace WinNetControl;

public sealed class ConnPacketRow
{
    public int    Index     { get; init; }
    public string TimeText  { get; init; } = "";
    public string Direction { get; init; } = "";
    public string Protocol  { get; init; } = "";
    public string Flow      { get; init; } = "";
    public string Flags     { get; init; } = "";
    public int    Size      { get; init; }
    public string SizeText  => $"{Size} B";
    public string Preview   { get; init; } = "";
    public byte[] Payload   { get; init; } = Array.Empty<byte>();
}

public sealed partial class ConnectionPacketWindow : Window
{
    private const int MaxPackets = 2000;

    private readonly string _appName;
    private readonly string _protocol;
    private readonly string _localIp;
    private readonly int    _localPort;
    private readonly string _remoteIp;
    private readonly int    _remotePort;
    private readonly bool   _isLoopback;

    private readonly ObservableCollection<ConnPacketRow> _packets = new();
    private CancellationTokenSource? _cts;
    private nint _handle = nint.Zero;
    private LibPcapLiveDevice? _pcapDevice;
    private bool _running;
    private bool _paused;
    private int  _pktIndex;
    private long _totalBytes;
    private ConnPacketRow? _selected;

    public ConnectionPacketWindow(
        string appName, string protocol,
        string localIp, int localPort,
        string remoteIp, int remotePort)
    {
        this.InitializeComponent();
        WinUIEx.WindowExtensions.SetWindowSize(this, 1060, 680);

        _appName    = appName ?? "";
        _protocol   = (protocol ?? "TCP").ToUpperInvariant().Contains("UDP") ? "UDP" : "TCP";
        _localIp    = localIp ?? "";
        _localPort  = localPort;
        _remoteIp   = remoteIp ?? "";
        _remotePort = remotePort;
        _isLoopback = IsLoopbackAddr(_localIp) || IsLoopbackAddr(_remoteIp);

        this.Title = $"Packet Capture — {_appName} ({_localIp}:{_localPort} ↔ {_remoteIp}:{_remotePort})";
        HeaderTitleText.Text  = $"Live Packet Capture — {_appName}";
        HeaderFilterText.Text = $"{_protocol}  {_localIp}:{_localPort}  ↔  {_remoteIp}:{_remotePort}";
        PacketListView.ItemsSource = _packets;

        StartCapture();
    }

    private static bool IsLoopbackAddr(string ip)
        => string.IsNullOrWhiteSpace(ip)
           || ip.StartsWith("127.", StringComparison.Ordinal)
           || ip == "::1"
           || ip == "0.0.0.0"
           || ip == "::";

    private string BuildFilter()
    {
        bool isV6 = _localIp.Contains(':') || _remoteIp.Contains(':');
        string proto = _protocol == "UDP" ? "udp" : "tcp";
        string srcPortField = proto + ".SrcPort";
        string dstPortField = proto + ".DstPort";

        var parts = new List<string> { isV6 ? "ipv6" : "ip", proto };
        if (_localPort > 0 && _remotePort > 0)
        {
            parts.Add($"(({srcPortField} == {_localPort} and {dstPortField} == {_remotePort}) or ({srcPortField} == {_remotePort} and {dstPortField} == {_localPort}))");
        }
        else if (_localPort > 0)
        {
            parts.Add($"({srcPortField} == {_localPort} or {dstPortField} == {_localPort})");
        }
        else if (_remotePort > 0)
        {
            parts.Add($"({srcPortField} == {_remotePort} or {dstPortField} == {_remotePort})");
        }

        if (!isV6 && IPAddress.TryParse(_remoteIp, out var rip) && !IPAddress.Any.Equals(rip))
        {
            parts.Add($"(ip.DstAddr == {rip} or ip.SrcAddr == {rip})");
        }
        else if (isV6 && IPAddress.TryParse(_remoteIp, out var rip6) && !IPAddress.IPv6Any.Equals(rip6))
        {
            parts.Add($"(ipv6.DstAddr == {rip6} or ipv6.SrcAddr == {rip6})");
        }

        return string.Join(" and ", parts);
    }

    private string BuildBpfFilter()
    {
        string proto = _protocol == "UDP" ? "udp" : "tcp";
        if (_localPort > 0 && _remotePort > 0)
            return $"{proto} and ((src port {_localPort} and dst port {_remotePort}) or (src port {_remotePort} and dst port {_localPort}))";
        if (_localPort > 0)
            return $"{proto} and port {_localPort}";
        if (_remotePort > 0)
            return $"{proto} and port {_remotePort}";
        return proto;
    }

    private void StartCapture()
    {
        if (_running) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _running = true;
        StartStopText.Text = "Stop";

        if (_isLoopback)
        {
            string bpf = BuildBpfFilter();
            HeaderFilterText.Text = $"Npcap Loopback  ·  {bpf}";
            StatusText.Text = "Opening Npcap Loopback adapter (\\Device\\NPF_Loopback)…";
            _ = Task.Run(() => CaptureLoopbackNpcap(bpf, ct), ct);
            return;
        }

        string filter = BuildFilter();
        HeaderFilterText.Text = $"WinDivert  ·  {filter}";
        StatusText.Text = "Opening passive WinDivert Sniff handle…";
        _ = Task.Run(() => CaptureLoop(filter, ct), ct);
    }

    private void CaptureLoopbackNpcap(string bpfFilter, CancellationToken ct)
    {
        LibPcapLiveDevice? dev = null;
        try
        {
            var devices = LibPcapLiveDeviceList.Instance;
            dev = null;
            foreach (var d in devices)
            {
                if (d.Name.Contains("NPF_Loopback", StringComparison.OrdinalIgnoreCase)
                    || (d.Description?.Contains("Loopback", StringComparison.OrdinalIgnoreCase) == true))
                {
                    dev = d;
                    break;
                }
            }

            if (dev == null)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    _running = false;
                    StartStopText.Text = "Start";
                    NoticeBanner.Visibility = Visibility.Visible;
                    NoticeText.Text = "Npcap Loopback adapter (\\Device\\NPF_Loopback) was not found. Reinstall Npcap with 'Support loopback traffic' checked.";
                    StatusText.Text = "Npcap Loopback adapter unavailable.";
                });
                return;
            }

            _pcapDevice = dev;
            dev.Open(new DeviceConfiguration
            {
                Mode        = DeviceModes.Promiscuous,
                ReadTimeout = 250
            });
            try { dev.Filter = bpfFilter; } catch { }

            LinkLayers linkType = dev.LinkType;
            dev.OnPacketArrival += (_, e) =>
            {
                if (_paused || ct.IsCancellationRequested) return;
                try
                {
                    var capture = e.GetPacket();
                    byte[] data = capture.Data;
                    int ipOffset = linkType switch
                    {
                        LinkLayers.Null     => 4,
                        LinkLayers.Ethernet => 14,
                        _                   => 0
                    };
                    if (data.Length <= ipOffset + 20)
                    {
                        // Handle raw IP framing fallback
                        if (data.Length >= 20 && (((data[0] >> 4) == 4) || ((data[0] >> 4) == 6)))
                            ipOffset = 0;
                        else
                            return;
                    }

                    byte[] ipBytes = data[ipOffset..];
                    bool isOut = DetermineLoopbackDirection(ipBytes);
                    var row = ParsePacket(ipBytes, isOut);
                    if (row == null) return;

                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_packets.Count >= MaxPackets) _packets.RemoveAt(0);
                        _packets.Add(row);
                        _totalBytes += row.Size;
                        CountText.Text = $"{_packets.Count} packet{(_packets.Count == 1 ? "" : "s")}";
                        BytesText.Text = FormatBytes(_totalBytes);
                    });
                }
                catch { }
            };

            DispatcherQueue.TryEnqueue(() =>
            {
                NoticeBanner.Visibility = Visibility.Collapsed;
                StatusText.Text = $"Capturing live loopback packets via Npcap ({dev.Description ?? dev.Name}).";
            });

            dev.StartCapture();

            while (!ct.IsCancellationRequested)
                Thread.Sleep(150);
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                NoticeBanner.Visibility = Visibility.Visible;
                NoticeText.Text = $"Npcap loopback capture error: {ex.Message}";
                StatusText.Text = $"Capture failed: {ex.Message}";
            });
        }
        finally
        {
            if (dev != null)
            {
                try { dev.StopCapture(); } catch { }
                try { dev.Close(); } catch { }
            }
            _pcapDevice = null;
            DispatcherQueue.TryEnqueue(() =>
            {
                _running = false;
                StartStopText.Text = "Start";
            });
        }
    }

    private bool DetermineLoopbackDirection(byte[] raw)
    {
        if (_localPort <= 0) return true;
        int version = (raw[0] >> 4) & 0xF;
        int ipHdrLen = version == 4 ? (raw[0] & 0xF) * 4 : (version == 6 ? 40 : 0);
        if (ipHdrLen == 0 || raw.Length < ipHdrLen + 2) return true;
        int srcPort = (raw[ipHdrLen] << 8) | raw[ipHdrLen + 1];
        return srcPort == _localPort;
    }

    private void CaptureLoop(string filter, CancellationToken ct)
    {
        nint h = nint.Zero;
        try
        {
            h = WinDivert.WinDivertOpen(filter, WinDivertLayer.Network, 0, WinDivertOpenFlags.Sniff);
            if (h == nint.Zero || h == new nint(-1))
            {
                int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _running = false;
                    StartStopText.Text = "Start";
                    StatusText.Text = $"WinDivertOpen failed (Win32 error {err}). Run WinNetControl as Administrator.";
                });
                return;
            }
            _handle = h;
            DispatcherQueue.TryEnqueue(() =>
                StatusText.Text = "Capturing live packets passively (Sniff mode — zero drop, works on existing connections).");

            using var buffer = new WinDivertBuffer();
            var addr = new WinDivertAddress();
            uint readLen = 0;

            while (!ct.IsCancellationRequested)
            {
                if (!WinDivert.WinDivertRecv(h, buffer, ref addr, ref readLen))
                {
                    if (ct.IsCancellationRequested) break;
                    continue;
                }
                if (_paused || readLen < 20) continue;

                byte[] raw = new byte[readLen];
                for (int i = 0; i < readLen; i++) raw[i] = buffer[(uint)i];

                var row = ParsePacket(raw, addr.Direction == WinDivertDirection.Outbound);
                if (row == null) continue;

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_packets.Count >= MaxPackets) _packets.RemoveAt(0);
                    _packets.Add(row);
                    _totalBytes += row.Size;
                    CountText.Text = $"{_packets.Count} packet{(_packets.Count == 1 ? "" : "s")}";
                    BytesText.Text = FormatBytes(_totalBytes);
                });
            }
        }
        catch (Exception ex)
        {
            DispatcherQueue.TryEnqueue(() =>
                StatusText.Text = $"Capture stopped: {ex.Message}");
        }
        finally
        {
            if (h != nint.Zero && h != new nint(-1))
            {
                try { WinDivert.WinDivertClose(h); } catch { }
            }
            _handle = nint.Zero;
            DispatcherQueue.TryEnqueue(() =>
            {
                _running = false;
                StartStopText.Text = "Start";
            });
        }
    }

    private ConnPacketRow? ParsePacket(byte[] raw, bool isOut)
    {
        try
        {
            int version = (raw[0] >> 4) & 0xF;
            int ipHdrLen;
            int protoNum;
            string srcIp, dstIp;

            if (version == 4 && raw.Length >= 20)
            {
                ipHdrLen = (raw[0] & 0xF) * 4;
                protoNum = raw[9];
                srcIp = $"{raw[12]}.{raw[13]}.{raw[14]}.{raw[15]}";
                dstIp = $"{raw[16]}.{raw[17]}.{raw[18]}.{raw[19]}";
            }
            else if (version == 6 && raw.Length >= 40)
            {
                ipHdrLen = 40;
                protoNum = raw[6];
                srcIp = new IPAddress(raw.AsSpan(8, 16)).ToString();
                dstIp = new IPAddress(raw.AsSpan(24, 16)).ToString();
            }
            else return null;

            int srcPort = 0, dstPort = 0, payloadOffset = ipHdrLen;
            string proto = protoNum == 6 ? "TCP" : protoNum == 17 ? "UDP" : $"IP/{protoNum}";
            string flags = "";

            if (protoNum == 6 && raw.Length >= ipHdrLen + 20)
            {
                srcPort = (raw[ipHdrLen] << 8) | raw[ipHdrLen + 1];
                dstPort = (raw[ipHdrLen + 2] << 8) | raw[ipHdrLen + 3];
                int dataOff = ((raw[ipHdrLen + 12] >> 4) & 0xF) * 4;
                byte f = raw[ipHdrLen + 13];
                var fl = new List<string>(4);
                if ((f & 0x02) != 0) fl.Add("SYN");
                if ((f & 0x10) != 0) fl.Add("ACK");
                if ((f & 0x08) != 0) fl.Add("PSH");
                if ((f & 0x01) != 0) fl.Add("FIN");
                if ((f & 0x04) != 0) fl.Add("RST");
                flags = string.Join(" ", fl);
                payloadOffset = ipHdrLen + dataOff;
            }
            else if (protoNum == 17 && raw.Length >= ipHdrLen + 8)
            {
                srcPort = (raw[ipHdrLen] << 8) | raw[ipHdrLen + 1];
                dstPort = (raw[ipHdrLen + 2] << 8) | raw[ipHdrLen + 3];
                payloadOffset = ipHdrLen + 8;
            }

            int payloadLen = Math.Max(0, raw.Length - payloadOffset);
            byte[] payload = payloadLen > 0 ? raw[payloadOffset..] : Array.Empty<byte>();
            string preview = payload.Length == 0 ? "(header / ACK only)" : BuildAsciiPreview(payload, 96);

            return new ConnPacketRow
            {
                Index     = Interlocked.Increment(ref _pktIndex),
                TimeText  = DateTime.Now.ToString("HH:mm:ss"),
                Direction = isOut ? "OUT" : "IN",
                Protocol  = proto,
                Flow      = $"{srcIp}:{srcPort} → {dstIp}:{dstPort}",
                Flags     = flags,
                Size      = raw.Length,
                Preview   = preview,
                Payload   = payload
            };
        }
        catch { return null; }
    }

    private static string BuildAsciiPreview(byte[] data, int maxLen)
    {
        int n = Math.Min(data.Length, maxLen);
        var sb = new StringBuilder(n);
        for (int i = 0; i < n; i++)
        {
            byte b = data[i];
            sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
        }
        if (data.Length > maxLen) sb.Append('…');
        return sb.ToString();
    }

    private static string BuildHexDump(byte[] data)
    {
        if (data.Length == 0) return "(empty payload)";
        var sb = new StringBuilder();
        int limit = Math.Min(data.Length, 2048);
        for (int i = 0; i < limit; i += 16)
        {
            sb.Append($"{i:X4}  ");
            for (int j = 0; j < 16; j++)
            {
                if (i + j < limit) sb.Append($"{data[i + j]:X2} ");
                else sb.Append("   ");
            }
            sb.Append(" |");
            for (int j = 0; j < 16 && i + j < limit; j++)
            {
                byte b = data[i + j];
                sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
            }
            sb.AppendLine("|");
        }
        if (data.Length > limit) sb.AppendLine($"… ({data.Length - limit} more bytes)");
        return sb.ToString();
    }

    private void StopCapture()
    {
        _cts?.Cancel();
        if (_pcapDevice != null)
        {
            try { _pcapDevice.StopCapture(); } catch { }
            try { _pcapDevice.Close(); } catch { }
            _pcapDevice = null;
        }
        if (_handle != nint.Zero && _handle != new nint(-1))
        {
            try { WinDivert.WinDivertClose(_handle); } catch { }
            _handle = nint.Zero;
        }
        _running = false;
        StartStopText.Text = "Start";
    }

    private void OnStartStopClicked(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            StopCapture();
            StatusText.Text = "Capture stopped.";
        }
        else StartCapture();
    }

    private void OnPauseToggled(object sender, RoutedEventArgs e)
    {
        _paused = PauseBtn.IsChecked == true;
        PauseBtnText.Text = _paused ? "Resume" : "Pause";
    }

    private void OnClearClicked(object sender, RoutedEventArgs e)
    {
        _packets.Clear();
        _totalBytes = 0;
        _pktIndex = 0;
        CountText.Text = "0 packets";
        BytesText.Text = "0 B";
        PayloadDrawer.Visibility = Visibility.Collapsed;
    }

    private void OnPacketSelected(object sender, SelectionChangedEventArgs e)
    {
        if (PacketListView.SelectedItem is not ConnPacketRow r)
        {
            PayloadDrawer.Visibility = Visibility.Collapsed;
            _selected = null;
            return;
        }
        _selected = r;
        RenderPayload();
        PayloadDrawer.Visibility = Visibility.Visible;
    }

    private void OnHexToggle(object sender, RoutedEventArgs e) => RenderPayload();

    private void RenderPayload()
    {
        if (_selected == null) return;
        PayloadHeader.Text = $"Packet #{_selected.Index}  ·  {_selected.Direction}  {_selected.Flow}  ({_selected.Payload.Length} payload bytes)";
        PayloadText.Text = HexToggle.IsChecked == true
            ? BuildHexDump(_selected.Payload)
            : (_selected.Payload.Length == 0 ? "(empty payload)" : BuildAsciiPreview(_selected.Payload, 4096));
    }

    private void OnCopyPayload(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(PayloadText.Text)) return;
        var dp = new DataPackage();
        dp.SetText(PayloadText.Text);
        Clipboard.SetContent(dp);
        StatusText.Text = "Payload copied to clipboard.";
    }

    private void OnExportCsv(object sender, RoutedEventArgs e)
    {
        try
        {
            var lines = new List<string> { "Index,Time,Dir,Protocol,Flow,Flags,Size,Preview" };
            foreach (var p in _packets)
                lines.Add($"{p.Index},{p.TimeText},{p.Direction},{p.Protocol},\"{p.Flow}\",\"{p.Flags}\",{p.Size},\"{p.Preview.Replace("\"", "\"\"")}\"");
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                $"conn_capture_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            File.WriteAllLines(path, lines, Encoding.UTF8);
            StatusText.Text = $"Exported {_packets.Count} packets → {path}";
        }
        catch (Exception ex) { StatusText.Text = $"Export error: {ex.Message}"; }
    }

    private static string FormatBytes(long b)
        => b < 1024 ? $"{b} B" : b < 1024 * 1024 ? $"{b / 1024.0:F1} KB" : $"{b / 1024.0 / 1024.0:F2} MB";

    private void Window_Closed(object sender, WindowEventArgs args) => StopCapture();
}
