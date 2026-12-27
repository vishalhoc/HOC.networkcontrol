using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Models;
using WinNetControl.Models;

namespace WinNetControl.Core;

// ── Current system-proxy state (read from registry) ──────────────────────────
public record ProxyStatus(bool Enabled, string Server, string Bypass, bool IsOurs);

public class HttpProxyService
{
    // ── WinInet P/Invoke ──────────────────────────────────────────────────────
    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(nint hInternet, int dwOption,
                                                 nint lpBuffer, int dwBufferLength);
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH          = 37;
    private const string RegKey =
        @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    // Dedicated high port (8899) avoids colliding with common dev servers on 8080.
    public const int ProxyPort = 8899;
    private const int LegacyProxyPort = 8080;

    private const int MaxRequests = 5000;

    // ── Fields ────────────────────────────────────────────────────────────────
    private ProxyServer?           _proxyServer;
    private ExplicitProxyEndPoint? _endpoint;
    private DispatcherQueue        _dispatcherQueue;
    private readonly ViewModels.MainViewModel _viewModel;
    private readonly ConcurrentDictionary<int, string> _capturePids = new();
    private readonly ConcurrentDictionary<string, byte> _captureNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, (string name, DateTime seenUtc)> _pidNameCache = new();
    private readonly ConcurrentDictionary<Guid, long> _requestStartTicks = new();
    private readonly ConcurrentDictionary<string, byte> _passthroughHosts = new(StringComparer.OrdinalIgnoreCase);
    private int _otherAppCount;

    public ObservableCollection<HttpRequestInfo> Requests { get; } = new();
    public bool IsRunning => _proxyServer?.ProxyRunning ?? false;
    public bool IsDecryptingSsl { get; private set; }
    public bool IsPaused { get; set; }
    public int  OpenWindowCount { get; set; }
    public int  OtherAppRequestCount => _otherAppCount;
    public string LastOtherAppName { get; private set; } = "";

    // ── Constructor ───────────────────────────────────────────────────────────
    public HttpProxyService(ViewModels.MainViewModel viewModel)
    {
        _viewModel       = viewModel;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        // Auto-heal on startup: if Windows proxy was left pointing at our port (current or legacy 8080), clear it immediately.
        var current = GetSystemProxyStatus();
        if (current.IsOurs)
        {
            System.Diagnostics.Debug.WriteLine("[Proxy] Found stale proxy on startup — clearing.");
            ForceRestoreSystemProxy();
        }

        // Guarantee cleanup even if app exits unexpectedly
        AppDomain.CurrentDomain.ProcessExit += (_, __) => ForceRestoreSystemProxy();
    }

    // ── Thread-safe capture target sync (prevents CollectionModified crashes) ─
    public void SyncCaptureTargets(IEnumerable<ProcessNetworkInfo> processes)
    {
        _capturePids.Clear();
        _captureNames.Clear();
        foreach (var p in processes)
        {
            if (p.IsHttpCaptureEnabled)
            {
                if (p.ProcessId > 0) _capturePids[p.ProcessId] = p.ProcessName;
                if (!string.IsNullOrWhiteSpace(p.ProcessName)) _captureNames[p.ProcessName] = 1;
            }
        }
    }

    // ── Public API ────────────────────────────────────────────────────────────

    public void InstallCertificate()
    {
        var srv = EnsureServer();
        srv.CertificateManager.CreateRootCertificate(true);
        srv.CertificateManager.TrustRootCertificate(true);
    }

    public void UninstallCertificate()
    {
        var srv = EnsureServer();
        srv.CertificateManager.RemoveTrustedRootCertificate();
    }

    /// <summary>Checks whether Titanium's root CA is installed & trusted by Windows.</summary>
    public bool IsRootCertificateTrusted()
    {
        try
        {
            using var store = new System.Security.Cryptography.X509Certificates.X509Store(
                System.Security.Cryptography.X509Certificates.StoreName.Root,
                System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser);
            store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
            bool found = store.Certificates.Cast<System.Security.Cryptography.X509Certificates.X509Certificate2>()
                .Any(c => c.Subject.Contains("Titanium Root", StringComparison.OrdinalIgnoreCase));
            if (found) return true;
        }
        catch { }

        try
        {
            using var store = new System.Security.Cryptography.X509Certificates.X509Store(
                System.Security.Cryptography.X509Certificates.StoreName.Root,
                System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);
            store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
            return store.Certificates.Cast<System.Security.Cryptography.X509Certificates.X509Certificate2>()
                .Any(c => c.Subject.Contains("Titanium Root", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public void Start(bool setSystemProxy)
    {
        SyncCaptureTargets(_viewModel.Processes);

        if (_proxyServer?.ProxyRunning == true)
        {
            if (setSystemProxy) SetSystemProxyDirect(true, ProxyPort);
            return;
        }

        // Only decrypt HTTPS if the root certificate is ACTUALLY trusted!
        // Without a trusted cert, MITM breaks TLS on EVERY app and kills the internet.
        bool decryptSsl = IsRootCertificateTrusted();
        IsDecryptingSsl = decryptSsl;

        _proxyServer = new ProxyServer();
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread() ?? _dispatcherQueue;

        // Bind strictly to loopback so external LAN devices cannot relay through us
        _endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, ProxyPort, decryptSsl);
        // Always attach BeforeTunnelConnectRequest:
        // - When root cert isn't trusted: safe pass-through for ALL HTTPS hosts.
        // - When root cert IS trusted: still pass through pinned/failed hosts so games/clients don't break!
        _endpoint.BeforeTunnelConnectRequest += OnTunnelConnect;
        _proxyServer.AddEndPoint(_endpoint);
        _proxyServer.BeforeRequest += OnRequest;
        _proxyServer.BeforeResponse += OnResponse;
        _proxyServer.ExceptionFunc = ex =>
        {
            System.Diagnostics.Debug.WriteLine($"[Proxy] {ex?.Message}");
        };
        _otherAppCount = 0;
        LastOtherAppName = "";

        try
        {
            _proxyServer.Start();
        }
        catch
        {
            // Never set system proxy if the listener failed to start!
            _proxyServer = null;
            ForceRestoreSystemProxy();
            throw;
        }

        if (setSystemProxy && _proxyServer.ProxyRunning)
        {
            SetSystemProxyDirect(true, ProxyPort);
        }
    }

    public void Stop()
    {
        var srv = _proxyServer;
        var ep = _endpoint;
        _proxyServer = null;
        _endpoint = null;
        try
        {
            if (ep != null)
            {
                try { ep.BeforeTunnelConnectRequest -= OnTunnelConnect; } catch { }
            }
            if (srv != null)
            {
                srv.BeforeRequest  -= OnRequest;
                srv.BeforeResponse -= OnResponse;
                try { srv.RestoreOriginalProxySettings(); } catch { }
                try { srv.Stop(); } catch { }
                try { srv.Dispose(); } catch { }
            }
        }
        catch { }
        finally
        {
            // Guaranteed fallback — always clear Windows system proxy immediately
            ForceRestoreSystemProxy();
            IsDecryptingSsl = false;
        }
    }

    // ── Read live system proxy state ──────────────────────────────────────────
    public static ProxyStatus GetSystemProxyStatus()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey);
            if (key == null) return new ProxyStatus(false, "", "", false);

            bool   enabled = ((int?)key.GetValue("ProxyEnable") ?? 0) != 0;
            string server  = (key.GetValue("ProxyServer") as string) ?? "";
            string bypass  = (key.GetValue("ProxyOverride") as string) ?? "";
            bool   isOurs  = IsOurProxyString(server);
            return new ProxyStatus(enabled, server, bypass, isOurs);
        }
        catch { return new ProxyStatus(false, "", "", false); }
    }

    private static bool IsOurProxyString(string server)
        => !string.IsNullOrEmpty(server)
           && (server.Contains($":{ProxyPort}", StringComparison.Ordinal)
            || server.Contains($":{LegacyProxyPort}", StringComparison.Ordinal));

    // ── Force-clear system proxy via registry (no Titanium dependency) ────────
    public static void ForceRestoreSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true);
            if (key == null) return;

            string server = (key.GetValue("ProxyServer") as string) ?? "";
            int enabled = (int?)key.GetValue("ProxyEnable") ?? 0;

            // Clear whenever pointing to our port (current or legacy) or dangling loopback proxy
            if (IsOurProxyString(server) || (enabled != 0 && server.StartsWith("127.0.0.1:", StringComparison.Ordinal)))
            {
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", "", RegistryValueKind.String);
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            }
        }
        catch { }
        finally
        {
            NotifyWinInet();
        }
    }

    /// <summary>Set / clear system proxy directly without going through Titanium.</summary>
    public static void SetSystemProxyDirect(bool enable, int port = ProxyPort)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegKey, writable: true);
            if (key == null) return;
            if (enable)
            {
                key.SetValue("ProxyServer", $"127.0.0.1:{port}", RegistryValueKind.String);
                key.SetValue("ProxyOverride", "localhost;127.0.0.1;<local>", RegistryValueKind.String);
                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            }
            else
            {
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", "", RegistryValueKind.String);
            }
        }
        catch { }
        finally
        {
            NotifyWinInet();
        }
    }

    private static void NotifyWinInet()
    {
        try
        {
            InternetSetOption(0, INTERNET_OPTION_SETTINGS_CHANGED, 0, 0);
            InternetSetOption(0, INTERNET_OPTION_REFRESH, 0, 0);
        }
        catch { }
    }

    // ── Pass-through HTTPS tunnel logger (safe when root cert isn't trusted or host is cert-pinned) ──
    private Task OnTunnelConnect(object sender, TunnelConnectSessionEventArgs e)
    {
        try
        {
            string rawHost = e.HttpClient.Request.Host ?? string.Empty;
            string cleanHost = StripDefaultPort(rawHost, 443);

            bool shouldPassThrough = !IsDecryptingSsl || IsPinnedOrBypassHost(cleanHost);
            e.DecryptSsl = !shouldPassThrough;

            if (!shouldPassThrough)
                return Task.CompletedTask; // Will be logged with full URL/headers in OnRequest after TLS decrypt

            if (IsPaused) return Task.CompletedTask;

            int pid = ResolveSessionPid(e.HttpClient.ProcessId?.Value ?? 0, e.ClientRemoteEndPoint?.Port ?? 0);

            string procName = "";
            if (_captureNames.Count > 0)
            {
                if (!ShouldCapture(pid, out procName))
                {
                    RecordOtherApp(pid);
                    return Task.CompletedTask;
                }
            }
            else
            {
                procName = ResolveProcessName(pid);
            }

            string reqHdr = FormatHeaders(e.HttpClient.Request.Headers);

            var req = new HttpRequestInfo
            {
                Id              = Guid.NewGuid(),
                Url             = $"https://{cleanHost}",
                Method          = "CONNECT",
                Host            = cleanHost,
                ProcessId       = pid,
                ProcessName     = procName,
                Timestamp       = DateTime.Now,
                StatusCode      = 200,
                IsPassThrough   = true,
                RequestHeaders  = reqHdr,
                ResponseHeaders = !IsDecryptingSsl
                    ? "(TLS pass-through — click 'Install Cert' to decrypt full URLs, status & headers)"
                    : "(TLS pass-through — host uses certificate pinning or was bypassed for stability)"
            };
            EnqueueRequest(req);
        }
        catch { }
        return Task.CompletedTask;
    }

    private bool IsPinnedOrBypassHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        if (_passthroughHosts.ContainsKey(host)) return true;
        // Common cert-pinned hosts that drop TLS when MITM-decrypted
        return host.EndsWith(".riotgames.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".riotcdn.net", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".leagueoflegends.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steampowered.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".steamserver.net", StringComparison.OrdinalIgnoreCase);
    }

    private void RecordOtherApp(int pid)
    {
        System.Threading.Interlocked.Increment(ref _otherAppCount);
        string n = ResolveProcessName(pid);
        if (!string.IsNullOrEmpty(n)) LastOtherAppName = n;
    }

    // ── Request handler ───────────────────────────────────────────────────────
    private Task OnRequest(object sender, SessionEventArgs e)
    {
        try
        {
            if (IsPaused) return Task.CompletedTask;

            int pid = ResolveSessionPid(e.HttpClient.ProcessId?.Value ?? 0, e.ClientRemoteEndPoint?.Port ?? 0);

            string procName = "";
            if (_captureNames.Count > 0)
            {
                if (!ShouldCapture(pid, out procName))
                {
                    RecordOtherApp(pid);
                    return Task.CompletedTask;
                }
            }
            else
            {
                procName = ResolveProcessName(pid);
            }

            string rawHost = e.HttpClient.Request.Host ?? string.Empty;
            string cleanHost = StripDefaultPort(rawHost, 443);
            cleanHost = StripDefaultPort(cleanHost, 80);

            var req = new HttpRequestInfo
            {
                Id             = Guid.NewGuid(),
                Url            = e.HttpClient.Request.Url    ?? string.Empty,
                Method         = e.HttpClient.Request.Method ?? string.Empty,
                Host           = cleanHost,
                ProcessId      = pid,
                ProcessName    = procName,
                Timestamp      = DateTime.Now,
                IsPassThrough  = false,
                RequestHeaders = FormatHeaders(e.HttpClient.Request.Headers)
            };
            _requestStartTicks[req.Id] = Environment.TickCount64;
            e.UserData = req;
            EnqueueRequest(req);
        }
        catch { }
        return Task.CompletedTask;
    }

    private void EnqueueRequest(HttpRequestInfo req)
    {
        _dispatcherQueue?.TryEnqueue(() =>
        {
            if (Requests.Count >= MaxRequests)
            {
                int remove = Requests.Count - MaxRequests + 1;
                for (int i = 0; i < remove; i++)
                    Requests.RemoveAt(0);
            }
            Requests.Add(req);
        });
    }

    private bool ShouldCapture(int pid, out string procName)
    {
        procName = "";
        if (pid > 0 && _capturePids.TryGetValue(pid, out var n))
        {
            procName = n;
            return true;
        }
        string resolved = ResolveProcessName(pid);
        if (!string.IsNullOrEmpty(resolved) && _captureNames.ContainsKey(resolved))
        {
            procName = resolved;
            if (pid > 0) _capturePids[pid] = resolved;
            return true;
        }
        return false;
    }

    private int ResolveSessionPid(int titaniumPid, int clientLocalPort)
    {
        if (titaniumPid > 0) return titaniumPid;
        if (clientLocalPort <= 0) return 0;

        // Fallback: query Windows TCP table directly for the socket connected to 127.0.0.1:ProxyPort
        try
        {
            int size = 0;
            NativeMethods.GetExtendedTcpTable(nint.Zero, ref size, false, 2 /* AF_INET */,
                (int)NativeMethods.TCP_TABLE_CLASS.TCP_TABLE_OWNER_PID_ALL);
            if (size <= 0) return 0;

            nint buf = Marshal.AllocHGlobal(size);
            try
            {
                if (NativeMethods.GetExtendedTcpTable(buf, ref size, false, 2,
                    (int)NativeMethods.TCP_TABLE_CLASS.TCP_TABLE_OWNER_PID_ALL) != 0)
                    return 0;

                int count = Marshal.ReadInt32(buf);
                int rowSize = Marshal.SizeOf<NativeMethods.MIB_TCPROW_OWNER_PID>();
                nint rowPtr = buf + 4;
                for (int i = 0; i < count; i++, rowPtr += rowSize)
                {
                    var row = Marshal.PtrToStructure<NativeMethods.MIB_TCPROW_OWNER_PID>(rowPtr);
                    int lport = (row.localPort[0] << 8) | row.localPort[1];
                    int rport = (row.remotePort[0] << 8) | row.remotePort[1];
                    if (lport == clientLocalPort && rport == ProxyPort && row.owningPid > 0)
                        return (int)row.owningPid;
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { }
        return 0;
    }

    private string ResolveProcessName(int pid)
    {
        if (pid <= 0) return "";
        if (_pidNameCache.TryGetValue(pid, out var cached)
            && (DateTime.UtcNow - cached.seenUtc).TotalSeconds < 30)
            return cached.name;

        try
        {
            string name = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
            _pidNameCache[pid] = (name, DateTime.UtcNow);
            if (_pidNameCache.Count > 512)
                _pidNameCache.Clear();
            return name;
        }
        catch
        {
            return "";
        }
    }

    private static string StripDefaultPort(string host, int defaultPort)
    {
        if (string.IsNullOrEmpty(host)) return string.Empty;
        string suffix = $":{defaultPort}";
        return host.EndsWith(suffix, StringComparison.Ordinal) ? host[..^suffix.Length] : host;
    }

    private static string FormatHeaders(Titanium.Web.Proxy.Http.HeaderCollection? headers)
    {
        if (headers == null) return string.Empty;
        var sb = new System.Text.StringBuilder();
        int count = 0;
        foreach (var h in headers)
        {
            sb.Append(h.Name).Append(": ").AppendLine(h.Value);
            if (++count >= 80) { sb.AppendLine("… (truncated)"); break; }
        }
        return sb.ToString().TrimEnd();
    }

    // ── Response handler ──────────────────────────────────────────────────────
    private Task OnResponse(object sender, SessionEventArgs e)
    {
        if (e.UserData is not HttpRequestInfo req) return Task.CompletedTask;
        try
        {
            int    code   = e.HttpClient.Response.StatusCode;
            long   size   = e.HttpClient.Response.ContentLength > 0
                            ? e.HttpClient.Response.ContentLength : 0;
            string ctype  = e.HttpClient.Response.ContentType ?? string.Empty;
            string rspHdr = FormatHeaders(e.HttpClient.Response.Headers);
            long   durMs  = 0;
            if (_requestStartTicks.TryRemove(req.Id, out long startTick))
                durMs = Math.Max(0, Environment.TickCount64 - startTick);

            _dispatcherQueue?.TryEnqueue(() =>
            {
                req.StatusCode      = code;
                req.ResponseSize    = size;
                req.ContentType     = ctype;
                req.DurationMs      = durMs;
                req.ResponseHeaders = rspHdr;
            });
        }
        catch { }
        return Task.CompletedTask;
    }

    private ProxyServer EnsureServer()
    {
        _proxyServer ??= new ProxyServer();
        return _proxyServer;
    }

    /// <summary>
    /// Starts HTTP Inspector on 127.0.0.1:8899 WITHOUT modifying the Windows system proxy,
    /// and relaunches a single app routed directly through the inspector proxy via
    /// --proxy-server (Chromium/Electron) + HTTP_PROXY/HTTPS_PROXY/ALL_PROXY env vars.
    /// </summary>
    public (bool ok, string message) LaunchAppThroughInspector(string appName, string appPath, bool closeExisting = false)
    {
        if (string.IsNullOrWhiteSpace(appPath) || !System.IO.File.Exists(appPath))
            return (false, $"Executable path not found for '{appName}'.");

        if (AdapterRoutingService.IsPackagedApp(appPath))
            return (false, $"'{appName}' is a Microsoft Store / MSIX app (WindowsApps) and cannot be launched with proxy flags. Use System Proxy or Capture Packets (Live) instead.");

        try
        {
            // Keep Windows system proxy completely untouched!
            Start(setSystemProxy: false);
        }
        catch (Exception ex)
        {
            return (false, $"Could not start inspector proxy on 127.0.0.1:{ProxyPort}: {ex.Message}");
        }

        if (closeExisting)
        {
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(appName))
                {
                    try { p.Kill(entireProcessTree: false); } catch { }
                }
                System.Threading.Thread.Sleep(600);
            }
            catch { }
        }

        try
        {
            string proxyUrl = $"http://127.0.0.1:{ProxyPort}";
            var psi = new System.Diagnostics.ProcessStartInfo(appPath)
            {
                UseShellExecute = false
            };

            string n = (appName ?? "").ToLowerInvariant();
            bool isChromiumOrElectron = AdapterRoutingService.IsProxyCapableApp(appName)
                || n.Contains("electron", StringComparison.OrdinalIgnoreCase)
                || n.Contains("riot client", StringComparison.OrdinalIgnoreCase)
                || n.Contains("steamwebhelper", StringComparison.OrdinalIgnoreCase)
                || n.Contains("teams", StringComparison.OrdinalIgnoreCase);

            if (isChromiumOrElectron)
            {
                psi.Arguments = $"--proxy-server=\"{proxyUrl}\" --proxy-bypass-list=\"<-loopback>\"";
            }

            psi.Environment["HTTP_PROXY"]  = proxyUrl;
            psi.Environment["HTTPS_PROXY"] = proxyUrl;
            psi.Environment["ALL_PROXY"]   = proxyUrl;
            // Clear NO_PROXY so local/custom HTTP traffic can be inspected when desired
            psi.Environment["NO_PROXY"]    = "";

            System.Diagnostics.Process.Start(psi);
            HistoryLogService.AddLog("HTTP Inspector Launch", appName, $"Per-app proxy {proxyUrl} (no system proxy)");
            return (true, $"Launched '{appName}' routed exclusively through {proxyUrl} (Windows system proxy untouched).");
        }
        catch (Exception ex)
        {
            return (false, $"Launch failed: {ex.Message}");
        }
    }
}
