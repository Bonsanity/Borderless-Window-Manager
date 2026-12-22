using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Forms;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;
using Xunit;

namespace BorderlessWindowManager.Tests;

[Collection("DesktopUI")]
[Trait("Category", "E2E")]
public sealed class EdgeIntegrationTests
{
    [Fact]
    public void Win32_OffScreen_Borderless_Split_FocusSwitch_AndRestoreOnExit()
    {
        string? edgePath = BrowserLocator.FindEdgePath();
        Assert.False(string.IsNullOrEmpty(edgePath), "Microsoft Edge executable not found via BrowserLocator");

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
                FileName = edgePath!,
                Arguments = $"--user-data-dir=\"{tempProfile}\" --no-first-run --no-default-browser-check --new-window \"{new Uri(testHtml).AbsoluteUri}\"",
                UseShellExecute = false
            });

            rightAppProc = Process.Start(new ProcessStartInfo
            {
                FileName = edgePath!,
                Arguments = $"--user-data-dir=\"{tempProfileRight}\" --no-first-run --no-default-browser-check --new-window \"{new Uri(docsHtml).AbsoluteUri}\"",
                UseShellExecute = false
            });

            for (int i = 0; i < 40; i++)
            {
                Thread.Sleep(150);
                if (edgeHwnd == IntPtr.Zero)
                    edgeHwnd = BrowserLocator.FindWindowByTitleContains("BWM YouTube Sim", "Chrome_WidgetWin_1");
                if (rightHwnd == IntPtr.Zero)
                    rightHwnd = BrowserLocator.FindWindowByTitleContains("BWM Docs Sim", "Chrome_WidgetWin_1");
                if (edgeHwnd != IntPtr.Zero && rightHwnd != IntPtr.Zero)
                    break;
            }

            Assert.NotEqual(IntPtr.Zero, edgeHwnd);
            Assert.NotEqual(IntPtr.Zero, rightHwnd);

            using var wm = new WindowManagerService();
            var split = new SplitScreenService(wm);

            Win32.GetWindowRect(edgeHwnd, out var edgeOrigRect);
            long edgeOrigStyle = Win32.GetWindowLongPtr(edgeHwnd, Win32.GWL_STYLE).ToInt64();

            Win32.SetForegroundWindow(edgeHwnd);
            Thread.Sleep(500);
            bool hasInsets = false;
            int cL = 0, cT = 0;
            for (int w = 0; w < 20; w++)
            {
                if (WindowManagerService.TryGetChromiumViewportInsets(edgeHwnd, out cL, out cT, out _, out _, out _) && cT > 30)
                {
                    hasInsets = true;
                    break;
                }
                Thread.Sleep(200);
            }

            Assert.True(hasInsets && cT > 30, $"Expected Edge top chrome inset > 30px, got hasInsets={hasInsets}, cT={cT}");

            Assert.True(wm.EnableBorderless(edgeHwnd, WindowModificationMode.WindowedFullscreen), "EnableBorderless failed");
            Assert.True(split.ArrangeSplit(edgeHwnd, rightHwnd, 0.50), "ArrangeSplit 50/50 failed");
            Thread.Sleep(250);

            var edgeMon = Win32.GetMonitorInfoForWindow(edgeHwnd).rcWork;
            Win32.GetWindowRect(edgeHwnd, out var edgeSplitRect);
            var rightSplitDwm = Win32.GetDwmFrameBounds(rightHwnd);

            int visibleLeftEdge = edgeSplitRect.Left + cL;
            int visibleTopEdge = edgeSplitRect.Top + cT;
            Assert.True(Math.Abs(visibleLeftEdge - edgeMon.Left) <= 2, $"Visible Edge left {visibleLeftEdge} != {edgeMon.Left}");
            Assert.True(Math.Abs(visibleTopEdge - edgeMon.Top) <= 2, $"Visible Edge top {visibleTopEdge} != {edgeMon.Top}");
            Assert.True(edgeSplitRect.Top < 0, $"Expected Edge hidden chrome pushed above Y=0, got Top={edgeSplitRect.Top}");
            Assert.True(Math.Abs(rightSplitDwm.Left - (edgeMon.Left + edgeMon.Width / 2)) <= 3, $"Right app left {rightSplitDwm.Left} misaligned");

            Assert.True(split.ArrangeSplit(edgeHwnd, rightHwnd, 0.70), "ArrangeSplit 70/30 failed");
            Thread.Sleep(200);
            var right70Dwm = Win32.GetDwmFrameBounds(rightHwnd);
            int expected70SplitX = edgeMon.Left + (int)Math.Round(edgeMon.Width * 0.70);
            Assert.True(Math.Abs(right70Dwm.Left - expected70SplitX) <= 3, $"70/30 right left {right70Dwm.Left} != {expected70SplitX}");

            Win32.GetWindowRect(edgeHwnd, out var edge70Rect);
            Win32.SetForegroundWindow(rightHwnd);
            Thread.Sleep(250);
            Win32.GetWindowRect(edgeHwnd, out var edgeAfterFocus);
            Assert.Equal(edge70Rect.Left, edgeAfterFocus.Left);
            Assert.Equal(edge70Rect.Top, edgeAfterFocus.Top);
            Assert.Equal(edge70Rect.Width, edgeAfterFocus.Width);

            Assert.True(wm.MoveAndResizeRaw(rightHwnd, -50, -120, 700, 600), "MoveAndResizeRaw negative coords failed");
            Thread.Sleep(150);
            Win32.GetWindowRect(rightHwnd, out var offScreenRect);
            Assert.Equal(-50, offScreenRect.Left);
            Assert.Equal(-120, offScreenRect.Top);

            var screens = Screen.AllScreens;
            if (screens.Length > 1)
            {
                var sec = screens.First(s => !s.Primary).WorkingArea;
                var targetOnSec = Win32.RECT.FromXYWH(sec.Left, sec.Top, sec.Width / 2, sec.Height / 2);
                Assert.True(wm.MoveAndResizeVisibleBounds(rightHwnd, targetOnSec), "Multi-monitor move failed");
                Thread.Sleep(150);
                var movedDwm = Win32.GetDwmFrameBounds(rightHwnd);
                Assert.True(Math.Abs(movedDwm.Left - sec.Left) <= 4, $"Multi-monitor move left {movedDwm.Left} != {sec.Left}");
            }

            wm.Dispose();
            Thread.Sleep(250);

            Win32.GetWindowRect(edgeHwnd, out var edgeRestoredRect);
            long edgeRestoredStyle = Win32.GetWindowLongPtr(edgeHwnd, Win32.GWL_STYLE).ToInt64();
            const long frameMask = Win32.WS_CAPTION | Win32.WS_THICKFRAME | Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU;
            Assert.Equal(edgeOrigStyle & frameMask, edgeRestoredStyle & frameMask);
            Assert.True(Math.Abs(edgeRestoredRect.Left - edgeOrigRect.Left) <= 2 && Math.Abs(edgeRestoredRect.Top - edgeOrigRect.Top) <= 2,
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

    [Fact]
    public async Task CompanionExtension_EndToEnd_WithEdge_AndEphemeralPorts()
    {
        string? edgePath = BrowserLocator.FindEdgePath();
        Assert.False(string.IsNullOrEmpty(edgePath), "Microsoft Edge executable not found via BrowserLocator");

        using var bridge = new BrowserBridgeServer(0);
        bridge.Start();
        int bridgePort = bridge.Port;

        using var http = new TcpListener(IPAddress.Loopback, 0);
        http.Start();
        int httpPort = ((IPEndPoint)http.LocalEndpoint).Port;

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

        string srcExtDir = BrowserLocator.FindExtensionDirectory();
        string tempProfile = Path.Combine(Path.GetTempPath(), "bwm_ext_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string tempExtDir = Path.Combine(tempProfile, "ext");
        Directory.CreateDirectory(tempExtDir);
        foreach (string file in Directory.GetFiles(srcExtDir))
        {
            string content = File.ReadAllText(file);
            if (Path.GetFileName(file) == "background.js")
                content = content.Replace("47832", bridgePort.ToString(), StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(tempExtDir, Path.GetFileName(file)), content);
        }

        Process? edgeProc = null;
        IntPtr edgeHwnd = IntPtr.Zero;
        try
        {
            edgeProc = Process.Start(new ProcessStartInfo
            {
                FileName = edgePath!,
                Arguments = $"--user-data-dir=\"{tempProfile}\" --load-extension=\"{tempExtDir}\" --no-first-run --no-default-browser-check --new-window \"http://127.0.0.1:{httpPort}/watch\"",
                UseShellExecute = false
            });

            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(200);
                if (edgeHwnd == IntPtr.Zero)
                    edgeHwnd = BrowserLocator.FindWindowByTitleContains(pageTitle, "Chrome_WidgetWin_1");
                if (edgeHwnd != IntPtr.Zero && bridge.ConnectedClientCount > 0)
                    break;
            }

            Assert.NotEqual(IntPtr.Zero, edgeHwnd);
            Assert.True(bridge.ConnectedClientCount > 0, "MV3 Companion Extension did not connect to BrowserBridgeServer");

            await Task.Delay(400);
            string title = Win32.GetWindowTitle(edgeHwnd);
            await bridge.SendCommandAsync("enter_fullscreen", title);
            for (int i = 0; i < 20 && !sawEnter; i++) await Task.Delay(100);
            Assert.True(sawEnter, "Extension did not apply .bwm-yt-fullscreen on YouTube DOM");

            await bridge.SendCommandAsync("exit_fullscreen", title);
            for (int i = 0; i < 20 && !sawExit; i++) await Task.Delay(100);
            Assert.True(sawExit, "Extension did not remove .bwm-yt-fullscreen on exit_fullscreen");
        }
        finally
        {
            cts.Cancel();
            http.Stop();
            try { await serverTask; } catch { }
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
