using System.Net;
using System.Net.Sockets;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.UI;

namespace BorderlessWindowManager.Tests;

internal static class UiRegressionTests
{
    public static void TestTrayStartupPortConflictDoesNotCrash()
    {
        const int testPort = 48107;
        using var blocker = new TcpListener(IPAddress.Loopback, testPort);
        blocker.Start();

        var settings = CreateIsolatedTestSettings(testPort);

        WindowManagerService? wm = null;
        TrayApplicationContext? ctx = null;
        try
        {
            ctx = new TrayApplicationContext(settings, created => wm = created);
            if (ctx.IsBridgeListening)
                throw new Exception("Bridge should not report listening when port is already in use.");
            if (string.IsNullOrEmpty(ctx.StartupWarning) || !ctx.StartupWarning.Contains("already in use", StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Expected port conflict warning, got: '{ctx.StartupWarning}'");
            if (!ctx.StatusMenuText.Contains("Port Conflict", StringComparison.Ordinal))
                throw new Exception($"Expected status text to report port conflict, got: '{ctx.StatusMenuText}'");
            if (wm == null || wm.IsDisposed)
                throw new Exception("WindowManagerService should remain active when only bridge port is unavailable.");
        }
        finally
        {
            ctx?.ExitThread();
            ctx?.Dispose();
        }

        if (wm == null || !wm.IsDisposed)
            throw new Exception("WindowManagerService was not disposed on TrayApplicationContext exit.");

        // Also verify BrowserBridgeServer.Start() cleans up on port conflict
        using var failedBridge = new BrowserBridgeServer(testPort);
        bool sawSocketException = false;
        try
        {
            failedBridge.Start();
        }
        catch (SocketException)
        {
            sawSocketException = true;
        }
        if (!sawSocketException || failedBridge.IsListening)
            throw new Exception("BrowserBridgeServer.Start() should throw SocketException and not remain listening on port conflict.");

        // Verify constructor failure after WindowManagerService creation disposes WindowManagerService instead of leaking
        var invalidSettings = CreateIsolatedTestSettings(-1);
        WindowManagerService? leakedCheckWm = null;
        bool sawArgOutOfRange = false;
        try
        {
            _ = new TrayApplicationContext(invalidSettings, created => leakedCheckWm = created);
        }
        catch (ArgumentOutOfRangeException)
        {
            sawArgOutOfRange = true;
        }
        if (!sawArgOutOfRange)
            throw new Exception("Expected ArgumentOutOfRangeException for invalid port -1.");
        if (leakedCheckWm == null || !leakedCheckWm.IsDisposed)
            throw new Exception("WindowManagerService leaked instead of being disposed when TrayApplicationContext constructor failed.");
    }

    private static AppSettings CreateIsolatedTestSettings(int bridgePort) => new()
    {
        BridgePort = bridgePort,
        ShowNotifications = false,
        OffScreenMovementDefault = true,
        ToggleWindowedFullscreen = new HotkeyBinding(),
        RestoreSelectedWindow = new HotkeyBinding(),
        ToggleOffScreenMovement = new HotkeyBinding(),
        SplitFiftyFifty = new HotkeyBinding(),
        EmergencyRestoreAll = new HotkeyBinding(),
        SplitSeventyThirty = new HotkeyBinding()
    };
}
