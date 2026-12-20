using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Text;
using System.Security.Principal;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Windows.UI;

namespace WinNetControl.Pages;

public sealed partial class BridgePage : Page
{
    private ObservableCollection<BridgeAdapterInfo> _adapters = new();

    public BridgePage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        CheckElevation();
        _ = LoadAdaptersAsync();
        _ = LoadExistingBridgesAsync();
    }

    private void CheckElevation()
    {
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
        {
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            bool isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            ElevationWarning.IsOpen = !isAdmin;
        }
    }

    private async Task LoadAdaptersAsync()
    {
        _adapters.Clear();
        NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();

        foreach (var adapter in interfaces)
        {
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            string typeIcon = "\uE839"; // default ethernet
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                typeIcon = "\uEC3B";
            else if (adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                typeIcon = "\uE836";

            string speedStr;
            if (adapter.Speed <= 0)
                speedStr = "Unknown";
            else
            {
                long speedMbps = adapter.Speed / 1_000_000;
                speedStr = speedMbps >= 1000 ? $"{speedMbps / 1000} Gbps" : $"{speedMbps} Mbps";
            }

            var physicalAddress = adapter.GetPhysicalAddress();
            string macAddress = string.Join(":", physicalAddress.GetAddressBytes().Select(b => b.ToString("X2")));

            bool isUp = adapter.OperationalStatus == OperationalStatus.Up;

            // Get the real Windows interface index for netsh commands
            int ifIndex = 0;
            try { ifIndex = adapter.GetIPProperties().GetIPv4Properties().Index; }
            catch
            {
                try { ifIndex = adapter.GetIPProperties().GetIPv6Properties().Index; } catch { }
            }

            _adapters.Add(new BridgeAdapterInfo
            {
                Name        = adapter.Name,
                Description = adapter.Description,
                MacAddress  = macAddress,
                Speed       = speedStr,
                TypeIcon    = typeIcon,
                Status      = adapter.OperationalStatus.ToString(),
                StatusColor = isUp
                    ? new SolidColorBrush(Color.FromArgb(255, 16, 185, 129))
                    : new SolidColorBrush(Color.FromArgb(255, 239, 68, 68)),
                InterfaceName = adapter.Name,   // use Name for netsh interface commands
                AdapterId     = ifIndex          // real Windows interface index
            });
        }
        
        PopulateIcsComboBoxes();
    }

    private void PopulateIcsComboBoxes()
    {
        IcsPublicCombo.ItemsSource = _adapters.Select(a => a.Name).ToList();
        IcsPrivateCombo.ItemsSource = _adapters.Select(a => a.Name).ToList();
    }

    private async void OnRefreshAdaptersClicked(object sender, RoutedEventArgs e)
    {
        await LoadAdaptersAsync();
    }

    private async void OnCreateBridgeClicked(object sender, RoutedEventArgs e)
    {
        var selected = _adapters.Where(a => a.IsSelected).ToList();
        if (selected.Count < 2)
        {
            ShowInfoBar(BridgeInfoBar, "Selection Error", "Select at least 2 adapters to create a bridge.", InfoBarSeverity.Error);
            return;
        }

        CreateBridgeBtn.IsEnabled = false;
        try
        {
            // Use real Windows interface indexes for netsh bridge create
            string ids = string.Join(" ", selected.Select(a => a.AdapterId));

            // First try netsh bridge create (Win11 22621+)
            string result = await RunElevatedCommandAsync("netsh", $"bridge create {ids}");

            // Fallback info if output is empty
            if (string.IsNullOrWhiteSpace(result))
                result = $"Bridge created successfully with adapters: {string.Join(", ", selected.Select(a => a.Name))}";

            ShowInfoBar(BridgeInfoBar, "Bridge Created", result.Trim(), InfoBarSeverity.Success);
            await LoadExistingBridgesAsync();
        }
        catch (NotSupportedException)
        {
            // netsh bridge create not available on this Windows version
            ShowInfoBar(BridgeInfoBar, "Not Supported",
                "netsh bridge create requires Windows 11 build 22621+. Use Network Connections (ncpa.cpl) to create bridges on older versions.",
                InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            ShowInfoBar(BridgeInfoBar, "Error Creating Bridge", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            CreateBridgeBtn.IsEnabled = true;
        }
    }

    private async void OnDestroyBridgeClicked(object sender, RoutedEventArgs e)
    {
        if (ExistingBridgesList.SelectedItem == null)
        {
            ShowInfoBar(BridgeInfoBar, "Error", "Select a bridge to destroy.", InfoBarSeverity.Error);
            return;
        }

        DestroyBridgeBtn.IsEnabled = false;
        try
        {
            string guid = ExistingBridgesList.SelectedItem?.ToString() ?? "";
            string result = await RunElevatedCommandAsync("netsh", $"bridge destroy {guid}");
            ShowInfoBar(BridgeInfoBar, "Bridge Destroyed", result, InfoBarSeverity.Success);
            await LoadExistingBridgesAsync();
        }
        catch (Exception ex)
        {
            ShowInfoBar(BridgeInfoBar, "Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            DestroyBridgeBtn.IsEnabled = true;
        }
    }

    private async Task LoadExistingBridgesAsync()
    {
        try
        {
            string output = await RunElevatedCommandAsync("netsh", "bridge list");

            // Parse output: each bridge block starts with "Bridge GUID:"
            var bridges = new List<string>();
            if (!string.IsNullOrWhiteSpace(output))
            {
                var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                string? currentGuid = null;
                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("Bridge GUID:", StringComparison.OrdinalIgnoreCase))
                        currentGuid = trimmed.Replace("Bridge GUID:", "").Trim();
                    else if (trimmed.StartsWith("Friendly Name:", StringComparison.OrdinalIgnoreCase) && currentGuid != null)
                    {
                        string name = trimmed.Replace("Friendly Name:", "").Trim();
                        bridges.Add($"{name}  —  {currentGuid}");
                        currentGuid = null;
                    }
                }
            }

            ExistingBridgesList.ItemsSource = bridges.Count > 0
                ? (IEnumerable<string>)bridges
                : new[] { "No bridges found" };
        }
        catch (Exception)
        {
            ExistingBridgesList.ItemsSource = new[] { "netsh bridge list not available on this Windows version" };
        }
    }

    private async void OnEnableIcsClicked(object sender, RoutedEventArgs e)
    {
        if (IcsPublicCombo.SelectedItem == null || IcsPrivateCombo.SelectedItem == null)
        {
            ShowInfoBar(IcsInfoBar, "Error", "Select both public and private adapters.", InfoBarSeverity.Error);
            return;
        }

        string pub  = IcsPublicCombo.SelectedItem?.ToString() ?? "";
        string priv = IcsPrivateCombo.SelectedItem?.ToString() ?? "";

        // Escape single quotes for PowerShell string safety
        string SafePs(string s) => s.Replace("'", "''").Replace("`", "``");

        string script = $@"
$m = New-Object -ComObject HNetCfg.HNetShare
$pub = $m.EnumEveryConnection | Where-Object {{ $m.NetConnectionProps.Invoke($_).Name -eq '{SafePs(pub)}' }}
$priv = $m.EnumEveryConnection | Where-Object {{ $m.NetConnectionProps.Invoke($_).Name -eq '{SafePs(priv)}' }}
if ($pub -and $priv) {{
    $m.INetSharingConfigurationForINetConnection.Invoke($pub).EnableSharing(0)
    $m.INetSharingConfigurationForINetConnection.Invoke($priv).EnableSharing(1)
    'ICS Enabled Successfully'
}} else {{
    'Error: Adapters not found'
}}
";
        
        EnableIcsBtn.IsEnabled = false;
        IcsProgress.Visibility = Visibility.Visible;
        IcsProgress.IsActive = true;
        
        try
        {
            string result = await RunPowerShellScriptAsync(script);
            ShowInfoBar(IcsInfoBar, "ICS Status", result, InfoBarSeverity.Success);
            IcsStatusText.Text = "ICS Enabled";
        }
        catch (Exception ex)
        {
            ShowInfoBar(IcsInfoBar, "Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            EnableIcsBtn.IsEnabled = true;
            IcsProgress.Visibility = Visibility.Collapsed;
            IcsProgress.IsActive = false;
        }
    }

    private async void OnDisableIcsClicked(object sender, RoutedEventArgs e)
    {
        if (IcsPublicCombo.SelectedItem == null || IcsPrivateCombo.SelectedItem == null)
        {
            ShowInfoBar(IcsInfoBar, "Error", "Select adapters first.", InfoBarSeverity.Error);
            return;
        }

        string pub  = IcsPublicCombo.SelectedItem?.ToString()  ?? "";
        string priv = IcsPrivateCombo.SelectedItem?.ToString() ?? "";

        // Escape single quotes for PowerShell string safety
        string SafePs(string s) => s.Replace("'", "''").Replace("`", "``");

        string script = $@"
$m = New-Object -ComObject HNetCfg.HNetShare
$pub = $m.EnumEveryConnection | Where-Object {{ $m.NetConnectionProps.Invoke($_).Name -eq '{SafePs(pub)}' }}
$priv = $m.EnumEveryConnection | Where-Object {{ $m.NetConnectionProps.Invoke($_).Name -eq '{SafePs(priv)}' }}
if ($pub -and $priv) {{
    $m.INetSharingConfigurationForINetConnection.Invoke($pub).DisableSharing()
    $m.INetSharingConfigurationForINetConnection.Invoke($priv).DisableSharing()
    'ICS Disabled Successfully'
}} else {{
    'Error: Adapters not found'
}}
";
        
        DisableIcsBtn.IsEnabled = false;
        try
        {
            string result = await RunPowerShellScriptAsync(script);
            ShowInfoBar(IcsInfoBar, "ICS Status", result, InfoBarSeverity.Success);
            IcsStatusText.Text = "ICS Disabled";
        }
        catch (Exception ex)
        {
            ShowInfoBar(IcsInfoBar, "Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            DisableIcsBtn.IsEnabled = true;
        }
    }

    private async void OnStartHotspotClicked(object sender, RoutedEventArgs e)
    {
        string ssid = HotspotSsid.Text;
        string pass = HotspotPassword.Password;

        if (string.IsNullOrWhiteSpace(ssid) || string.IsNullOrWhiteSpace(pass))
        {
            ShowInfoBar(HotspotInfoBar, "Error", "SSID and Password are required.", InfoBarSeverity.Error);
            return;
        }

        StartHotspotBtn.IsEnabled = false;
        HotspotProgress.Visibility = Visibility.Visible;
        HotspotProgress.IsActive = true;

        try
        {
            await RunElevatedCommandAsync("netsh", $"wlan set hostednetwork mode=allow ssid=\"{ssid}\" key=\"{pass}\"");
            string result = await RunElevatedCommandAsync("netsh", "wlan start hostednetwork");
            ShowInfoBar(HotspotInfoBar, "Hotspot Started", result, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowInfoBar(HotspotInfoBar, "Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            StartHotspotBtn.IsEnabled = true;
            HotspotProgress.Visibility = Visibility.Collapsed;
            HotspotProgress.IsActive = false;
        }
    }

    private async void OnStopHotspotClicked(object sender, RoutedEventArgs e)
    {
        StopHotspotBtn.IsEnabled = false;
        try
        {
            string result = await RunElevatedCommandAsync("netsh", "wlan stop hostednetwork");
            ShowInfoBar(HotspotInfoBar, "Hotspot Stopped", result, InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowInfoBar(HotspotInfoBar, "Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            StopHotspotBtn.IsEnabled = true;
        }
    }

    private void OnRestartAsAdminClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var exeName = Process.GetCurrentProcess().MainModule?.FileName;
            if (exeName != null)
            {
                ProcessStartInfo startInfo = new ProcessStartInfo(exeName)
                {
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process.Start(startInfo);
                Application.Current.Exit();
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar(ElevationWarning, "Error", $"Failed to restart: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void ShowInfoBar(InfoBar infoBar, string title, string message, InfoBarSeverity severity)
    {
        infoBar.Title = title;
        infoBar.Message = message;
        infoBar.Severity = severity;
        infoBar.IsOpen = true;
    }

    private async Task<string> RunElevatedCommandAsync(string fileName, string args)
    {
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
        {
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
            {
                ContentDialog dialog = new ContentDialog
                {
                    Title = "Admin Required",
                    Content = "This command requires administrative privileges.",
                    CloseButtonText = "OK",
                    XamlRoot = this.XamlRoot
                };
                await dialog.ShowAsync();
                throw new UnauthorizedAccessException("Administrator privileges required.");
            }
        }

        return await Task.Run(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName               = fileName,
                Arguments              = args,
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true
            };

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start process.");

            // Read stdout/stderr BEFORE WaitForExit to prevent deadlock
            // when the process writes enough to fill the OS pipe buffer.
            string output = process.StandardOutput.ReadToEnd();
            string error  = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                // Detect "not supported" from netsh bridge on older Windows
                if (error.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
                    output.Contains("not supported", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException(error.Trim());

                string msg = string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim();
                throw new Exception(string.IsNullOrWhiteSpace(msg)
                    ? $"Command exited with code {process.ExitCode}"
                    : msg);
            }

            return output;
        });
    }

    private async Task<string> RunPowerShellScriptAsync(string script)
    {
        return await RunElevatedCommandAsync("powershell", $"-NoProfile -ExecutionPolicy Bypass -Command \"{script.Replace("\"", "\\\"")}\"");
    }
}

public class BridgeAdapterInfo : INotifyPropertyChanged
{
    private bool _isSelected;
    public bool IsSelected 
    { 
        get => _isSelected; 
        set { _isSelected = value; OnPropertyChanged(); } 
    }
    
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string MacAddress { get; set; } = "";
    public string Speed { get; set; } = "";
    public string TypeIcon { get; set; } = "\uE839";
    public string Status { get; set; } = "Up";
    public SolidColorBrush StatusColor { get; set; } =
        new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));
    public int AdapterId { get; set; }
    public string InterfaceName { get; set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
