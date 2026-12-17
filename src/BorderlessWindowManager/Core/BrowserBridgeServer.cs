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
    private readonly int _port;
    private readonly ConcurrentDictionary<Guid, WebSocket> _clients = new();
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptLoopTask;

    public event Action<int>? ClientCountChanged;
    public int ConnectedClientCount => _clients.Count;
    public int Port => _port;

    public BrowserBridgeServer(int port = 47832)
    {
        _port = port;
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

            string? secKey = ExtractHeader(requestText, "Sec-WebSocket-Key");
            if (string.IsNullOrEmpty(secKey))
            {
                // Respond to simple HTTP health check
                byte[] httpResp = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                await stream.WriteAsync(httpResp, ct).ConfigureAwait(false);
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
            _clients[clientId] = ws;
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
            if (_clients.TryRemove(clientId, out _))
                ClientCountChanged?.Invoke(_clients.Count);
            ws?.Dispose();
            tcpClient.Dispose();
        }
    }

    public async Task<bool> SendCommandAsync(string command, string? windowTitle = null)
    {
        if (_clients.IsEmpty)
            return false;

        string payload = JsonSerializer.Serialize(new
        {
            cmd = command,
            windowTitle = windowTitle ?? string.Empty
        });

        bool anySent = false;
        foreach (var kvp in _clients)
        {
            if (kvp.Value.State == WebSocketState.Open)
            {
                try
                {
                    await SendRawAsync(kvp.Value, payload, CancellationToken.None).ConfigureAwait(false);
                    anySent = true;
                }
                catch
                {
                    _clients.TryRemove(kvp.Key, out _);
                }
            }
        }
        return anySent;
    }

    private static Task SendRawAsync(WebSocket ws, string text, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static async Task<string> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder();
        while (sb.Length < 16384)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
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

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var kvp in _clients)
        {
            try { kvp.Value.Dispose(); } catch { }
        }
        _clients.Clear();
        _cts?.Dispose();
    }
}
