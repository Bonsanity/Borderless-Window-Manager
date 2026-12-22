using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BorderlessWindowManager.Core;

public sealed class BrowserBridgeServer : IDisposable
{
    public const int DefaultPort = 47832;
    private const int MaxClients = 16;
    private const int MaxTabsPerClient = 256;
    private const int MaxIncomingMessageBytes = 64 * 1024;

    private readonly record struct RegisteredTab(int WindowId, string Title);

    private sealed class ClientEntry
    {
        private readonly object _tabsLock = new();
        private string _browser = string.Empty;
        private RegisteredTab[] _tabs = [];

        public WebSocket Socket { get; }

        public ClientEntry(WebSocket socket) => Socket = socket;

        public void UpdateTabs(string browser, RegisteredTab[] tabs)
        {
            lock (_tabsLock)
            {
                _browser = browser;
                _tabs = tabs;
            }
        }

        public int? FindMatchingWindowId(string normalizedWindowTitle, string? browserHint)
        {
            string browser;
            RegisteredTab[] tabs;
            lock (_tabsLock)
            {
                browser = _browser;
                tabs = _tabs;
            }

            if (browserHint != null &&
                !string.IsNullOrEmpty(browser) &&
                !browser.Equals(browserHint, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            int? bestWindowId = null;
            int bestTitleLength = -1;
            foreach (var tab in tabs)
            {
                if (!string.IsNullOrWhiteSpace(tab.Title) &&
                    tab.Title.Length > bestTitleLength &&
                    normalizedWindowTitle.Contains(tab.Title, StringComparison.OrdinalIgnoreCase))
                {
                    bestTitleLength = tab.Title.Length;
                    bestWindowId = tab.WindowId;
                }
            }
            return bestWindowId;
        }
    }

    private readonly int _port;
    private readonly string _authToken;
    private readonly bool _shouldProvisionToken;
    private readonly ConcurrentDictionary<Guid, ClientEntry> _clients = new();
    private readonly object _clientCapLock = new();
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private Task? _acceptLoopTask;

    public event Action<int>? ClientCountChanged;
    public int ConnectedClientCount => _clients.Count;
    public int Port => _port;
    public string AuthToken => _authToken;

    public BrowserBridgeServer(int port = DefaultPort, string? authToken = null)
    {
        _port = port;
        if (!string.IsNullOrWhiteSpace(authToken))
        {
            _authToken = authToken.Trim();
            _shouldProvisionToken = false;
        }
        else if (port == DefaultPort)
        {
            _authToken = LoadOrCreateUserToken();
            _shouldProvisionToken = true;
        }
        else
        {
            _authToken = GenerateToken();
            _shouldProvisionToken = false;
        }
    }

    public void Start()
    {
        if (_cts != null) return;
        if (_shouldProvisionToken)
            ProvisionExtensionToken(_authToken);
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
                await WriteHttpResponseAsync(stream, "403 Forbidden", "Forbidden Origin", ct).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorizedRequest(requestText))
            {
                await WriteHttpResponseAsync(stream, "401 Unauthorized", "Unauthorized", ct).ConfigureAwait(false);
                return;
            }

            string? secKey = ExtractHeader(requestText, "Sec-WebSocket-Key");
            string? upgrade = ExtractHeader(requestText, "Upgrade");
            if (string.IsNullOrEmpty(secKey) || !string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpResponseAsync(stream, "400 Bad Request", "Bad Request", ct).ConfigureAwait(false);
                return;
            }

            if (_clients.Count >= MaxClients)
            {
                await WriteHttpResponseAsync(stream, "503 Service Unavailable", "Too many clients", ct).ConfigureAwait(false);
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
            var entry = new ClientEntry(ws);

            bool accepted;
            lock (_clientCapLock)
            {
                if (_clients.Count >= MaxClients)
                {
                    accepted = false;
                }
                else
                {
                    _clients[clientId] = entry;
                    accepted = true;
                }
            }

            if (!accepted)
            {
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Too many clients", CancellationToken.None).ConfigureAwait(false);
                return;
            }

            ClientCountChanged?.Invoke(_clients.Count);

            var buffer = new byte[4096];
            using var msgStream = new MemoryStream();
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
                    if (msgStream.Length + result.Count > MaxIncomingMessageBytes)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", CancellationToken.None).ConfigureAwait(false);
                        break;
                    }

                    msgStream.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage)
                        continue;

                    string msg = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Length);
                    msgStream.SetLength(0);
                    await HandleIncomingMessageAsync(entry, msg, ct).ConfigureAwait(false);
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

    private static async Task HandleIncomingMessageAsync(ClientEntry entry, string msg, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(msg);
            if (!doc.RootElement.TryGetProperty("cmd", out var cmdProp))
                return;

            string? cmd = cmdProp.GetString();
            if (cmd == "ping")
            {
                await SendRawAsync(entry.Socket, "{\"cmd\":\"pong\"}", ct).ConfigureAwait(false);
                return;
            }

            if (cmd == "register_tabs")
            {
                string browser = doc.RootElement.TryGetProperty("browser", out var bProp) && bProp.ValueKind == JsonValueKind.String
                    ? bProp.GetString() ?? string.Empty
                    : string.Empty;

                var list = new List<RegisteredTab>();
                if (doc.RootElement.TryGetProperty("tabs", out var tabsProp) && tabsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in tabsProp.EnumerateArray())
                    {
                        if (list.Count >= MaxTabsPerClient)
                            break;

                        if (item.TryGetProperty("windowId", out var widProp) &&
                            widProp.TryGetInt32(out int windowId) &&
                            item.TryGetProperty("title", out var titleProp) &&
                            titleProp.ValueKind == JsonValueKind.String)
                        {
                            string title = (titleProp.GetString() ?? string.Empty).Replace("\u200B", string.Empty);
                            if (!string.IsNullOrWhiteSpace(title))
                                list.Add(new RegisteredTab(windowId, title));
                        }
                    }
                }

                entry.UpdateTabs(browser, list.ToArray());
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON payloads
        }
    }

    public async Task<bool> SendCommandAsync(string command, string? windowTitle = null)
    {
        if (_clients.IsEmpty)
            return false;

        string normalizedTitle = (windowTitle ?? string.Empty).Replace("\u200B", string.Empty);
        string? browserHint = DetectBrowserHint(normalizedTitle);
        bool hasTitleFilter = !string.IsNullOrWhiteSpace(normalizedTitle);

        bool anySent = false;
        foreach (var kvp in _clients)
        {
            if (kvp.Value.Socket.State != WebSocketState.Open)
                continue;

            string payload;
            if (hasTitleFilter)
            {
                int? matchedWindowId = kvp.Value.FindMatchingWindowId(normalizedTitle, browserHint);
                if (!matchedWindowId.HasValue)
                    continue;

                payload = JsonSerializer.Serialize(new
                {
                    cmd = command,
                    targetWindowId = matchedWindowId.Value
                });
            }
            else
            {
                payload = JsonSerializer.Serialize(new { cmd = command });
            }

            try
            {
                await SendRawAsync(kvp.Value.Socket, payload, CancellationToken.None).ConfigureAwait(false);
                anySent = true;
            }
            catch
            {
                if (_clients.TryRemove(kvp.Key, out _))
                    ClientCountChanged?.Invoke(_clients.Count);
            }
        }
        return anySent;
    }

    private static string? DetectBrowserHint(string normalizedTitle)
    {
        if (normalizedTitle.EndsWith("Microsoft Edge", StringComparison.OrdinalIgnoreCase)) return "msedge";
        if (normalizedTitle.EndsWith("Google Chrome", StringComparison.OrdinalIgnoreCase)) return "chrome";
        if (normalizedTitle.EndsWith("Brave", StringComparison.OrdinalIgnoreCase)) return "brave";
        if (normalizedTitle.EndsWith("Vivaldi", StringComparison.OrdinalIgnoreCase)) return "vivaldi";
        return null;
    }

    private bool IsAuthorizedRequest(string requestText)
    {
        string? providedToken = ExtractTokenFromRequestLine(requestText) ?? ExtractHeader(requestText, "X-BWM-Token");
        if (string.IsNullOrEmpty(providedToken))
            return false;

        byte[] expectedBytes = Encoding.UTF8.GetBytes(_authToken);
        byte[] providedBytes = Encoding.UTF8.GetBytes(providedToken);
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    private static string? ExtractTokenFromRequestLine(string rawHeaders)
    {
        int lineEnd = rawHeaders.IndexOf("\r\n", StringComparison.Ordinal);
        string firstLine = lineEnd >= 0 ? rawHeaders[..lineEnd] : rawHeaders;
        string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;

        string target = parts[1];
        int qIdx = target.IndexOf('?');
        if (qIdx < 0 || qIdx + 1 >= target.Length)
            return null;

        foreach (string pair in target[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eqIdx = pair.IndexOf('=');
            if (eqIdx > 0 && pair[..eqIdx].Equals("token", StringComparison.OrdinalIgnoreCase))
            {
                try { return Uri.UnescapeDataString(pair[(eqIdx + 1)..]); }
                catch { return null; }
            }
        }
        return null;
    }

    private static Task WriteHttpResponseAsync(NetworkStream stream, string status, string body, CancellationToken ct)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
        return stream.WriteAsync(bytes, ct).AsTask();
    }

    private static string GenerateToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string LoadOrCreateUserToken()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BorderlessWindowManager");
            string tokenPath = Path.Combine(dir, "bridge.token");
            if (File.Exists(tokenPath))
            {
                string existing = File.ReadAllText(tokenPath).Trim();
                if (existing.Length >= 32)
                    return existing;
            }

            Directory.CreateDirectory(dir);
            string created = GenerateToken();
            File.WriteAllText(tokenPath, created);
            return created;
        }
        catch
        {
            return GenerateToken();
        }
    }

    private static void ProvisionExtensionToken(string token)
    {
        try
        {
            string? extDir = ResolveExtensionFolderPath();
            if (extDir != null)
            {
                string json = JsonSerializer.Serialize(new { token });
                File.WriteAllText(Path.Combine(extDir, "bridge-token.json"), json);
            }
        }
        catch
        {
            // Ignore write errors in read-only installation folders
        }
    }

    private static string? ResolveExtensionFolderPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string besideExe = Path.Combine(baseDir, "extension");
        if (Directory.Exists(besideExe))
            return besideExe;

        DirectoryInfo? dir = new(baseDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "extension");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return null;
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
        }
        _clients.Clear();
        _cts?.Dispose();
    }
}
