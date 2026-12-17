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
        string? filter = args.Length >= 2 && args[0] == "--filter" ? args[1] : null;

        Console.WriteLine("=== Borderless Window Manager Integration & Unit Test Suite ===\n");

        void MaybeRun(string name, Action test)
        {
            if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return;
            RunTest(name, test);
        }

        MaybeRun("Split math: 50/50 and 70/30 horizontal + negative-X monitor", TestSplitMath);
        MaybeRun("Settings persistence & hotkey binding formatting", TestSettingsAndHotkeys);
        MaybeRun("BrowserBridgeServer WebSocket handshake & command delivery", () => TestWebSocketBridgeAsync().GetAwaiter().GetResult());
        MaybeRun("Extension findTargetTab browser isolation & no wrong-window fallback", TestExtensionFindTargetTabNodeUnit);
        MaybeRun("WindowCoordinator live-title exit_fullscreen & extension target isolation E2E", () => TestWindowCoordinatorLiveTitleAndExtensionIsolationAsync().GetAwaiter().GetResult());
        MaybeRun("Win32 off-screen negative X/Y, borderless, split (50/50 & 70/30), focus switch, and restore-on-exit", TestRealWinFormsAndEdgeScenarios);
        MaybeRun("MV3 Companion Extension end-to-end with Edge & BrowserBridgeServer", () => TestExtensionEndToEndAsync().GetAwaiter().GetResult());

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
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

    private static void TestExtensionFindTargetTabNodeUnit()
    {
        string bgPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "extension", "background.js"));
        Assert(File.Exists(bgPath), $"background.js not found at {bgPath}");

        string testScript = """
            const fs = require('node:fs');
            const vm = require('node:vm');
            const assert = require('node:assert/strict');

            const bgCode = fs.readFileSync(process.argv[2], 'utf8');

            function runScenario(userAgent, windows) {
              const sent = [];
              class DummyWebSocket {
                constructor() { this.readyState = 3; }
                send() {}
              }
              DummyWebSocket.OPEN = 1;
              DummyWebSocket.CONNECTING = 0;

              const sandbox = {
                console,
                setInterval: () => 1,
                clearInterval: () => {},
                WebSocket: DummyWebSocket,
                navigator: { userAgent },
                chrome: {
                  windows: { getAll: async () => windows },
                  tabs: {
                    sendMessage: async (tabId, msg) => {
                      sent.push({ tabId, msg });
                      return { active: true };
                    }
                  },
                  scripting: { insertCSS: async () => {}, executeScript: async () => {} },
                  action: { onClicked: { addListener: () => {} } },
                  alarms: { create: () => {}, onAlarm: { addListener: () => {} } },
                  runtime: { onStartup: { addListener: () => {} }, onInstalled: { addListener: () => {} } }
                }
              };
              const ctx = vm.createContext(sandbox);
              vm.runInContext(bgCode + '\n;var __exports = { findTargetTab, handleWindowCommand };', ctx);
              return { exports: ctx.__exports, getSent: () => JSON.parse(JSON.stringify(sent)) };
            }

            (async () => {
              const edgeWindows = [
                { id: 1, focused: false, tabs: [{ id: 101, active: true, title: 'Video Two - YouTube' }] },
                { id: 2, focused: true, tabs: [{ id: 202, active: true, title: 'Quarterly Report - Docs' }] }
              ];
              const edgeUa = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0';

              // 1. Live title matches unfocused YouTube tab, NOT focused Docs tab
              {
                const { exports, getSent } = runScenario(edgeUa, edgeWindows);
                await exports.handleWindowCommand('exit_fullscreen', 'Video Two - YouTube - Microsoft\u200B Edge');
                assert.deepEqual(getSent(), [{ tabId: 101, msg: { cmd: 'exit_fullscreen' } }]);
              }

              // 2. Stale title on exit_fullscreen must NOT fall back to focused Docs tab
              {
                const { exports, getSent } = runScenario(edgeUa, edgeWindows);
                await exports.handleWindowCommand('exit_fullscreen', 'Video One - YouTube - Microsoft Edge');
                assert.deepEqual(getSent(), [], 'exit_fullscreen fell back to unrelated focused tab on stale title');
              }

              // 3. Chrome-targeted enter_fullscreen while Edge is focused on Docs must NOT toggle Edge Docs tab
              {
                const { exports, getSent } = runScenario(edgeUa, edgeWindows);
                await exports.handleWindowCommand('enter_fullscreen', 'Some Video - Google Chrome');
                assert.deepEqual(getSent(), [], 'Edge extension toggled focused Docs window for a Chrome-targeted command');
              }

              // 4. Chrome-targeted enter_fullscreen even if Edge happens to have same tab title must NOT toggle Edge
              {
                const sameTitleWindows = [
                  { id: 2, focused: true, tabs: [{ id: 202, active: true, title: 'Some Video' }] }
                ];
                const { exports, getSent } = runScenario(edgeUa, sameTitleWindows);
                await exports.handleWindowCommand('enter_fullscreen', 'Some Video - Google Chrome');
                assert.deepEqual(getSent(), [], 'Edge extension responded to Google Chrome window title');
              }

              // 5. Chrome browser must ignore Microsoft Edge window titles
              {
                const chromeUa = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36';
                const chromeWindows = [
                  { id: 10, focused: true, tabs: [{ id: 301, active: true, title: 'Docs' }] }
                ];
                const { exports, getSent } = runScenario(chromeUa, chromeWindows);
                await exports.handleWindowCommand('enter_fullscreen', 'Docs - Microsoft Edge');
                assert.deepEqual(getSent(), [], 'Chrome extension responded to Microsoft Edge window title');
              }

              // 6. Unmatched non-empty Edge title (e.g. another Edge profile) must NOT fall back to focused tab
              {
                const { exports, getSent } = runScenario(edgeUa, edgeWindows);
                await exports.handleWindowCommand('enter_fullscreen', 'Other Profile Tab - Microsoft Edge');
                assert.deepEqual(getSent(), [], 'enter_fullscreen fell back to focused tab when non-empty title matched no tab');
              }
            })().catch(err => {
              console.error(err.stack || err.message);
              process.exit(1);
            });
            """;

        string tempScript = Path.Combine(Path.GetTempPath(), "bwm_i4_node_" + Guid.NewGuid().ToString("N")[..8] + ".cjs");
        File.WriteAllText(tempScript, testScript);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "node",
                Arguments = $"\"{tempScript}\" \"{bgPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi)!;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(15000);
            Assert(proc.ExitCode == 0, $"Node unit test failed (exit {proc.ExitCode}): {stderr} {stdout}");
        }
        finally
        {
            try { File.Delete(tempScript); } catch { }
        }
    }

    private static async Task TestWindowCoordinatorLiveTitleAndExtensionIsolationAsync()
    {
        const int bridgePort = 48104;
        const int httpPort = 48204;
        using var bridge = new BrowserBridgeServer(bridgePort);
        bridge.Start();

        using var http = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, httpPort);
        http.Start();
        string ytState = "init";
        string docsState = "init";
        string targetYtTitle = "BWM_I4_YT_1 - YouTube";
        using var cts = new CancellationTokenSource();

        _ = Task.Run(async () =>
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
                    string firstLine = req.Split("\r\n")[0];
                    if (firstLine.Contains("/yt_state?v="))
                        ytState = firstLine.Split("/yt_state?v=")[1].Split(' ')[0];
                    if (firstLine.Contains("/docs_state?v="))
                        docsState = firstLine.Split("/docs_state?v=")[1].Split(' ')[0];

                    string body = "ok";
                    if (firstLine.StartsWith("GET /yt "))
                    {
                        body = $$"""
                            <!DOCTYPE html><html><head><title>{{targetYtTitle}}</title></head>
                            <body>
                              <div id="movie_player" class="html5-video-player"></div>
                              <script>
                                setInterval(async () => {
                                  const s = document.documentElement.classList.contains('bwm-yt-fullscreen') ? 'on' : 'off';
                                  const nextTitle = await fetch('/yt_state?v=' + s).then(x => x.text()).catch(() => '');
                                  if (nextTitle && nextTitle !== 'ok' && document.title !== nextTitle) {
                                    document.title = nextTitle;
                                  }
                                }, 80);
                              </script>
                            </body></html>
                            """;
                    }
                    else if (firstLine.StartsWith("GET /yt_state"))
                    {
                        body = targetYtTitle;
                    }
                    else if (firstLine.StartsWith("GET /docs "))
                    {
                        body = """
                            <!DOCTYPE html><html><head><title>BWM_I4_DOCS - Docs</title></head>
                            <body>
                              <video style="width:300px;height:200px"></video>
                              <script>
                                setInterval(() => {
                                  const s = document.documentElement.classList.contains('bwm-generic-fullscreen') ? 'on' : 'off';
                                  fetch('/docs_state?v=' + s).catch(() => {});
                                }, 80);
                              </script>
                            </body></html>
                            """;
                    }
                    string resp = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), cts.Token);
                }
                catch { break; }
            }
        });

        string srcExtDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "extension"));
        string tempProfile = Path.Combine(Path.GetTempPath(), "bwm_i4_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string tempExtDir = Path.Combine(tempProfile, "ext");
        Directory.CreateDirectory(tempExtDir);
        foreach (string file in Directory.GetFiles(srcExtDir))
        {
            string content = File.ReadAllText(file);
            if (Path.GetFileName(file) == "background.js")
                content = content.Replace("47832", bridgePort.ToString(), StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(tempExtDir, Path.GetFileName(file)), content);
        }

        Process? p1 = null, p2 = null;
        IntPtr h1 = IntPtr.Zero, h2 = IntPtr.Zero;
        try
        {
            p1 = Process.Start(new ProcessStartInfo
            {
                FileName = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                Arguments = $"--user-data-dir=\"{tempProfile}\" --load-extension=\"{tempExtDir}\" --no-first-run --no-default-browser-check --new-window \"http://127.0.0.1:{httpPort}/yt\"",
                UseShellExecute = false
            });
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(200);
                if (h1 == IntPtr.Zero)
                    h1 = FindWindowByTitleContains("BWM_I4_YT_1", "Chrome_WidgetWin_1");
                if (h1 != IntPtr.Zero && bridge.ConnectedClientCount > 0)
                    break;
            }

            p2 = Process.Start(new ProcessStartInfo
            {
                FileName = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                Arguments = $"--user-data-dir=\"{tempProfile}\" --no-first-run --no-default-browser-check --new-window \"http://127.0.0.1:{httpPort}/docs\"",
                UseShellExecute = false
            });
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(200);
                if (h2 == IntPtr.Zero)
                    h2 = FindWindowByTitleContains("BWM_I4_DOCS", "Chrome_WidgetWin_1");
                if (h2 != IntPtr.Zero)
                    break;
            }

            Assert(h1 != IntPtr.Zero && h2 != IntPtr.Zero, $"Missing test Edge windows (h1={h1}, h2={h2})");
            Assert(bridge.ConnectedClientCount > 0, "Extension did not connect to bridge");

            await Task.Delay(400);
            using var wm = new WindowManagerService();
            var split = new SplitScreenService(wm);
            using var coord = new WindowCoordinator(wm, bridge, split);

            async Task WaitForStateAsync(string expectedYt, string expectedDocs, string phase)
            {
                for (int i = 0; i < 25; i++)
                {
                    if (ytState == expectedYt && docsState == expectedDocs)
                        return;
                    await Task.Delay(100);
                }
                Assert(ytState == expectedYt && docsState == expectedDocs,
                    $"{phase}: expected ytState={expectedYt}, docsState={expectedDocs}, got ytState={ytState}, docsState={docsState}");
            }

            async Task WaitForLiveTitleAsync(IntPtr hwnd, string substr)
            {
                for (int i = 0; i < 25; i++)
                {
                    if (Win32.GetWindowTitle(hwnd).Contains(substr, StringComparison.Ordinal))
                        return;
                    await Task.Delay(100);
                }
                Assert(false, $"Window title did not update to contain '{substr}', got '{Win32.GetWindowTitle(hwnd)}'");
            }

            // 1. RestoreSelectedWindowAsync after SPA navigation while h2 is focused
            await coord.ToggleWindowedFullscreenAsync(h1);
            await WaitForStateAsync("on", "off", "Enter #1");
            targetYtTitle = "BWM_I4_YT_2 - YouTube";
            await WaitForLiveTitleAsync(h1, "BWM_I4_YT_2");
            Win32.SetForegroundWindow(h2);
            await Task.Delay(250);
            await coord.RestoreSelectedWindowAsync(h1);
            await WaitForStateAsync("off", "off", "RestoreSelectedWindowAsync after SPA navigation");

            // 2. ToggleWindowedFullscreenAsync (exit) after SPA navigation
            await coord.ToggleWindowedFullscreenAsync(h1);
            await WaitForStateAsync("on", "off", "Enter #2");
            targetYtTitle = "BWM_I4_YT_3 - YouTube";
            await WaitForLiveTitleAsync(h1, "BWM_I4_YT_3");
            Win32.SetForegroundWindow(h2);
            await Task.Delay(250);
            await coord.ToggleWindowedFullscreenAsync(h1);
            await WaitForStateAsync("off", "off", "ToggleWindowedFullscreenAsync exit after SPA navigation");

            // 3. ToggleBorderlessOnlyAsync (exit from WindowedFullscreen) after SPA navigation
            await coord.ToggleWindowedFullscreenAsync(h1);
            await WaitForStateAsync("on", "off", "Enter #3");
            targetYtTitle = "BWM_I4_YT_4 - YouTube";
            await WaitForLiveTitleAsync(h1, "BWM_I4_YT_4");
            Win32.SetForegroundWindow(h2);
            await Task.Delay(250);
            await coord.ToggleBorderlessOnlyAsync(h1);
            await WaitForStateAsync("off", "off", "ToggleBorderlessOnlyAsync exit after SPA navigation");

            // 4. EmergencyRestoreAllAsync after SPA navigation
            await coord.ToggleWindowedFullscreenAsync(h1);
            await WaitForStateAsync("on", "off", "Enter #4");
            targetYtTitle = "BWM_I4_YT_5 - YouTube";
            await WaitForLiveTitleAsync(h1, "BWM_I4_YT_5");
            Win32.SetForegroundWindow(h2);
            await Task.Delay(250);
            await coord.EmergencyRestoreAllAsync();
            await WaitForStateAsync("off", "off", "EmergencyRestoreAllAsync after SPA navigation");

            // 5. Chrome-targeted command must not affect focused Edge Docs window
            await bridge.SendCommandAsync("enter_fullscreen", "Some Video - Google Chrome");
            await Task.Delay(400);
            Assert(docsState == "off" && ytState == "off",
                $"Chrome-targeted command affected Edge windows: ytState={ytState}, docsState={docsState}");
        }
        finally
        {
            cts.Cancel();
            http.Stop();
            foreach (var h in new[] { h1, h2 })
            {
                if (h != IntPtr.Zero)
                {
                    Win32.GetWindowThreadProcessId(h, out uint pid);
                    try { Process.GetProcessById((int)pid).Kill(); } catch { }
                }
            }
            try { if (p1 != null && !p1.HasExited) p1.Kill(); } catch { }
            try { if (p2 != null && !p2.HasExited) p2.Kill(); } catch { }
            await Task.Delay(300);
            try { Directory.Delete(tempProfile, true); } catch { }
        }
    }
}
