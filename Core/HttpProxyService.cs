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

    // ── Fields ────────────────────────────────────────────────────────────────
    private ProxyServer?           _proxyServer;
    private ExplicitProxyEndPoint? _endpoint;
    private DispatcherQueue        _dispatcherQueue;
    private readonly ViewModels.MainViewModel _viewModel;
    private readonly ConcurrentDictionary<int, string> _capturePids = new();
    private readonly ConcurrentDictionary<string, byte> _captureNames = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<HttpRequestInfo> Requests { get; } = new();
    public bool IsRunning => _proxyServer?.ProxyRunning ?? false;
    public bool IsDecryptingSsl { get; private set; }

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
        if (!decryptSsl)
            _endpoint.BeforeTunnelConnectRequest += OnTunnelConnect;
        _proxyServer.AddEndPoint(_endpoint);
        _proxyServer.BeforeRequest += OnRequest;
        _proxyServer.BeforeResponse += OnResponse;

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

    // ── Pass-through HTTPS tunnel logger (safe when root cert isn't trusted) ──
    private Task OnTunnelConnect(object sender, TunnelConnectSessionEventArgs e)
    {
        try
        {
            e.DecryptSsl = false; // Pass-through TLS — internet keeps working 100%!
            int pid = 0;
            try { pid = e.HttpClient.ProcessId?.Value ?? 0; } catch { }

            if (_captureNames.Count > 0 && !ShouldCapture(pid, out _))
                return Task.CompletedTask;

            string procName = pid > 0 && _capturePids.TryGetValue(pid, out var pn) ? pn : "";
            var req = new HttpRequestInfo
            {
                Id          = Guid.NewGuid(),
                Url         = $"https://{e.HttpClient.Request.Host}",
                Method      = "CONNECT",
                Host        = e.HttpClient.Request.Host ?? string.Empty,
                ProcessId   = pid,
                ProcessName = procName,
                Timestamp   = DateTime.Now,
                StatusCode  = 200
            };
            _dispatcherQueue?.TryEnqueue(() => Requests.Add(req));
        }
        catch { }
        return Task.CompletedTask;
    }

    // ── Request handler ───────────────────────────────────────────────────────
    private Task OnRequest(object sender, SessionEventArgs e)
    {
        try
        {
            int pid = 0;
            try { pid = e.HttpClient.ProcessId?.Value ?? 0; } catch { }

            string procName = "";
            if (_captureNames.Count > 0 && !ShouldCapture(pid, out procName))
                return Task.CompletedTask;

            var req = new HttpRequestInfo
            {
                Id          = Guid.NewGuid(),
                Url         = e.HttpClient.Request.Url    ?? string.Empty,
                Method      = e.HttpClient.Request.Method ?? string.Empty,
                Host        = e.HttpClient.Request.Host   ?? string.Empty,
                ProcessId   = pid,
                ProcessName = procName,
                Timestamp   = DateTime.Now
            };
            e.UserData = req;
            _dispatcherQueue?.TryEnqueue(() => Requests.Add(req));
        }
        catch { }
        return Task.CompletedTask;
    }

    private bool ShouldCapture(int pid, out string procName)
    {
        procName = "";
        if (pid > 0 && _capturePids.TryGetValue(pid, out var n))
        {
            procName = n;
            return true;
        }
        if (pid > 0)
        {
            try
            {
                string name = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
                if (_captureNames.ContainsKey(name))
                {
                    procName = name;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    // ── Response handler ──────────────────────────────────────────────────────
    private Task OnResponse(object sender, SessionEventArgs e)
    {
        if (e.UserData is not HttpRequestInfo req) return Task.CompletedTask;
        try
        {
            int    code  = (int)e.HttpClient.Response.StatusCode;
            long   size  = e.HttpClient.Response.ContentLength > 0
                           ? e.HttpClient.Response.ContentLength : 0;
            string ctype = e.HttpClient.Response.ContentType ?? string.Empty;
            _dispatcherQueue?.TryEnqueue(() =>
            {
                req.StatusCode   = code;
                req.ResponseSize = size;
                req.ContentType  = ctype;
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
}
