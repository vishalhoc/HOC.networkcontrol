using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using WinNetControl.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.NetworkInformation;

namespace WinNetControl.Pages;

// FIX Bug#8: ObservableObject so properties update in-place without Clear+re-add flicker
public partial class AdapterStats : ObservableObject
{
    [ObservableProperty] public partial string Name        { get; set; } = "";
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial string UpSpeed     { get; set; } = "0 KB/s";
    [ObservableProperty] public partial string DownSpeed   { get; set; } = "0 KB/s";
    [ObservableProperty] public partial string TotalSent   { get; set; } = "0 B";
    [ObservableProperty] public partial string TotalRecv   { get; set; } = "0 B";
    [ObservableProperty] public partial double UpSpeedRaw  { get; set; } = 0;   // bytes/s for bar
    [ObservableProperty] public partial double DownSpeedRaw{ get; set; } = 0;
    public string Id { get; set; } = "";  // adapter ID for diff-matching
}

public sealed partial class MonitoringPage : Page
{
    private MainViewModel? _vm;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _timerSubscribed;

    // ── Graph history ─────────────────────────────────────────────────────────
    private const int HistoryMax = 60;
    private readonly List<double> _upHistory   = new();
    private readonly List<double> _downHistory = new();
    private double _peakUp, _peakDown;

    // ── Cached graph elements (retained, updated in-place) ────────────────────
    // FIX Bug#3 & 4: create once, update Points each tick — no GC alloc per tick
    private static readonly SolidColorBrush _gridBrush   = new(Windows.UI.Color.FromArgb(30,  128, 128, 128));
    private static readonly SolidColorBrush _labelBrush  = new(Windows.UI.Color.FromArgb(110, 128, 128, 128));
    private static readonly SolidColorBrush _upLineBrush = new(Windows.UI.Color.FromArgb(220,   0, 120, 212));
    private static readonly SolidColorBrush _upFillBrush = new(Windows.UI.Color.FromArgb( 40,   0, 120, 212));
    private static readonly SolidColorBrush _dnLineBrush = new(Windows.UI.Color.FromArgb(220,  16, 124,  16));
    private static readonly SolidColorBrush _dnFillBrush = new(Windows.UI.Color.FromArgb( 40,  16, 124,  16));
    private static readonly SolidColorBrush _baselineBrush = new(Windows.UI.Color.FromArgb(60, 128, 128, 128));

    // Retained XAML elements — initialised in InitGraph()
    private readonly Line[]      _gridLines  = new Line[5];
    private readonly TextBlock[] _gridLabels = new TextBlock[5];
    private readonly Polyline    _upPoly    = new() { StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
    private readonly Polygon     _upFill    = new();
    private readonly Ellipse     _upDot     = new() { Width = 7, Height = 7 };
    private readonly Polyline    _dnPoly    = new() { StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
    private readonly Polygon     _dnFill    = new();
    private readonly Ellipse     _dnDot     = new() { Width = 7, Height = 7 };
    private readonly Line        _baseline  = new() { StrokeThickness = 1 };
    private bool _graphInitialised;

    // ── Per-adapter tracking ──────────────────────────────────────────────────
    private readonly Dictionary<string, (long prevSent, long prevRecv, long totalSent, long totalRecv)> _adapterSnapshots = new();
    private readonly ObservableCollection<AdapterStats> _adapterStats = new();

    // ── Live counter for pulse animation ─────────────────────────────────────
    private bool _pulseOn;

    // Per-adapter graph UI elements tracking
    private readonly Dictionary<string, List<UIElement>> _adapterGraphElements = new();

    public MonitoringPage()
    {
        this.InitializeComponent();
        AdapterList.ItemsSource = _adapterStats;

        // Wire retained brush references
        _upPoly.Stroke = _upLineBrush;
        _upFill.Fill   = _upFillBrush;
        _upDot.Fill    = _upLineBrush;
        _dnPoly.Stroke = _dnLineBrush;
        _dnFill.Fill   = _dnFillBrush;
        _dnDot.Fill    = _dnLineBrush;
        _baseline.Stroke = _baselineBrush;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MainViewModel vm)
        {
            _vm = vm;
            TopProcessList.ItemsSource = vm.FilteredProcesses;
        }

        if (!_timerSubscribed)
        {
            _timer.Tick    += OnTick;
            _timerSubscribed = true;
        }
        _timer.Start();
        OnTick(null, null!);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _timer.Stop();
        if (_timerSubscribed)
        {
            _timer.Tick    -= OnTick;
            _timerSubscribed = false;
        }

        // Clear all adapter graph state
        foreach (var elements in _adapterGraphElements.Values)
        {
            foreach (var el in elements)
            {
                if (BandwidthCanvas.Children.Contains(el))
                {
                    BandwidthCanvas.Children.Remove(el);
                }
            }
        }
        _adapterGraphElements.Clear();
    }

    // ── Main tick ─────────────────────────────────────────────────────────────
    private void OnTick(object? sender, object e)
    {
        if (_vm == null) return;

        double up   = _vm.GlobalUploadSpeed;
        double down = _vm.GlobalDownloadSpeed;

        // Hero cards — live speed
        HeroUpload.Text   = _vm.GlobalUploadText;
        HeroDownload.Text = _vm.GlobalDownloadText;

        // Peak tracking
        if (up   > _peakUp)   _peakUp   = up;
        if (down > _peakDown) _peakDown = down;
        HeroUploadPeak.Text   = $"Peak: {FormatSpeed(_peakUp)}";
        HeroDownloadPeak.Text = $"Peak: {FormatSpeed(_peakDown)}";

        // FIX Bug#1: use correct sent/received properties (previously both used GlobalTotalText)
        HeroSent.Text     = _vm.GlobalTotalSentText;
        HeroRecv.Text     = _vm.GlobalTotalReceivedText;

        // FIX Bug#6: populate the previously-blank rate sub-labels
        HeroSentRate.Text = _vm.GlobalUploadText;
        HeroRecvRate.Text = _vm.GlobalDownloadText;

        // Pulse dot animation
        _pulseOn = !_pulseOn;
        PulseDot.Opacity = _pulseOn ? 1.0 : 0.3;

        // History
        _upHistory.Add(up);
        _downHistory.Add(down);
        if (_upHistory.Count   > HistoryMax) _upHistory.RemoveAt(0);
        if (_downHistory.Count > HistoryMax) _downHistory.RemoveAt(0);

        DrawGraph();
        // FIX Bug#2: RefreshAdapters already on UI thread — no inner TryEnqueue needed
        RefreshAdapters();
        UpdateSectionBadges();
    }

    // ── Graph — retained element approach ─────────────────────────────────────
    /// <summary>
    /// Initialises retained XAML elements once the Canvas has a non-zero size.
    /// All elements are added to BandwidthCanvas.Children once and never re-added.
    /// </summary>
    private void InitGraph()
    {
        for (int g = 0; g <= 4; g++)
        {
            _gridLines[g]  = new Line { Stroke = _gridBrush, StrokeThickness = 1 };
            _gridLabels[g] = new TextBlock { FontSize = 9, Foreground = _labelBrush, Margin = new Thickness(3, 0, 0, 0) };
            BandwidthCanvas.Children.Add(_gridLines[g]);
            BandwidthCanvas.Children.Add(_gridLabels[g]);
        }

        _baseline.Stroke = _baselineBrush;
        BandwidthCanvas.Children.Add(_baseline);

        // Fill polygons go under the line polylines
        BandwidthCanvas.Children.Add(_upFill);
        BandwidthCanvas.Children.Add(_dnFill);
        BandwidthCanvas.Children.Add(_upPoly);
        BandwidthCanvas.Children.Add(_dnPoly);
        BandwidthCanvas.Children.Add(_upDot);
        BandwidthCanvas.Children.Add(_dnDot);

        _graphInitialised = true;
    }

    private void DrawGraph()
    {
        double w = BandwidthCanvas.ActualWidth;
        double h = BandwidthCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (!_graphInitialised) InitGraph();

        // Baseline
        _baseline.X1 = 0; _baseline.X2 = w; _baseline.Y1 = h; _baseline.Y2 = h;

        if (_upHistory.Count < 2)
        {
            // Hide data elements until we have enough history
            _upPoly.Visibility  = _upFill.Visibility  = _upDot.Visibility  = Visibility.Collapsed;
            _dnPoly.Visibility  = _dnFill.Visibility  = _dnDot.Visibility  = Visibility.Collapsed;
            return;
        }
        _upPoly.Visibility  = _upFill.Visibility  = _upDot.Visibility  = Visibility.Visible;
        _dnPoly.Visibility  = _dnFill.Visibility  = _dnDot.Visibility  = Visibility.Visible;

        double maxVal = Math.Max(Math.Max(_upHistory.Max(), _downHistory.Max()), 1);
        double stepX  = w / (HistoryMax - 1);

        // Update grid lines + labels in-place
        for (int g = 0; g <= 4; g++)
        {
            double y   = h * g / 4;
            double val = maxVal * (4 - g) / 4;
            _gridLines[g].X1 = 0; _gridLines[g].X2 = w;
            _gridLines[g].Y1 = y; _gridLines[g].Y2 = y;
            _gridLabels[g].Text = FormatSpeed(val);
            Canvas.SetLeft(_gridLabels[g], 3);
            Canvas.SetTop(_gridLabels[g], y + 1);
        }

        // Update upload + download geometry in-place
        UpdateFilledArea(_upHistory,   _upPoly,  _upFill,  _upDot,  w, h, maxVal, stepX);
        UpdateFilledArea(_downHistory, _dnPoly,  _dnFill,  _dnDot,  w, h, maxVal, stepX);
    }

    private static void UpdateFilledArea(
        List<double> history,
        Polyline poly, Polygon fill, Ellipse dot,
        double w, double h, double maxVal, double stepX)
    {
        int offset = HistoryMax - history.Count;
        double startX = offset * stepX;

        poly.Points.Clear();
        fill.Points.Clear();

        fill.Points.Add(new Windows.Foundation.Point(startX, h));
        for (int i = 0; i < history.Count; i++)
        {
            double x = (offset + i) * stepX;
            double y = h - (history[i] / maxVal * h * 0.90);
            poly.Points.Add(new Windows.Foundation.Point(x, y));
            fill.Points.Add(new Windows.Foundation.Point(x, y));
        }
        fill.Points.Add(new Windows.Foundation.Point((offset + history.Count - 1) * stepX, h));

        double lx = (offset + history.Count - 1) * stepX;
        double ly = h - (history[^1] / maxVal * h * 0.90);
        Canvas.SetLeft(dot, lx - 3.5);
        Canvas.SetTop(dot, ly - 3.5);
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e) => DrawGraph();

    // ── Per-adapter stats — diff-update, no flicker ───────────────────────────
    /// <summary>
    /// FIX Bug#8: update existing AdapterStats items in-place via ObservableObject
    /// so the ListView doesn't flicker from a Clear+re-add every tick.
    /// FIX Bug#7: use GetIPStatistics() instead of GetIPv4Statistics() so
    /// adapters carrying only IPv6 traffic are also counted correctly.
    /// FIX Bug#2: no inner DispatcherQueue.TryEnqueue — we're already on UI thread.
    /// </summary>
    private void RefreshAdapters()
    {
        try
        {
            var ifaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                         && n.OperationalStatus    == OperationalStatus.Up)
                .ToList();

            var seenIds = new HashSet<string>();

            foreach (var ni in ifaces)
            {
                try
                {
                    // FIX Bug#7: GetIPStatistics() covers both IPv4 and IPv6 traffic
                    var stats = ni.GetIPStatistics();
                    long sent = stats.BytesSent;
                    long recv = stats.BytesReceived;

                    double upRate = 0, downRate = 0;
                    long totSent = 0, totRecv = 0;

                    if (_adapterSnapshots.TryGetValue(ni.Id, out var snap))
                    {
                        upRate   = Math.Max(0, sent - snap.prevSent);
                        downRate = Math.Max(0, recv - snap.prevRecv);
                        totSent  = snap.totalSent + (long)upRate;
                        totRecv  = snap.totalRecv + (long)downRate;
                    }
                    _adapterSnapshots[ni.Id] = (sent, recv, totSent, totRecv);

                    seenIds.Add(ni.Id);

                    // Find existing item or create new one
                    var existing = _adapterStats.FirstOrDefault(a => a.Id == ni.Id);
                    if (existing == null)
                    {
                        _adapterStats.Add(new AdapterStats
                        {
                            Id          = ni.Id,
                            Name        = ni.Name,
                            Description = ni.Description,
                            UpSpeed     = $"↑ {FormatSpeed(upRate)}",
                            DownSpeed   = $"↓ {FormatSpeed(downRate)}",
                            TotalSent   = FormatSize(totSent),
                            TotalRecv   = FormatSize(totRecv),
                            UpSpeedRaw  = upRate,
                            DownSpeedRaw= downRate,
                        });
                    }
                    else
                    {
                        // Update in-place — ObservableObject raises PropertyChanged
                        existing.UpSpeed      = $"↑ {FormatSpeed(upRate)}";
                        existing.DownSpeed    = $"↓ {FormatSpeed(downRate)}";
                        existing.TotalSent    = FormatSize(totSent);
                        existing.TotalRecv    = FormatSize(totRecv);
                        existing.UpSpeedRaw   = upRate;
                        existing.DownSpeedRaw = downRate;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Monitor] Adapter read error: {ex.Message}");
                    // Continue loop — don't let one bad adapter kill all monitoring
                }
            }

            // Remove adapters that went down
            for (int i = _adapterStats.Count - 1; i >= 0; i--)
            {
                if (!seenIds.Contains(_adapterStats[i].Id))
                {
                    string removedId = _adapterStats[i].Id;
                    if (_adapterGraphElements.TryGetValue(removedId, out var elements))
                    {
                        foreach (var el in elements)
                        {
                            if (BandwidthCanvas.Children.Contains(el))
                            {
                                BandwidthCanvas.Children.Remove(el);
                            }
                        }
                        _adapterGraphElements.Remove(removedId);
                    }
                    _adapterStats.RemoveAt(i);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Monitor] Enumeration error: {ex.Message}");
            DispatcherQueue?.TryEnqueue(() =>
            {
                AdapterCountBadge.Text = "Error reading adapters";
            });
        }
    }

    // ── Section badges ────────────────────────────────────────────────────────
    private void UpdateSectionBadges()
    {
        AdapterCountBadge.Text    = $"{_adapterStats.Count} adapter{(_adapterStats.Count == 1 ? "" : "s")} up";
        ProcessCountBadge.Text    = $"{(_vm?.FilteredProcesses?.Count ?? 0)} processes";
    }

    // ── Controls ──────────────────────────────────────────────────────────────
    private void OnIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        int secs = IntervalCombo.SelectedIndex switch
        {
            1 => 2,
            2 => 5,
            _ => 1
        };
        _timer.Interval = TimeSpan.FromSeconds(secs);
    }

    private void OnPauseToggle(object sender, RoutedEventArgs e)
    {
        if (PauseBtn.IsChecked == true)
        {
            _timer.Stop();
            PauseIcon.Glyph   = "\uE768";
            PauseBtnText.Text = "Resume";
            PulseDot.Opacity  = 0.15;
        }
        else
        {
            _timer.Start();
            PauseIcon.Glyph   = "\uE769";
            PauseBtnText.Text = "Pause";
        }
    }

    // FIX Bug#5: reset peak values on demand
    private void OnResetPeak(object sender, RoutedEventArgs e)
    {
        _peakUp = _vm?.GlobalUploadSpeed ?? 0;
        _peakDown = _vm?.GlobalDownloadSpeed ?? 0;
        HeroUploadPeak.Text   = $"Peak: {FormatSpeed(_peakUp)}";
        HeroDownloadPeak.Text = $"Peak: {FormatSpeed(_peakDown)}";
    }

    // ── Helpers ───────────────────────────────────────────────────────────────
    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1_048_576) return $"{bytesPerSec / 1_048_576:F1} MB/s";
        if (bytesPerSec >= 1_024)    return $"{bytesPerSec / 1_024:F1} KB/s";
        return $"{bytesPerSec:F0} B/s";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1_073_741_824) return $"{bytes / 1_073_741_824.0:F2} GB";
        if (bytes >= 1_048_576)     return $"{bytes / 1_048_576.0:F1} MB";
        if (bytes >= 1_024)         return $"{bytes / 1_024.0:F1} KB";
        return $"{bytes} B";
    }
}
