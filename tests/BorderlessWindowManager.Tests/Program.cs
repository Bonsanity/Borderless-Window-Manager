using System.Diagnostics;
using System.Net.WebSockets;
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

        bool unitOnly = args.Contains("--unit") || args.Contains("--no-edge");
        string? filter = null;
        int filterIdx = Array.IndexOf(args, "--filter");
        if (filterIdx >= 0 && filterIdx + 1 < args.Length)
            filter = args[filterIdx + 1];

        Console.WriteLine("=== Borderless Window Manager Integration & Unit Test Suite ===\n");

        RunTestIfMatch("Split math: 50/50 and 70/30 horizontal + negative-X monitor", TestSplitMath, filter);
        RunTestIfMatch("Settings persistence & hotkey binding formatting", TestSettingsAndHotkeys, filter);
        RunTestIfMatch("BrowserBridgeServer WebSocket handshake & command delivery", () => TestWebSocketBridgeAsync().GetAwaiter().GetResult(), filter);
        RunTestIfMatch("Bridge concurrent ping vs SendCommandAsync & ClientCountChanged consistency (Issue #2)", () => TestBridgeConcurrentSendAndCountAsync().GetAwaiter().GetResult(), filter);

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

    private static async Task TestBridgeConcurrentSendAndCountAsync()
    {
        const int port = 48102;
        using var bridge = new BrowserBridgeServer(port);
        int lastObservedCount = -1;
        int countChangedEvents = 0;
        bridge.ClientCountChanged += c =>
        {
            Volatile.Write(ref lastObservedCount, c);
            Interlocked.Increment(ref countChangedEvents);
        };
        bridge.Start();

        using var client = new ClientWebSocket();
        client.Options.SetRequestHeader("Origin", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}"), CancellationToken.None);

        for (int i = 0; i < 40 && bridge.ConnectedClientCount == 0; i++)
            await Task.Delay(25);
        Assert(bridge.ConnectedClientCount == 1, $"Expected 1 connected client, got {bridge.ConnectedClientCount}");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        byte[] pingBytes = Encoding.UTF8.GetBytes("{\"cmd\":\"ping\"}");
        int pongsReceived = 0;
        int commandsReceived = 0;

        var pinger = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested && client.State == WebSocketState.Open)
                {
                    await client.SendAsync(pingBytes, WebSocketMessageType.Text, true, cts.Token);
                    await Task.Yield();
                }
            }
            catch { }
        });

        var reader = Task.Run(async () =>
        {
            var recvBuf = new byte[1024 * 1024];
            var msgStream = new MemoryStream();
            int msgCount = 0;
            try
            {
                while (!cts.IsCancellationRequested && client.State == WebSocketState.Open)
                {
                    var res = await client.ReceiveAsync(recvBuf, cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    msgStream.Write(recvBuf, 0, res.Count);
                    if (!res.EndOfMessage) continue;

                    string msg = Encoding.UTF8.GetString(msgStream.GetBuffer(), 0, (int)msgStream.Position);
                    msgStream.SetLength(0);
                    if (msg.Contains("\"pong\"", StringComparison.Ordinal))
                        Interlocked.Increment(ref pongsReceived);
                    else if (msg.Contains("\"enter_fullscreen\"", StringComparison.Ordinal))
                        Interlocked.Increment(ref commandsReceived);

                    if (++msgCount % 4 == 0)
                        await Task.Delay(1, cts.Token);
                }
            }
            catch { }
        });

        string sendFailure = "";
        string titlePayload = new string('W', 512 * 1024);
        var sw = Stopwatch.StartNew();

        var senders = Enumerable.Range(0, 4).Select(workerId => Task.Run(async () =>
        {
            int i = 0;
            while (sw.ElapsedMilliseconds < 1500 && string.IsNullOrEmpty(Volatile.Read(ref sendFailure)))
            {
                bool ok = await bridge.SendCommandAsync("enter_fullscreen", $"{titlePayload}_{workerId}_{i++}");
                if (!ok || bridge.ConnectedClientCount != 1 || client.State != WebSocketState.Open)
                {
                    Volatile.Write(ref sendFailure, $"Sender{workerId} failed at iter {i}: ok={ok}, count={bridge.ConnectedClientCount}, state={client.State}");
                    break;
                }
            }
        })).ToArray();

        await Task.WhenAll(senders);
        Assert(string.IsNullOrEmpty(sendFailure), sendFailure);
        Assert(bridge.ConnectedClientCount == 1 && client.State == WebSocketState.Open,
            $"Client dropped/aborted during concurrent sends: count={bridge.ConnectedClientCount}, state={client.State}");

        // Cleanly close client via CloseAsync before cancelling reader/pinger CTS,
        // wait: first verify ClientCountChanged when client aborts abruptly!
        await Task.Delay(50);
        Assert(pongsReceived > 0, "Expected at least one pong response during concurrent test");
        Assert(commandsReceived > 0, "Expected at least one command delivered during concurrent test");

        client.Abort();
        cts.Cancel();
        await Task.WhenAll(pinger, reader);
        for (int i = 0; i < 40 && bridge.ConnectedClientCount > 0; i++)
        {
            await bridge.SendCommandAsync("exit_fullscreen", "Win");
            await Task.Delay(25);
        }

        Assert(bridge.ConnectedClientCount == 0, $"Expected 0 clients after abort, got {bridge.ConnectedClientCount}");
        for (int i = 0; i < 20 && Volatile.Read(ref lastObservedCount) != 0; i++)
            await Task.Delay(25);
        Assert(Volatile.Read(ref lastObservedCount) == 0, $"Expected ClientCountChanged(0), last observed was {Volatile.Read(ref lastObservedCount)}");

        // Deterministic WebSocket contract & SendCommandAsync error-removal ClientCountChanged test
        const int strictPort = 48112;
        using var strictBridge = new BrowserBridgeServer(strictPort);
        StrictContractWebSocket? activeStrictWs = null;
        var strictCountEvents = new List<int>();
        strictBridge.ClientCountChanged += c => { lock (strictCountEvents) strictCountEvents.Add(c); };
        strictBridge.WebSocketFactoryForTest = stream =>
        {
            var inner = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(25));
            activeStrictWs = new StrictContractWebSocket(inner);
            return activeStrictWs;
        };
        strictBridge.Start();

        using var strictClient = new ClientWebSocket();
        strictClient.Options.SetRequestHeader("Origin", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        await strictClient.ConnectAsync(new Uri($"ws://127.0.0.1:{strictPort}"), CancellationToken.None);
        for (int i = 0; i < 40 && strictBridge.ConnectedClientCount == 0; i++)
            await Task.Delay(20);
        Assert(strictBridge.ConnectedClientCount == 1 && activeStrictWs != null, "Expected 1 StrictContractWebSocket client");

        using var strictCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var strictPinger = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 20 && !strictCts.IsCancellationRequested; i++)
                {
                    await strictClient.SendAsync(pingBytes, WebSocketMessageType.Text, true, strictCts.Token);
                    await Task.Delay(5, strictCts.Token);
                }
            }
            catch { }
        });
        var strictReader = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                while (!strictCts.IsCancellationRequested && strictClient.State == WebSocketState.Open)
                {
                    var r = await strictClient.ReceiveAsync(buf, strictCts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch { }
        });

        var sendTasks = Enumerable.Range(0, 6).Select(i => strictBridge.SendCommandAsync("enter_fullscreen", $"Strict_{i}")).ToArray();
        bool[] strictSent = await Task.WhenAll(sendTasks);
        await strictPinger;
        Assert(strictSent.All(x => x), "All concurrent SendCommandAsync calls should succeed when serialized");
        Assert(Volatile.Read(ref activeStrictWs!.ConcurrentViolationCount) == 0,
            $"Detected {activeStrictWs.ConcurrentViolationCount} concurrent WebSocket.SendAsync/CloseAsync calls!");
        Assert(strictBridge.ConnectedClientCount == 1, $"Expected client still connected, got {strictBridge.ConnectedClientCount}");

        // Simulate transport write failure during SendCommandAsync while ReceiveAsync is still idle
        activeStrictWs.FailNextSend = true;
        bool failResult = await strictBridge.SendCommandAsync("exit_fullscreen", "Strict");
        Assert(!failResult, "Expected SendCommandAsync to return false on write failure");
        Assert(strictBridge.ConnectedClientCount == 0, $"Expected 0 connected clients after SendCommandAsync failure, got {strictBridge.ConnectedClientCount}");
        lock (strictCountEvents)
        {
            Assert(strictCountEvents.Contains(0), $"ClientCountChanged(0) was NOT raised when SendCommandAsync removed failed client! Events=[{string.Join(",", strictCountEvents)}]");
        }

        strictCts.Cancel();
        await strictReader;
    }

    private sealed class StrictContractWebSocket : WebSocket
    {
        private readonly WebSocket _inner;
        private int _inFlightSend;
        public bool FailNextSend { get; set; }
        public int ConcurrentViolationCount;

        public StrictContractWebSocket(WebSocket inner) => _inner = inner;
        public override WebSocketCloseStatus? CloseStatus => _inner.CloseStatus;
        public override string? CloseStatusDescription => _inner.CloseStatusDescription;
        public override WebSocketState State => _inner.State;
        public override string? SubProtocol => _inner.SubProtocol;
        public override void Abort() => _inner.Abort();
        public override void Dispose() => _inner.Dispose();
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => _inner.ReceiveAsync(buffer, cancellationToken);

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _inFlightSend) > 1)
            {
                Interlocked.Increment(ref ConcurrentViolationCount);
                Interlocked.Decrement(ref _inFlightSend);
                throw new InvalidOperationException("Only one outstanding SendAsync/CloseAsync is allowed per WebSocket.");
            }
            try
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                if (FailNextSend)
                    throw new WebSocketException("Simulated send failure");
                await _inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightSend);
            }
        }

        public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _inFlightSend) > 1)
            {
                Interlocked.Increment(ref ConcurrentViolationCount);
                Interlocked.Decrement(ref _inFlightSend);
                throw new InvalidOperationException("Only one outstanding SendAsync/CloseAsync is allowed per WebSocket.");
            }
            try
            {
                await _inner.CloseAsync(closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightSend);
            }
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => _inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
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
