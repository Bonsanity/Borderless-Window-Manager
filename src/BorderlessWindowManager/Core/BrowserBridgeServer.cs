using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BorderlessWindowManager.Core;

public sealed class BrowserBridgeServer : IDisposable
{
    private static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultSendTimeout = TimeSpan.FromSeconds(2);

    private sealed class ClientEntry
    {
        public WebSocket Socket { get; }
        public TcpClient TcpClient { get; }

        public ClientEntry(WebSocket socket, TcpClient tcpClient)
        {
            Socket = socket;
            TcpClient = tcpClient;
        }
    }

    private readonly int _port;
    private readonly TimeSpan _handshakeTimeout;
    private readonly TimeSpan _sendTimeout;
    private readonly ConcurrentDictionary<Guid, ClientEntry> _clients = new();
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptLoopTask;

    internal Func<string, string?, Task<bool>>? SendCommandOverrideForTest { get; set; }

    public event Action<int>? ClientCountChanged;
    public int ConnectedClientCount => _clients.Count;
    public int Port => _port;

    public BrowserBridgeServer(int port = 47832)
        : this(port, DefaultHandshakeTimeout, DefaultSendTimeout)
    {
    }

    internal BrowserBridgeServer(int port, TimeSpan handshakeTimeout, TimeSpan sendTimeout)
    {
        _port = port;
        _handshakeTimeout = handshakeTimeout;
        _sendTimeout = sendTimeout;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var tcpClient = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(tcpClient, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                    await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcpClient, CancellationToken ct)
    {
        Guid clientId = Guid.NewGuid();
        WebSocket? ws = null;
        try
        {
            using var stream = tcpClient.GetStream();
            string requestText = await ReadHttpHeaderAsync(stream, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(requestText))
                return;

            string? origin = ExtractHeader(requestText, "Origin");
            if (!IsAllowedOrigin(origin))
            {
                byte[] forbidden = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 403 Forbidden\r\nContent-Type: text/plain\r\nContent-Length: 16\r\nConnection: close\r\n\r\nForbidden Origin");
                await stream.WriteAsync(forbidden, ct).ConfigureAwait(false);
                return;
            }

            string? secKey = ExtractHeader(requestText, "Sec-WebSocket-Key");
            string? upgrade = ExtractHeader(requestText, "Upgrade");
            if (string.IsNullOrEmpty(secKey) || !string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase))
            {
                byte[] badReq = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 400 Bad Request\r\nContent-Type: text/plain\r\nContent-Length: 11\r\nConnection: close\r\n\r\nBad Request");
                await stream.WriteAsync(badReq, ct).ConfigureAwait(false);
                return;
            }

            string acceptKey = ComputeWebSocketAccept(secKey);
            string handshake =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Connection: Upgrade\r\n" +
                "Upgrade: websocket\r\n" +
                $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

            byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
            await stream.WriteAsync(handshakeBytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);

            ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(25));
            _clients[clientId] = new ClientEntry(ws, tcpClient);
            ClientCountChanged?.Invoke(_clients.Count);

            var buffer = new byte[4096];
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    string msg = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    if (msg.Contains("\"ping\"", StringComparison.Ordinal))
                    {
                        await SendRawAsync(ws, "{\"cmd\":\"pong\"}", ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch
        {
            // Client disconnected or invalid request
        }
        finally
        {
            RemoveClient(clientId);
            ws?.Dispose();
            tcpClient.Dispose();
        }
    }

    private void RemoveClient(Guid clientId)
    {
        if (_clients.TryRemove(clientId, out var entry))
        {
            ClientCountChanged?.Invoke(_clients.Count);
            try { entry.Socket.Abort(); } catch { }
            try { entry.TcpClient.Dispose(); } catch { }
        }
    }

    public async Task<bool> SendCommandAsync(string command, string? windowTitle = null)
    {
        if (SendCommandOverrideForTest != null)
            return await SendCommandOverrideForTest(command, windowTitle).ConfigureAwait(false);

        if (_clients.IsEmpty)
            return false;

        string payload = JsonSerializer.Serialize(new
        {
            cmd = command,
            windowTitle = windowTitle ?? string.Empty
        });

        CancellationToken serverCt;
        try
        {
            serverCt = _cts?.Token ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        var snapshot = _clients.ToArray();
        if (snapshot.Length == 0)
            return false;

        var tasks = snapshot.Select(kvp => SendToClientAsync(kvp.Key, kvp.Value, payload, serverCt));
        bool[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Any(sent => sent);
    }

    private async Task<bool> SendToClientAsync(Guid clientId, ClientEntry entry, string payload, CancellationToken serverCt)
    {
        if (entry.Socket.State != WebSocketState.Open)
        {
            RemoveClient(clientId);
            return false;
        }

        try
        {
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            sendCts.CancelAfter(_sendTimeout);
            await SendRawAsync(entry.Socket, payload, sendCts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            RemoveClient(clientId);
            return false;
        }
    }

    private static Task SendRawAsync(WebSocket ws, string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private async Task<string> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(_handshakeTimeout);

        var buffer = new byte[4096];
        var sb = new StringBuilder();
        while (sb.Length < 16384)
        {
            int read = await stream.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
            if (read == 0) break;
            sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }
        return sb.ToString();
    }

    private static string? ExtractHeader(string rawHeaders, string headerName)
    {
        var lines = rawHeaders.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (string line in lines)
        {
            int idx = line.IndexOf(':');
            if (idx > 0 && line[..idx].Trim().Equals(headerName, StringComparison.OrdinalIgnoreCase))
                return line[(idx + 1)..].Trim();
        }
        return null;
    }

    private static string ComputeWebSocketAccept(string secKey)
    {
        const string magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(secKey + magic));
        return Convert.ToBase64String(hash);
    }

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
            return false;

        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Port != -1)
            return false;

        if (uri.AbsolutePath is not ("" or "/") || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        if (uri.Scheme.Equals("chrome-extension", StringComparison.OrdinalIgnoreCase))
        {
            return uri.Host.Length == 32 && uri.Host.All(c => c is >= 'a' and <= 'p' or >= 'A' and <= 'P');
        }

        if (uri.Scheme.Equals("extension", StringComparison.OrdinalIgnoreCase))
        {
            return uri.Host.Length > 0 && uri.Host.Length <= 64 &&
                   uri.Host.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        }

        return false;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var kvp in _clients)
        {
            try { kvp.Value.Socket.Dispose(); } catch { }
            try { kvp.Value.TcpClient.Dispose(); } catch { }
        }
        _clients.Clear();
        _cts?.Dispose();
    }
}
