using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.UI;

namespace BorderlessWindowManager.Tests;

internal static class UiRegressionTests
{
    private sealed class TrackingSyncContext(SynchronizationContext inner) : SynchronizationContext
    {
        private int _postCount;
        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            inner.Post(d, state);
        }

        public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);
    }

    public static void TestTrayUiMarshalingBeforeMenuHandleCreated()
    {
        var prevSync = SynchronizationContext.Current;
        using var wfSync = new WindowsFormsSynchronizationContext();
        var trackingSync = new TrackingSyncContext(wfSync);
        SynchronizationContext.SetSynchronizationContext(trackingSync);

        int uiThreadId = Environment.CurrentManagedThreadId;
        var settings = new AppSettings
        {
            BridgePort = 48108,
            ShowNotifications = false,
            OffScreenMovementDefault = false,
            ToggleWindowedFullscreen = new HotkeyBinding(),
            RestoreSelectedWindow = new HotkeyBinding(),
            ToggleOffScreenMovement = new HotkeyBinding(),
            SplitFiftyFifty = new HotkeyBinding(),
            EmergencyRestoreAll = new HotkeyBinding(),
            SplitSeventyThirty = new HotkeyBinding()
        };

        var ctx = new TrayApplicationContext(settings);
        try
        {
            var notifyIcon = (NotifyIcon)typeof(TrayApplicationContext)
                .GetField("_notifyIcon", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(ctx)!;
            var mnuStatus = (ToolStripMenuItem)typeof(TrayApplicationContext)
                .GetField("_mnuStatus", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(ctx)!;
            var wm = (WindowManagerService)typeof(TrayApplicationContext)
                .GetField("_windowManager", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(ctx)!;

            var menu = notifyIcon.ContextMenuStrip!;
            if (menu.IsHandleCreated)
                throw new Exception("Expected ContextMenuStrip handle not to be created before menu is shown.");

            var statusUpdateThreads = new List<int>();
            mnuStatus.TextChanged += (_, _) =>
            {
                lock (statusUpdateThreads)
                    statusUpdateThreads.Add(Environment.CurrentManagedThreadId);
            };

            // 1. Trigger BrowserBridgeServer.ClientCountChanged from background ThreadPool thread
            using (var client = new ClientWebSocket())
            {
                client.Options.SetRequestHeader("Origin", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
                var connectTask = client.ConnectAsync(new Uri("ws://127.0.0.1:48108"), CancellationToken.None);
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while ((!connectTask.IsCompleted || mnuStatus.Text == null || !mnuStatus.Text.Contains("Connected (1)", StringComparison.Ordinal))
                       && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(15);
                }
                connectTask.GetAwaiter().GetResult();
            }

            // Wait for disconnect status update too
            var disconnectDeadline = DateTime.UtcNow.AddSeconds(2);
            while ((mnuStatus.Text == null || !mnuStatus.Text.Contains("Standby", StringComparison.Ordinal))
                   && DateTime.UtcNow < disconnectDeadline)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }

            if (trackingSync.PostCount == 0)
                throw new Exception("MarshalUi executed ClientCountChanged without posting to UI SynchronizationContext.");

            lock (statusUpdateThreads)
            {
                if (statusUpdateThreads.Count == 0 || statusUpdateThreads.Any(t => t != uiThreadId))
                    throw new Exception($"ClientCountChanged updated UI off UI thread ({string.Join(",", statusUpdateThreads)} vs UI {uiThreadId}).");
                statusUpdateThreads.Clear();
            }

            int postsBeforeWindowEvent = trackingSync.PostCount;

            // 2. Trigger WindowManagerService.WindowStateChanged from a background thread on a separate child-process window
            Exception? bgException = null;
            var bgThread = new Thread(() =>
            {
                Process? childProc = null;
                IntPtr childHwnd = IntPtr.Zero;
                try
                {
                    childProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = Environment.ProcessPath!,
                        Arguments = "--child-window",
                        UseShellExecute = false
                    });
                    for (int i = 0; i < 40 && childHwnd == IntPtr.Zero; i++)
                    {
                        Thread.Sleep(50);
                        childProc!.Refresh();
                        if (childProc.MainWindowHandle != IntPtr.Zero && WindowManagerService.CanManageWindow(childProc.MainWindowHandle))
                            childHwnd = childProc.MainWindowHandle;
                    }
                    if (childHwnd == IntPtr.Zero)
                        throw new Exception("Could not find manageable child test window.");

                    if (!wm.EnableBorderless(childHwnd, BorderlessWindowManager.Core.WindowModificationMode.Borderless))
                        throw new Exception("Failed to enable borderless on background test window.");

                    Thread.Sleep(80);
                    wm.RestoreWindow(childHwnd);
                }
                catch (Exception ex)
                {
                    bgException = ex;
                }
                finally
                {
                    try { if (childProc != null && !childProc.HasExited) childProc.Kill(); } catch { }
                    childProc?.Dispose();
                }
            })
            {
                IsBackground = true
            };
            bgThread.Start();

            var bgDeadline = DateTime.UtcNow.AddSeconds(4);
            while (bgThread.IsAlive && DateTime.UtcNow < bgDeadline)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            bgThread.Join(1000);
            for (int i = 0; i < 10; i++)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }

            if (bgException != null)
                throw new Exception($"Background window test failed: {bgException.Message}", bgException);

            if (trackingSync.PostCount <= postsBeforeWindowEvent)
                throw new Exception("WindowStateChanged did not marshal via UI SynchronizationContext.Post.");

            lock (statusUpdateThreads)
            {
                if (statusUpdateThreads.Count == 0 || statusUpdateThreads.Any(t => t != uiThreadId))
                    throw new Exception($"WindowStateChanged updated UI off UI thread ({string.Join(",", statusUpdateThreads)} vs UI {uiThreadId}).");
            }
        }
        finally
        {
            ctx.ExitThread();
            ctx.Dispose();
            SynchronizationContext.SetSynchronizationContext(prevSync);
        }
    }
}
