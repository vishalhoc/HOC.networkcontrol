using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WinNetControl.Core;

/// <summary>
/// Lightweight local HTTP / HTTPS CONNECT tunnel proxy that forces EVERY outbound
/// connection through a specific Windows network adapter using BOTH:
///   1. socket.Bind(adapterIPv4)
///   2. setsockopt(IPPROTO_IP, IP_UNICAST_IF, htonl(interfaceIndex))
/// This guarantees kernel-level per-app adapter routing even while another adapter
/// remains the Windows system default — with ZERO DLL injection and ZERO TLS certs.
/// </summary>
public static class AdapterProxyService
{
    private sealed class BoundProxyInstance : IDisposable
    {
        public string AdapterName { get; }
        public IPAddress BindIp { get; }
        public int InterfaceIndex { get; }
        public int Port { get; }
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public BoundProxyInstance(string adapterName, IPAddress bindIp, int ifIndex, int port)
        {
            AdapterName = adapterName;
            BindIp = bindIp;
            InterfaceIndex = ifIndex;
            Port = port;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start(64);
            _ = AcceptLoopAsync(_cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch { }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.NoDelay = true;
                try
                {
                    using var clientStream = client.GetStream();
                    string? requestHeader = await ReadHeaderAsync(clientStream, ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(requestHeader)) return;

                    var lines = requestHeader.Split("\r\n", StringSplitOptions.None);
                    var firstParts = lines[0].Split(' ');
                    if (firstParts.Length < 2) return;

                    string method = firstParts[0].ToUpperInvariant();
                    string target = firstParts[1];

                    if (method == "CONNECT")
                    {
                        // HTTPS / WSS raw TCP tunnel (no TLS interception, zero cert issues!)
                        if (!TryParseHostPort(target, 443, out string host, out int port))
                        {
                            await SendErrorAsync(clientStream, "400 Bad Request").ConfigureAwait(false);
                            return;
                        }

                        using var remote = await ConnectBoundAsync(host, port, ct).ConfigureAwait(false);
                        if (remote == null)
                        {
                            await SendErrorAsync(clientStream, "502 Bad Gateway").ConfigureAwait(false);
                            return;
                        }

                        byte[] okBytes = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                        await clientStream.WriteAsync(okBytes, ct).ConfigureAwait(false);
                        await clientStream.FlushAsync(ct).ConfigureAwait(false);

                        using var remoteStream = remote.GetStream();
                        await Task.WhenAny(
                            RelayAsync(clientStream, remoteStream, ct),
                            RelayAsync(remoteStream, clientStream, ct)
                        ).ConfigureAwait(false);
                    }
                    else
                    {
                        // Plain HTTP proxy request
                        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
                        {
                            await SendErrorAsync(clientStream, "400 Bad Request").ConfigureAwait(false);
                            return;
                        }

                        int port = uri.Port > 0 ? uri.Port : 80;
                        using var remote = await ConnectBoundAsync(uri.Host, port, ct).ConfigureAwait(false);
                        if (remote == null)
                        {
                            await SendErrorAsync(clientStream, "502 Bad Gateway").ConfigureAwait(false);
                            return;
                        }

                        // Rewrite request-target from absolute URI to origin-form path
                        var sb = new StringBuilder();
                        sb.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(firstParts.Length >= 3 ? firstParts[2] : "HTTP/1.1").Append("\r\n");
                        for (int i = 1; i < lines.Length; i++)
                        {
                            if (lines[i].Length == 0) continue;
                            if (lines[i].StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                            sb.Append(lines[i]).Append("\r\n");
                        }
                        sb.Append("\r\n");

                        using var remoteStream = remote.GetStream();
                        byte[] fwdHeader = Encoding.ASCII.GetBytes(sb.ToString());
                        await remoteStream.WriteAsync(fwdHeader, ct).ConfigureAwait(false);
                        await remoteStream.FlushAsync(ct).ConfigureAwait(false);

                        await Task.WhenAny(
                            RelayAsync(clientStream, remoteStream, ct),
                            RelayAsync(remoteStream, clientStream, ct)
                        ).ConfigureAwait(false);
                    }
                }
                catch { }
            }
        }

        private async Task<TcpClient?> ConnectBoundAsync(string host, int port, CancellationToken ct)
        {
            try
            {
                IPAddress? destIp = null;
                if (IPAddress.TryParse(host, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
                {
                    destIp = parsed;
                }
                else
                {
                    var addrs = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
                    destIp = addrs.FirstOrDefault();
                }
                if (destIp == null) return null;

                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    // Force packet egress through this exact adapter at kernel level (IP_UNICAST_IF = 31)
                    if (InterfaceIndex > 0)
                    {
                        int ifIndexNetOrder = IPAddress.HostToNetworkOrder(InterfaceIndex);
                        byte[] opt = BitConverter.GetBytes(ifIndexNetOrder);
                        try { sock.SetRawSocketOption(0 /* IPPROTO_IP */, 31 /* IP_UNICAST_IF */, opt); } catch { }
                    }

                    // Also bind local source IP to this adapter's IPv4 address
                    sock.Bind(new IPEndPoint(BindIp, 0));

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await sock.ConnectAsync(new IPEndPoint(destIp, port), timeoutCts.Token).ConfigureAwait(false);
                    return new TcpClient { Client = sock };
                }
                catch
                {
                    sock.Dispose();
                    return null;
                }
            }
            catch { return null; }
        }

        private static async Task<string?> ReadHeaderAsync(NetworkStream stream, CancellationToken ct)
        {
            var buf = new byte[1];
            var ms = new MemoryStream(512);
            int state = 0;
            while (ms.Length < 16384)
            {
                int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0) return null;
                byte b = buf[0];
                ms.WriteByte(b);
                if (state == 0 && b == '\r') state = 1;
                else if (state == 1 && b == '\n') state = 2;
                else if (state == 2 && b == '\r') state = 3;
                else if (state == 3 && b == '\n') break;
                else state = (b == '\r') ? 1 : 0;
            }
            return Encoding.ASCII.GetString(ms.ToArray());
        }

        private static async Task RelayAsync(Stream src, Stream dst, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int read = await src.ReadAsync(buffer.AsMemory(0, 32768), ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static Task SendErrorAsync(NetworkStream stream, string status)
        {
            byte[] b = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n\r\n");
            return stream.WriteAsync(b).AsTask();
        }

        private static bool TryParseHostPort(string target, int defaultPort, out string host, out int port)
        {
            host = "";
            port = defaultPort;
            int idx = target.LastIndexOf(':');
            if (idx > 0 && int.TryParse(target[(idx + 1)..], out int p))
            {
                host = target[..idx].Trim('[', ']');
                port = p;
                return !string.IsNullOrEmpty(host);
            }
            host = target.Trim('[', ']');
            return !string.IsNullOrEmpty(host);
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }

    private static readonly ConcurrentDictionary<string, BoundProxyInstance> _proxies =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Ensures a local loopback HTTP/CONNECT proxy bound strictly to <paramref name="adapterName"/>
    /// is running, and returns its localhost port.
    /// </summary>
    public static (bool ok, int port, string error) EnsureProxyForAdapter(string adapterName)
    {
        var adapter = AdapterRoutingService.GetActiveAdapters()
            .FirstOrDefault(a => string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase));
        if (adapter == null)
            return (false, 0, $"Adapter '{adapterName}' is not connected.");
        if (!IPAddress.TryParse(adapter.IPv4, out var bindIp) || bindIp.AddressFamily != AddressFamily.InterNetwork)
            return (false, 0, $"Adapter '{adapterName}' has no valid IPv4 address.");

        if (_proxies.TryGetValue(adapter.Name, out var existing))
        {
            if (existing.BindIp.Equals(bindIp) && existing.InterfaceIndex == adapter.InterfaceIndex)
                return (true, existing.Port, "");
            existing.Dispose();
            _proxies.TryRemove(adapter.Name, out _);
        }

        // Allocate an available ephemeral loopback port deterministically
        int port = 48100 + Math.Abs(adapter.InterfaceIndex % 500);
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                var inst = new BoundProxyInstance(adapter.Name, bindIp, adapter.InterfaceIndex, port + attempt);
                _proxies[adapter.Name] = inst;
                return (true, inst.Port, "");
            }
            catch (SocketException) { }
        }
        return (false, 0, $"Could not bind a local proxy port for '{adapterName}'.");
    }

    public static bool IsProxyRunningForAdapter(string adapterName)
        => !string.IsNullOrWhiteSpace(adapterName) && _proxies.ContainsKey(adapterName);

    public static int GetProxyPortForAdapter(string adapterName)
        => !string.IsNullOrWhiteSpace(adapterName) && _proxies.TryGetValue(adapterName, out var inst)
            ? inst.Port : 0;

    public static void StopAll()
    {
        foreach (var kv in _proxies)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _proxies.Clear();
    }
}
