using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using WinNetControl.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;

namespace WinNetControl.Pages;

public sealed partial class DiagnosticsPage : Page
{
    private MainViewModel? _vm;
    private CancellationTokenSource? _cts;
    private bool _running;

    // Ping stats
    private readonly List<long> _pingResults = new();

    public DiagnosticsPage() => this.InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MainViewModel vm) _vm = vm;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _cts?.Cancel();
    }

    // ── Ping ─────────────────────────────────────────────────────────────────
    private async void OnRunPing(object sender, RoutedEventArgs e)
    {
        if (_running) { StopTool(); return; }

        string host = TargetHost.Text.Trim();
        if (string.IsNullOrEmpty(host)) return;

        int count   = (int)PingCount.Value;
        int timeout = (int)PingTimeout.Value;
        bool cont   = PingContinuous.IsChecked == true;

        StartTool("Ping");
        _pingResults.Clear();
        ResetStats();

        AppendLine($"PING {host} — {(cont ? "continuous" : $"{count} packets")}", "#60A5FA");
        AppendLine(new string('─', 60));

        _cts?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        int seq = 0, sent = 0, lost = 0;

        try
        {
            while (!cts.Token.IsCancellationRequested && (cont || seq < count))
            {
                seq++; sent++;
                try
                {
                    using var ping = new Ping();
                    var reply = await ping.SendPingAsync(host, timeout);
                    if (reply.Status == IPStatus.Success)
                    {
                        lock (_pingResults) _pingResults.Add(reply.RoundtripTime);
                        string quality = reply.RoundtripTime < 30  ? "Excellent"
                                       : reply.RoundtripTime < 80  ? "Good"
                                       : reply.RoundtripTime < 150 ? "Fair" : "Poor";
                        string color = reply.RoundtripTime < 80 ? "#10B981" : reply.RoundtripTime < 150 ? "#F59E0B" : "#EF4444";
                        AppendLine($"Reply from {reply.Address}: seq={seq}  time={reply.RoundtripTime} ms  TTL={reply.Options?.Ttl ?? 0}  [{quality}]", color);
                        UpdateStats();
                    }
                    else
                    {
                        lost++;
                        AppendLine($"Request #{seq} — {reply.Status}", "#EF4444");
                    }
                }
                catch (Exception ex)
                {
                    lost++;
                    AppendLine($"Error #{seq}: {ex.Message}", "#EF4444");
                }

                // Delay between pings (off-by-one fixed: seq < count)
                bool shouldDelay = cont || (seq < count);
                if (shouldDelay) await Task.Delay(1000, cts.Token);
            }

            double lossPercent = sent > 0 ? (double)lost / sent * 100 : 0;
            AppendLine(new string('─', 60));
            AppendLine($"Statistics: Sent={sent}  Received={sent - lost}  Lost={lost} ({lossPercent:F0}%)");
            DispatcherQueue.TryEnqueue(() => StatLoss.Text = $"{lossPercent:F0}%");
        }
        catch (OperationCanceledException) { AppendLine("⏹ Ping stopped."); }
        finally { if (ReferenceEquals(_cts, cts)) StopTool(); }
    }

    // ── Traceroute ────────────────────────────────────────────────────────────
    private async void OnRunTrace(object sender, RoutedEventArgs e)
    {
        if (_running) { StopTool(); return; }

        string host    = TargetHost.Text.Trim();
        int    maxHops = (int)TraceHops.Value;

        StartTool("Traceroute");
        AppendLine($"TRACEROUTE to {host}  (max {maxHops} hops)", "#F59E0B");
        AppendLine(new string('─', 60));

        _cts = new CancellationTokenSource();
        try
        {
            await Task.Run(async () =>
            {
                for (int ttl = 1; ttl <= maxHops && !_cts.Token.IsCancellationRequested; ttl++)
                {
                    var options = new PingOptions(ttl, true);
                    using var ping = new Ping();
                    long ms1, ms2, ms3;

                    PingReply r1 = await ping.SendPingAsync(host, 2000, new byte[32], options);
                    ms1 = r1.Status == IPStatus.TtlExpired || r1.Status == IPStatus.Success
                            ? r1.RoundtripTime : -1;

                    PingReply r2 = await ping.SendPingAsync(host, 2000, new byte[32], options);
                    ms2 = r2.Status == IPStatus.TtlExpired || r2.Status == IPStatus.Success
                            ? r2.RoundtripTime : -1;

                    PingReply r3 = await ping.SendPingAsync(host, 2000, new byte[32], options);
                    ms3 = r3.Status == IPStatus.TtlExpired || r3.Status == IPStatus.Success
                            ? r3.RoundtripTime : -1;

                    string addr = r1.Address?.ToString() ?? r2.Address?.ToString() ?? "*";

                    // Async reverse DNS (skip for timed-out hops)
                    string hostname = addr;
                    if (addr != "*")
                    {
                        try
                        {
                            var t = Dns.GetHostEntryAsync(addr);
                            if (await Task.WhenAny(t, Task.Delay(500)) == t && t.IsCompletedSuccessfully)
                                hostname = t.Result.HostName;
                        }
                        catch { }
                    }

                    string t1 = ms1 >= 0 ? $"{ms1} ms" : "*";
                    string t2 = ms2 >= 0 ? $"{ms2} ms" : "*";
                    string t3 = ms3 >= 0 ? $"{ms3} ms" : "*";
                    string line = $"  {ttl,2}.  {t1,7}  {t2,7}  {t3,7}   {addr}   {(hostname != addr ? hostname : "")}";

                    AppendLine(line);

                    if (r1.Status == IPStatus.Success ||
                        r2.Status == IPStatus.Success ||
                        r3.Status == IPStatus.Success) break;
                }
                DispatcherQueue.TryEnqueue(() => AppendLine("Trace complete."));
            }, _cts.Token);
        }
        catch (OperationCanceledException) { AppendLine("⏹ Traceroute stopped."); }
        finally { StopTool(); }
    }

    // ── NSLookup ─────────────────────────────────────────────────────────────
    private async void OnRunNslookup(object sender, RoutedEventArgs e)
    {
        if (_running) { StopTool(); return; }

        string host       = TargetHost.Text.Trim();
        string recordType = (DnsRecordType.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "A";
        string customDns  = CustomDnsServer.Text.Trim();

        StartTool("NSLookup");
        AppendLine($"NSLOOKUP  {host}  [{recordType}]" + (customDns.Length > 0 ? $"  via {customDns}" : ""), "#10B981");
        AppendLine(new string('─', 60));

        try
        {
            // Use nslookup.exe for accurate output
            string args = customDns.Length > 0
                ? $"-type={recordType.Split(' ')[0]} {host} {customDns}"
                : $"-type={recordType.Split(' ')[0]} {host}";

            await RunProcessAsync("nslookup", args);
        }
        finally { StopTool(); }
    }

    // ── Port Check ────────────────────────────────────────────────────────────
    private async void OnRunPortCheck(object sender, RoutedEventArgs e)
    {
        if (_running) { StopTool(); return; }

        string host = TargetHost.Text.Trim();
        int    port = (int)PortNumber.Value;

        StartTool("Port Check");
        AppendLine($"PORT CHECK  {host}:{port}", "#EF4444");
        AppendLine(new string('─', 60));

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var tcp = new TcpClient();
            var conn = tcp.ConnectAsync(host, port);
            var timeout = Task.Delay(3000);

            if (await Task.WhenAny(conn, timeout) == conn && !conn.IsFaulted)
            {
                sw.Stop();
                AppendLine($"✅  Port {port} is OPEN  ({sw.ElapsedMilliseconds} ms)", "#10B981");
            }
            else
            {
                AppendLine($"❌  Port {port} is CLOSED or FILTERED", "#EF4444");
            }
        }
        catch (Exception ex)
        {
            AppendLine($"❌  {ex.Message}", "#EF4444");
        }
        finally { StopTool(); }
    }

    // ── Quick presets ─────────────────────────────────────────────────────────
    private void OnPreset(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
            TargetHost.Text = tag;
    }

    // ── Output helpers ────────────────────────────────────────────────────────
    private Windows.UI.Color HexColor(string hex)
    {
        hex = hex.Replace("#", string.Empty);
        byte a = 255;
        int r, g, b;
        if (hex.Length == 8)
        {
            a = (byte)Convert.ToUInt32(hex.Substring(0, 2), 16);
            r = (byte)Convert.ToUInt32(hex.Substring(2, 2), 16);
            g = (byte)Convert.ToUInt32(hex.Substring(4, 2), 16);
            b = (byte)Convert.ToUInt32(hex.Substring(6, 2), 16);
        }
        else
        {
            r = (byte)Convert.ToUInt32(hex.Substring(0, 2), 16);
            g = (byte)Convert.ToUInt32(hex.Substring(2, 2), 16);
            b = (byte)Convert.ToUInt32(hex.Substring(4, 2), 16);
        }
        return Windows.UI.Color.FromArgb(a, (byte)r, (byte)g, (byte)b);
    }

    private void AppendLine(string text, string? hexColor = null)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (OutputBox.Blocks.Count == 1 && OutputBox.Blocks[0] is Microsoft.UI.Xaml.Documents.Paragraph p0 && p0.Inlines.Count == 1 && p0.Inlines[0] is Microsoft.UI.Xaml.Documents.Run r0 && r0.Text == "Ready. Select a tool and click Run.")
            {
                OutputBox.Blocks.Clear();
            }

            hexColor ??= "#94A3B8";

            var run = new Microsoft.UI.Xaml.Documents.Run { Text = text };
            run.Foreground = new SolidColorBrush(HexColor(hexColor));
            
            var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
            paragraph.Inlines.Add(run);
            OutputBox.Blocks.Add(paragraph);

            // Auto-scroll
            _ = OutputScroller.ChangeView(null, OutputScroller.ScrollableHeight, null);
        });
    }

    private void UpdateStats()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            long min, max;
            double avg;
            lock (_pingResults)
            {
                if (_pingResults.Count == 0) return;
                min = _pingResults.Min();
                max = _pingResults.Max();
                avg = _pingResults.Average();
            }
            StatMin.Text = $"{min} ms";
            StatMax.Text = $"{max} ms";
            StatAvg.Text = $"{avg:F0} ms";
        });
    }

    private void ResetStats()
    {
        StatMin.Text = "—";
        StatMax.Text = "—";
        StatAvg.Text = "—";
        StatLoss.Text = "—";
    }

    private void StartTool(string name)
    {
        _running = true;
        
        PingBtn.IsEnabled = name == "Ping";
        TraceBtn.IsEnabled = name == "Traceroute";
        NslookupBtn.IsEnabled = name == "NSLookup";
        PortBtn.IsEnabled = name == "Port Check";

        if (name == "Ping") PingBtnText.Text = "⏹ Stop";
        else if (name == "Traceroute") TraceBtnText.Text = "⏹ Stop";
        else if (name == "NSLookup") NslookupBtnText.Text = "⏹ Stop";
        else if (name == "Port Check") PortBtnText.Text = "⏹ Stop";

        StatusText.Text = $"Running {name}…";
        RunProgress.IsIndeterminate = true;
        RunProgress.Visibility = Visibility.Visible;
    }

    private void StopTool()
    {
        _running = false;
        var cts = _cts;
        _cts = null;
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        DispatcherQueue.TryEnqueue(() =>
        {
            PingBtn.IsEnabled = true;
            TraceBtn.IsEnabled = true;
            NslookupBtn.IsEnabled = true;
            PortBtn.IsEnabled = true;

            PingBtnText.Text = "Run Ping";
            TraceBtnText.Text = "Run Traceroute";
            NslookupBtnText.Text = "Lookup";
            PortBtnText.Text = "Check Port";

            StatusText.Text = "Done.";
            RunProgress.IsIndeterminate = false;
            RunProgress.Visibility = Visibility.Collapsed;
        });
    }

    private async Task RunProcessAsync(string exe, string args)
    {
        await Task.Run(async () =>
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    UseShellExecute        = false,
                    CreateNoWindow         = true
                };
                using var proc = System.Diagnostics.Process.Start(psi)!;
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdoutTask, stderrTask);
                string output = stdoutTask.Result;
                string err    = stderrTask.Result;
                proc.WaitForExit();

                DispatcherQueue.TryEnqueue(() =>
                {
                    foreach (var line in output.Split('\n'))
                        AppendLine(line.TrimEnd());
                    if (!string.IsNullOrWhiteSpace(err))
                        AppendLine($"[stderr] {err}", "#EF4444");
                });
            }
            catch (Exception ex)
            {
                DispatcherQueue.TryEnqueue(() => AppendLine($"Error: {ex.Message}", "#EF4444"));
            }
        });
    }

    // ── Toolbar buttons ───────────────────────────────────────────────────────
    private void OnClearOutput(object sender, RoutedEventArgs e)
    {
        OutputBox.Blocks.Clear();
        var run = new Microsoft.UI.Xaml.Documents.Run { Text = "Ready. Select a tool and click Run." };
        var paragraph = new Microsoft.UI.Xaml.Documents.Paragraph();
        paragraph.Inlines.Add(run);
        OutputBox.Blocks.Add(paragraph);
        ResetStats();
    }

    private void OnCopyOutput(object sender, RoutedEventArgs e)
    {
        var dp = new DataPackage();
        var sb = new StringBuilder();
        foreach (var block in OutputBox.Blocks)
        {
            if (block is Microsoft.UI.Xaml.Documents.Paragraph p)
            {
                foreach (var inline in p.Inlines)
                {
                    if (inline is Microsoft.UI.Xaml.Documents.Run r)
                        sb.Append(r.Text);
                }
                sb.AppendLine();
            }
        }
        dp.SetText(sb.ToString());
        Clipboard.SetContent(dp);
    }
}
