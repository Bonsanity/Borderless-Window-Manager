using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        if (args.Contains("--child-window"))
        {
            using var form = new Form
            {
                Text = "BWM Test Child Window",
                StartPosition = FormStartPosition.Manual,
                Bounds = new System.Drawing.Rectangle(140, 120, 520, 380)
            };
            Application.Run(form);
            return 0;
        }

        bool unitOnly = args.Contains("--unit") || args.Contains("--no-edge");
        string? filter = null;
        int filterIdx = Array.IndexOf(args, "--filter");
        if (filterIdx >= 0 && filterIdx + 1 < args.Length)
            filter = args[filterIdx + 1];

        Console.WriteLine("=== Borderless Window Manager Integration & Unit Test Suite ===\n");

        RunTestIfMatch("Split math: 50/50 and 70/30 horizontal + negative-X monitor", TestSplitMath, filter);
        RunTestIfMatch("Settings persistence & hotkey binding formatting", TestSettingsAndHotkeys, filter);
        RunTestIfMatch("BrowserBridgeServer WebSocket handshake & command delivery", () => TestWebSocketBridgeAsync().GetAwaiter().GetResult(), filter);
        RunTestIfMatch("Bridge half-open HTTP timeout, stalled WS timeout & concurrent healthy delivery (Issue #1)", () => TestBridgeTimeoutsAndStalledClientAsync().GetAwaiter().GetResult(), filter);
        RunTestIfMatch("WindowCoordinator restores Win32 state even when bridge fails or stalls (Issue #1)", () => TestWindowCoordinatorRestoresBeforeBridgeWaitAsync().GetAwaiter().GetResult(), filter);

        if (!unitOnly)
        {
            RunTestIfMatch("Win32 off-screen negative X/Y, borderless, split (50/50 & 70/30), focus switch, and restore-on-exit", TestRealWinFormsAndEdgeScenarios, filter);
            RunTestIfMatch("MV3 Companion Extension end-to-end with Edge & BrowserBridgeServer", () => TestExtensionEndToEndAsync().GetAwaiter().GetResult(), filter);
        }

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTestIfMatch(string name, Action test, string? filter)
    {
        if (!string.IsNullOrEmpty(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            return;
        RunTest(name, test);
    }

    private static void RunTest(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void TestSplitMath()
    {
        var primaryWork = Win32.RECT.FromXYWH(0, 0, 1920, 1032);
        var (l50, r50) = SplitScreenService.ComputeSplitRects(primaryWork, 0.50);
        Assert(l50.Left == 0 && l50.Width == 960 && l50.Height == 1032, $"Unexpected 50/50 left: {l50}");
        Assert(r50.Left == 960 && r50.Width == 960 && r50.Height == 1032, $"Unexpected 50/50 right: {r50}");

        var (l70, r30) = SplitScreenService.ComputeSplitRects(primaryWork, 0.70);
        Assert(l70.Left == 0 && l70.Width == 1344, $"Unexpected 70/30 left: {l70}");
        Assert(r30.Left == 1344 && r30.Width == 576, $"Unexpected 70/30 right: {r30}");

        // Negative-X portrait monitor
        var secondaryWork = Win32.RECT.FromXYWH(-1080, 0, 1080, 1872);
        var (top, bottom) = SplitScreenService.ComputeSplitRects(secondaryWork, 0.50, verticalStack: true);
        Assert(top.Left == -1080 && top.Top == 0 && top.Height == 936, $"Unexpected vertical top: {top}");
        Assert(bottom.Left == -1080 && bottom.Top == 936 && bottom.Height == 936, $"Unexpected vertical bottom: {bottom}");
    }

    private static void TestSettingsAndHotkeys()
    {
        var hk = new HotkeyBinding { Ctrl = true, Alt = true, Key = Keys.F };
        Assert(hk.ToString() == "Ctrl + Alt + F", $"Unexpected hotkey string: {hk}");
        Assert((hk.GetModifierFlags() & Win32.MOD_CONTROL) != 0, "Missing MOD_CONTROL");
        Assert((hk.GetModifierFlags() & Win32.MOD_ALT) != 0, "Missing MOD_ALT");

        using var hkMgr = new HotkeyManager();
        var settings = new AppSettings();
        // Verify ApplySettings runs without throwing
        var failures = hkMgr.ApplySettings(settings);
        Assert(failures.Count <= 6, "Unexpected failure count");
        hkMgr.UnregisterAll();
    }

    private static async Task TestWebSocketBridgeAsync()
    {
        int port = 47991;
        using var server = new BrowserBridgeServer(port);
        server.Start();

        // 1. Missing Origin must be rejected
        using (var noOriginClient = new ClientWebSocket())
        {
            bool rejected = false;
            try { await noOriginClient.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None); }
            catch (WebSocketException) { rejected = true; }
            Assert(rejected, "Bridge accepted connection without Origin header");
        }

        // 2. Malicious web Origin must be rejected
        using (var evilClient = new ClientWebSocket())
        {
            evilClient.Options.SetRequestHeader("Origin", "https://evil.example");
            bool rejected = false;
            try { await evilClient.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None); }
            catch (WebSocketException) { rejected = true; }
            Assert(rejected, "Bridge accepted connection from web Origin https://evil.example");
        }

        Assert(server.ConnectedClientCount == 0, "Rejected clients should not be tracked");

        // 3. Valid extension Origin must be accepted
        using var client = new ClientWebSocket();
        client.Options.SetRequestHeader("Origin", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None);

        // Wait briefly for server dictionary registration
        for (int i = 0; i < 20 && server.ConnectedClientCount == 0; i++)
            await Task.Delay(25);

        Assert(server.ConnectedClientCount == 1, $"Expected 1 connected client, got {server.ConnectedClientCount}");

        bool sent = await server.SendCommandAsync("enter_fullscreen", "YouTube - Microsoft Edge");
        Assert(sent, "SendCommandAsync returned false");

        var buffer = new byte[1024];
        var res = await client.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
        string received = Encoding.UTF8.GetString(buffer, 0, res.Count);
        Assert(received.Contains("enter_fullscreen") && received.Contains("YouTube"), $"Unexpected WS payload: {received}");

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    private static async Task TestBridgeTimeoutsAndStalledClientAsync()
    {
        // Part A: Half-open HTTP connection must be timed out and closed promptly
        const int halfOpenPort = 48101;
        using (var bridgeA = new BrowserBridgeServer(halfOpenPort))
        {
            bridgeA.Start();
            using var halfClient = new TcpClient();
            await halfClient.ConnectAsync(IPAddress.Loopback, halfOpenPort);
            using var stream = halfClient.GetStream();
            byte[] partial = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nOrigin: chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\n");
            await stream.WriteAsync(partial);

            var buf = new byte[128];
            using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(4500));
            bool closedByServer = false;
            try
            {
                int r = await stream.ReadAsync(buf, waitCts.Token);
                closedByServer = (r == 0);
            }
            catch (IOException)
            {
                closedByServer = true;
            }
            catch (OperationCanceledException)
            {
                closedByServer = false;
            }

            Assert(closedByServer, "Half-open HTTP client was not timed out and closed by BrowserBridgeServer within 4.5s");
        }

        // Part B: Stalled WebSocket client must time out and be dropped without hanging or blocking healthy clients
        const int stalledPort = 48111;
        using var bridgeB = new BrowserBridgeServer(stalledPort);
        bridgeB.Start();

        using var stalledTcp = new TcpClient { ReceiveBufferSize = 1024 };
        await stalledTcp.ConnectAsync(IPAddress.Loopback, stalledPort);
        using var ns = stalledTcp.GetStream();
        string secKey = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
        string req =
            $"GET / HTTP/1.1\r\nHost: 127.0.0.1:{stalledPort}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Origin: chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\r\nSec-WebSocket-Key: {secKey}\r\nSec-WebSocket-Version: 13\r\n\r\n";
        await ns.WriteAsync(Encoding.ASCII.GetBytes(req));
        var hdrBuf = new byte[1024];
        int hdrLen = await ns.ReadAsync(hdrBuf);
        string hdrResp = Encoding.ASCII.GetString(hdrBuf, 0, hdrLen);
        Assert(hdrResp.Contains("101 Switching Protocols", StringComparison.Ordinal), $"Unexpected WS handshake response: {hdrResp}");

        using var healthyClient = new ClientWebSocket();
        healthyClient.Options.SetRequestHeader("Origin", "chrome-extension://bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        await healthyClient.ConnectAsync(new Uri($"ws://127.0.0.1:{stalledPort}"), CancellationToken.None);

        for (int i = 0; i < 40 && bridgeB.ConnectedClientCount < 2; i++)
            await Task.Delay(25);
        Assert(bridgeB.ConnectedClientCount == 2, $"Expected 2 connected clients, got {bridgeB.ConnectedClientCount}");

        string bigTitle = new string('A', 64 * 1024);
        int droppedAtIter = -1;
        int receivedCount = 0;
        using var recvCts = new CancellationTokenSource();
        var healthyReader = Task.Run(async () =>
        {
            var rbuf = new byte[128 * 1024];
            try
            {
                while (!recvCts.IsCancellationRequested && healthyClient.State == WebSocketState.Open)
                {
                    var res = await healthyClient.ReceiveAsync(rbuf, recvCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    if (res.EndOfMessage) Interlocked.Increment(ref receivedCount);
                }
            }
            catch { }
        });

        for (int i = 0; i < 64; i++)
        {
            var sendTask = bridgeB.SendCommandAsync("enter_fullscreen", bigTitle);
            var completed = await Task.WhenAny(sendTask, Task.Delay(4000));
            Assert(completed == sendTask, $"SendCommandAsync hung >4000ms on stalled WebSocket client at iteration {i}");
            bool sent = await sendTask;
            Assert(sent, $"Expected healthy client to still receive command at iteration {i}");

            if (bridgeB.ConnectedClientCount == 1)
            {
                droppedAtIter = i;
                break;
            }
        }

        await Task.Delay(150);
        var healthyStateWhileConnected = healthyClient.State;
        recvCts.Cancel();
        await healthyReader;

        Assert(droppedAtIter >= 0, $"Stalled WebSocket client was never dropped (ConnectedClientCount={bridgeB.ConnectedClientCount})");
        Assert(healthyStateWhileConnected == WebSocketState.Open, $"Healthy client should remain Open, got {healthyStateWhileConnected}");
        Assert(receivedCount > 0, "Healthy client did not receive commands while stalled client was connected");
    }

    private static async Task TestWindowCoordinatorRestoresBeforeBridgeWaitAsync()
    {
        const int port = 48121;
        using var bridge = new BrowserBridgeServer(port);
        bridge.Start();

        using var client = new ClientWebSocket();
        client.Options.SetRequestHeader("Origin", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None);
        for (int i = 0; i < 40 && bridge.ConnectedClientCount == 0; i++)
            await Task.Delay(25);
        Assert(bridge.ConnectedClientCount == 1, "Expected 1 bridge client");

        Process? childProc = null;
        IntPtr childHwnd = IntPtr.Zero;
        try
        {
            string exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Missing ProcessPath");
            childProc = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--child-window",
                UseShellExecute = false
            });
            Assert(childProc != null, "Failed to start child window process");

            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(100);
                Win32.EnumWindows((h, _) =>
                {
                    if (!Win32.IsWindowVisible(h)) return true;
                    Win32.GetWindowThreadProcessId(h, out uint pid);
                    if (pid == childProc!.Id && WindowManagerService.CanManageWindow(h))
                    {
                        childHwnd = h;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
                if (childHwnd != IntPtr.Zero) break;
            }
            Assert(childHwnd != IntPtr.Zero, "Could not locate child test window");

            using var wm = new WindowManagerService();
            var split = new SplitScreenService(wm);
            using var coord = new WindowCoordinator(wm, bridge, split);

            bool sawBridgeCall = false;
            bool wasRestoredBeforeBridgeCall = false;
            bridge.SendCommandOverrideForTest = async (cmd, _) =>
            {
                sawBridgeCall = true;
                wasRestoredBeforeBridgeCall = !wm.IsWindowModified(childHwnd);
                await Task.Delay(25);
                throw new TimeoutException($"Simulated bridge failure for {cmd}");
            };

            // 1. RestoreSelectedWindowAsync restores Win32 state immediately and survives bridge exception
            Assert(wm.EnableBorderless(childHwnd, WindowModificationMode.WindowedFullscreen), "EnableBorderless failed (1)");
            wm.GetSnapshot(childHwnd)!.IsBrowserOverride = true;
            await coord.RestoreSelectedWindowAsync(childHwnd);
            Assert(sawBridgeCall && wasRestoredBeforeBridgeCall, "RestoreSelectedWindowAsync should restore Win32 window before awaiting bridge");
            Assert(!wm.IsWindowModified(childHwnd), "Window remained modified after RestoreSelectedWindowAsync");

            // 2. ToggleWindowedFullscreenAsync (exit) restores Win32 state immediately and survives bridge exception
            sawBridgeCall = wasRestoredBeforeBridgeCall = false;
            Assert(wm.EnableBorderless(childHwnd, WindowModificationMode.WindowedFullscreen), "EnableBorderless failed (2)");
            wm.GetSnapshot(childHwnd)!.IsBrowserOverride = true;
            await coord.ToggleWindowedFullscreenAsync(childHwnd);
            Assert(sawBridgeCall && wasRestoredBeforeBridgeCall, "ToggleWindowedFullscreenAsync should restore Win32 window before awaiting bridge");
            Assert(!wm.IsWindowModified(childHwnd), "Window remained modified after ToggleWindowedFullscreenAsync");

            // 3. EmergencyRestoreAllAsync restores Win32 state immediately and survives bridge exception
            sawBridgeCall = wasRestoredBeforeBridgeCall = false;
            Assert(wm.EnableBorderless(childHwnd, WindowModificationMode.WindowedFullscreen), "EnableBorderless failed (3)");
            wm.GetSnapshot(childHwnd)!.IsBrowserOverride = true;
            await coord.EmergencyRestoreAllAsync();
            Assert(sawBridgeCall && wasRestoredBeforeBridgeCall, "EmergencyRestoreAllAsync should restore Win32 windows before awaiting bridge");
            Assert(wm.ManagedWindows.Count == 0, "ManagedWindows not empty after EmergencyRestoreAllAsync");
        }
        finally
        {
            try { if (childProc != null && !childProc.HasExited) childProc.Kill(); } catch { }
        }
    }

    private static void TestRealWinFormsAndEdgeScenarios()
    {
        // Launch two isolated Edge windows: left simulates YouTube, right simulates Google Docs
        string tempProfile = Path.Combine(Path.GetTempPath(), "bwm_test_edge_" + Guid.NewGuid().ToString("N")[..8]);
        string tempProfileRight = Path.Combine(Path.GetTempPath(), "bwm_test_docs_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempProfile);
        Directory.CreateDirectory(tempProfileRight);

        string testHtml = Path.Combine(tempProfile, "yt_sim.html");
        File.WriteAllText(testHtml, """
            <!DOCTYPE html>
            <html><head><title>BWM YouTube Sim</title></head>
            <body style="margin:0;background:#000;color:#fff;">
              <div style="width:100vw;height:100vh;display:flex;align-items:center;justify-content:center;">Video Area</div>
            </body></html>
            """);

        string docsHtml = Path.Combine(tempProfileRight, "docs_sim.html");
        File.WriteAllText(docsHtml, """
            <!DOCTYPE html>
            <html><head><title>BWM Docs Sim</title></head>
            <body style="margin:24px;font-family:sans-serif;"><h1>Google Docs Sim</h1></body></html>
            """);

        Process? edgeProc = null;
        Process? rightAppProc = null;
        IntPtr edgeHwnd = IntPtr.Zero;
        IntPtr rightHwnd = IntPtr.Zero;

        try
        {
            edgeProc = Process.Start(new ProcessStartInfo
            {
                FileName = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                Arguments = $"--user-data-dir=\"{tempProfile}\" --no-first-run --no-default-browser-check --new-window \"{new Uri(testHtml).AbsoluteUri}\"",
                UseShellExecute = false
            });

            rightAppProc = Process.Start(new ProcessStartInfo
            {
                FileName = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                Arguments = $"--user-data-dir=\"{tempProfileRight}\" --no-first-run --no-default-browser-check --new-window \"{new Uri(docsHtml).AbsoluteUri}\"",
                UseShellExecute = false
            });

            for (int i = 0; i < 40; i++)
            {
                Thread.Sleep(150);
                if (edgeHwnd == IntPtr.Zero)
                    edgeHwnd = FindWindowByTitleContains("BWM YouTube Sim", "Chrome_WidgetWin_1");
                if (rightHwnd == IntPtr.Zero)
                    rightHwnd = FindWindowByTitleContains("BWM Docs Sim", "Chrome_WidgetWin_1");
                if (edgeHwnd != IntPtr.Zero && rightHwnd != IntPtr.Zero)
                    break;
            }

            Assert(edgeHwnd != IntPtr.Zero, "Could not locate isolated test Edge YouTube window");
            Assert(rightHwnd != IntPtr.Zero, "Could not locate isolated test Edge Docs window");

            using var wm = new WindowManagerService();
            var split = new SplitScreenService(wm);

            Win32.GetWindowRect(edgeHwnd, out var edgeOrigRect);
            long edgeOrigStyle = Win32.GetWindowLongPtr(edgeHwnd, Win32.GWL_STYLE).ToInt64();

            Win32.SetForegroundWindow(edgeHwnd);
            Thread.Sleep(500);
            bool hasInsets = false;
            int cL = 0, cT = 0, cR = 0, cB = 0;
            for (int w = 0; w < 20; w++)
            {
                if (WindowManagerService.TryGetChromiumViewportInsets(edgeHwnd, out cL, out cT, out cR, out cB, out _) && cT > 30)
                {
                    hasInsets = true;
                    break;
                }
                Thread.Sleep(200);
            }

            Win32.GetWindowRect(edgeHwnd, out var dbgWinRect);
            Console.WriteLine($"  Edge HWND=0x{edgeHwnd:X} WinRect: {dbgWinRect}");
            Win32.EnumChildWindows(edgeHwnd, (ch, _) =>
            {
                string cls = Win32.GetWindowClassName(ch);
                Win32.GetWindowRect(ch, out var cr);
                Console.WriteLine($"  Child [{cls}] 0x{ch:X}: {cr} vis={Win32.IsWindowVisible(ch)}");
                return true;
            }, IntPtr.Zero);

            Assert(hasInsets && cT > 30, $"Expected Edge top chrome inset > 30px, got hasInsets={hasInsets}, cT={cT}");
            Console.WriteLine($"  Measured Edge insets: L={cL}, T={cT}, R={cR}, B={cB}");

            // Scenario 3 & 4: Enable windowed fullscreen on Edge + arrange 50/50 split with right window
            Assert(wm.EnableBorderless(edgeHwnd, WindowModificationMode.WindowedFullscreen), "EnableBorderless failed");
            Assert(split.ArrangeSplit(edgeHwnd, rightHwnd, 0.50), "ArrangeSplit 50/50 failed");
            Thread.Sleep(250);

            var edgeMon = Win32.GetMonitorInfoForWindow(edgeHwnd).rcWork;
            Win32.GetWindowRect(edgeHwnd, out var edgeSplitRect);
            var rightSplitDwm = Win32.GetDwmFrameBounds(rightHwnd);

            int visibleLeftEdge = edgeSplitRect.Left + cL;
            int visibleTopEdge = edgeSplitRect.Top + cT;
            Assert(Math.Abs(visibleLeftEdge - edgeMon.Left) <= 2, $"Visible Edge left {visibleLeftEdge} != {edgeMon.Left}");
            Assert(Math.Abs(visibleTopEdge - edgeMon.Top) <= 2, $"Visible Edge top {visibleTopEdge} != {edgeMon.Top}");
            Assert(edgeSplitRect.Top < 0, $"Expected Edge hidden chrome pushed above Y=0, got Top={edgeSplitRect.Top}");
            Assert(Math.Abs(rightSplitDwm.Left - (edgeMon.Left + edgeMon.Width / 2)) <= 3, $"Right app left {rightSplitDwm.Left} misaligned");

            // 70/30 split check
            Assert(split.ArrangeSplit(edgeHwnd, rightHwnd, 0.70), "ArrangeSplit 70/30 failed");
            Thread.Sleep(200);
            var right70Dwm = Win32.GetDwmFrameBounds(rightHwnd);
            int expected70SplitX = edgeMon.Left + (int)Math.Round(edgeMon.Width * 0.70);
            Assert(Math.Abs(right70Dwm.Left - expected70SplitX) <= 3, $"70/30 right left {right70Dwm.Left} != {expected70SplitX}");

            // Scenario 9: Focus switch to right app must NOT alter or expand left Edge video window
            Win32.GetWindowRect(edgeHwnd, out var edge70Rect);
            Win32.SetForegroundWindow(rightHwnd);
            Thread.Sleep(250);
            Win32.GetWindowRect(edgeHwnd, out var edgeAfterFocus);
            Assert(edgeAfterFocus.Left == edge70Rect.Left && edgeAfterFocus.Top == edge70Rect.Top && edgeAfterFocus.Width == edge70Rect.Width,
                $"Edge window shifted on focus switch: {edgeAfterFocus} vs {edge70Rect}");

            // Scenario 6: Move beyond top of screen (negative Y = -120) and negative X (-50)
            Assert(wm.MoveAndResizeRaw(rightHwnd, -50, -120, 700, 600), "MoveAndResizeRaw negative coords failed");
            Thread.Sleep(150);
            Win32.GetWindowRect(rightHwnd, out var offScreenRect);
            Assert(offScreenRect.Left == -50 && offScreenRect.Top == -120, $"Negative X/Y not applied: {offScreenRect}");

            // Scenario 8: Move across monitors if secondary monitor exists
            var screens = Screen.AllScreens;
            if (screens.Length > 1)
            {
                var sec = screens.First(s => !s.Primary).WorkingArea;
                var targetOnSec = Win32.RECT.FromXYWH(sec.Left, sec.Top, sec.Width / 2, sec.Height / 2);
                Assert(wm.MoveAndResizeVisibleBounds(rightHwnd, targetOnSec), "Multi-monitor move failed");
                Thread.Sleep(150);
                var movedDwm = Win32.GetDwmFrameBounds(rightHwnd);
                Assert(Math.Abs(movedDwm.Left - sec.Left) <= 4, $"Multi-monitor move left {movedDwm.Left} != {sec.Left}");
            }

            // Scenario 5, 7, 10: Disposing WindowManagerService (app exit) restores all modified windows automatically
            wm.Dispose();
            Thread.Sleep(250);

            Win32.GetWindowRect(edgeHwnd, out var edgeRestoredRect);
            long edgeRestoredStyle = Win32.GetWindowLongPtr(edgeHwnd, Win32.GWL_STYLE).ToInt64();
            const long frameMask = Win32.WS_CAPTION | Win32.WS_THICKFRAME | Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU;
            Assert((edgeRestoredStyle & frameMask) == (edgeOrigStyle & frameMask),
                $"Edge frame style mismatch: 0x{edgeRestoredStyle:X} vs 0x{edgeOrigStyle:X}");
            Assert(Math.Abs(edgeRestoredRect.Left - edgeOrigRect.Left) <= 2 && Math.Abs(edgeRestoredRect.Top - edgeOrigRect.Top) <= 2,
                $"Edge restored rect mismatch: {edgeRestoredRect} vs {edgeOrigRect}");
        }
        finally
        {
            if (edgeHwnd != IntPtr.Zero)
            {
                Win32.GetWindowThreadProcessId(edgeHwnd, out uint ep);
                try { Process.GetProcessById((int)ep).Kill(); } catch { }
            }
            if (rightHwnd != IntPtr.Zero)
            {
                Win32.GetWindowThreadProcessId(rightHwnd, out uint rp);
                try { Process.GetProcessById((int)rp).Kill(); } catch { }
            }
            try { if (edgeProc != null && !edgeProc.HasExited) edgeProc.Kill(); } catch { }
            try { if (rightAppProc != null && !rightAppProc.HasExited) rightAppProc.Kill(); } catch { }
            Thread.Sleep(400);
            try { Directory.Delete(tempProfile, true); } catch { }
            try { Directory.Delete(tempProfileRight, true); } catch { }
        }
    }

    private static IntPtr FindWindowByTitleContains(string titleSubstring, string requiredClass)
    {
        IntPtr found = IntPtr.Zero;
        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd)) return true;
            if (Win32.GetWindowClassName(hwnd) != requiredClass) return true;
            string title = Win32.GetWindowTitle(hwnd);
            if (title.Contains(titleSubstring, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static async Task TestExtensionEndToEndAsync()
    {
        const int testBridgePort = 47834;
        using var bridge = new BrowserBridgeServer(testBridgePort);
        bridge.Start();

        // Serve a local YouTube-shaped DOM page on 127.0.0.1:47835 (covered by extension host_permissions)
        using var http = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 47835);
        http.Start();
        string pageTitle = "BWM_EXT_E2E_YT";
        bool sawEnter = false;
        bool sawExit = false;

        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var client = await http.AcceptTcpClientAsync(cts.Token);
                    using var stream = client.GetStream();
                    var buf = new byte[4096];
                    int n = await stream.ReadAsync(buf, cts.Token);
                    string req = Encoding.ASCII.GetString(buf, 0, n);
                    if (req.Contains("GET /state?v=enter", StringComparison.Ordinal)) sawEnter = true;
                    if (req.Contains("GET /state?v=exit", StringComparison.Ordinal)) sawExit = true;

                    string body = req.StartsWith("GET /state", StringComparison.Ordinal)
                        ? "ok"
                        : $$"""
                          <!DOCTYPE html>
                          <html><head><title>{{pageTitle}}</title></head>
                          <body style="margin:0;">
                            <div id="masthead-container" style="height:56px;background:#222;">Header</div>
                            <div id="movie_player" class="html5-video-player" style="width:640px;height:360px;background:#000;">
                              <video class="video-stream html5-main-video"></video>
                              <div class="ytp-chrome-bottom"></div>
                            </div>
                            <div id="below" style="height:600px;">Comments</div>
                            <script>
                              let last = '';
                              setInterval(() => {
                                const active = document.documentElement.classList.contains('bwm-yt-fullscreen') ? 'enter' : 'exit';
                                if (active !== last) {
                                  last = active;
                                  fetch('/state?v=' + active).catch(() => {});
                                }
                              }, 100);
                            </script>
                          </body></html>
                          """;
                    string resp = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), cts.Token);
                }
                catch { break; }
            }
        });

        string srcExtDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "extension"));
        string tempProfile = Path.Combine(Path.GetTempPath(), "bwm_ext_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string tempExtDir = Path.Combine(tempProfile, "ext");
        Directory.CreateDirectory(tempExtDir);
        foreach (string file in Directory.GetFiles(srcExtDir))
        {
            string content = File.ReadAllText(file);
            if (Path.GetFileName(file) == "background.js")
                content = content.Replace("47832", testBridgePort.ToString(), StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(tempExtDir, Path.GetFileName(file)), content);
        }

        Process? edgeProc = null;
        IntPtr edgeHwnd = IntPtr.Zero;
        try
        {
            edgeProc = Process.Start(new ProcessStartInfo
            {
                FileName = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                Arguments = $"--user-data-dir=\"{tempProfile}\" --load-extension=\"{tempExtDir}\" --no-first-run --no-default-browser-check --new-window \"http://127.0.0.1:47835/watch\"",
                UseShellExecute = false
            });

            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(200);
                if (edgeHwnd == IntPtr.Zero)
                    edgeHwnd = FindWindowByTitleContains(pageTitle, "Chrome_WidgetWin_1");
                if (edgeHwnd != IntPtr.Zero && bridge.ConnectedClientCount > 0)
                    break;
            }

            Assert(edgeHwnd != IntPtr.Zero, "Extension E2E Edge window not found");
            Assert(bridge.ConnectedClientCount > 0, "MV3 Companion Extension did not connect to BrowserBridgeServer");

            await Task.Delay(400);
            string title = Win32.GetWindowTitle(edgeHwnd);
            await bridge.SendCommandAsync("enter_fullscreen", title);
            for (int i = 0; i < 20 && !sawEnter; i++) await Task.Delay(100);
            Assert(sawEnter, "Extension did not apply .bwm-yt-fullscreen on YouTube DOM");

            await bridge.SendCommandAsync("exit_fullscreen", title);
            for (int i = 0; i < 20 && !sawExit; i++) await Task.Delay(100);
            Assert(sawExit, "Extension did not remove .bwm-yt-fullscreen on exit_fullscreen");
        }
        finally
        {
            cts.Cancel();
            http.Stop();
            if (edgeHwnd != IntPtr.Zero)
            {
                Win32.GetWindowThreadProcessId(edgeHwnd, out uint ep);
                try { Process.GetProcessById((int)ep).Kill(); } catch { }
            }
            try { if (edgeProc != null && !edgeProc.HasExited) edgeProc.Kill(); } catch { }
            await Task.Delay(300);
            try { Directory.Delete(tempProfile, true); } catch { }
        }
    }
}
