using System.Net.WebSockets;
using System.Text;
using BorderlessWindowManager.Core;
using Xunit;

namespace BorderlessWindowManager.Tests;

public sealed class BrowserBridgeServerTests
{
    [Fact]
    public async Task BridgeServer_UsesEphemeralPortZero_RejectsInvalidOrigins_AndDeliversCommands()
    {
        using var server = new BrowserBridgeServer(0);
        server.Start();
        int port = server.Port;
        Assert.True(port > 0, $"Expected ephemeral port > 0, got {port}");

        // 1. Missing Origin must be rejected
        using (var noOriginClient = new ClientWebSocket())
        {
            await Assert.ThrowsAnyAsync<WebSocketException>(
                () => noOriginClient.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None));
        }

        // 2. Malicious web Origin must be rejected
        using (var evilClient = new ClientWebSocket())
        {
            evilClient.Options.SetRequestHeader("Origin", "https://evil.example");
            await Assert.ThrowsAnyAsync<WebSocketException>(
                () => evilClient.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None));
        }

        Assert.Equal(0, server.ConnectedClientCount);

        // 3. Valid extension Origin must be accepted
        using var client = new ClientWebSocket();
        client.Options.SetRequestHeader("Origin", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None);

        for (int i = 0; i < 40 && server.ConnectedClientCount == 0; i++)
            await Task.Delay(25);

        Assert.Equal(1, server.ConnectedClientCount);

        bool sent = await server.SendCommandAsync("enter_fullscreen", "YouTube - Microsoft Edge");
        Assert.True(sent);

        var buffer = new byte[1024];
        var res = await client.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
        string received = Encoding.UTF8.GetString(buffer, 0, res.Count);
        Assert.Contains("enter_fullscreen", received, StringComparison.Ordinal);
        Assert.Contains("YouTube", received, StringComparison.Ordinal);

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Theory]
    [InlineData("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("extension://edge-companion-123", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("https://evil.example", false)]
    [InlineData("chrome-extension://short", false)]
    [InlineData("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa:8080", false)]
    public void IsAllowedOrigin_ValidatesExtensionSchemesAndFormats(string? origin, bool expected)
    {
        Assert.Equal(expected, BrowserBridgeServer.IsAllowedOrigin(origin));
    }
}
