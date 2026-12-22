using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;
using BorderlessWindowManager.UI;
using Microsoft.Win32;

namespace BorderlessWindowManager.Tests;

internal static class UiRegressionTests
{
    public static void TestTrayDisposeAndSessionEndingCleanup()
    {
        const int testPort = 48110;
        var settings = new AppSettings
        {
            BridgePort = testPort,
            ShowNotifications = false,
            OffScreenMovementDefault = false,
            ToggleWindowedFullscreen = new HotkeyBinding(),
            RestoreSelectedWindow = new HotkeyBinding(),
            ToggleOffScreenMovement = new HotkeyBinding(),
            SplitFiftyFifty = new HotkeyBinding(),
            EmergencyRestoreAll = new HotkeyBinding(),
            SplitSeventyThirty = new HotkeyBinding()
        };

        var disposeMethod = typeof(TrayApplicationContext).GetMethod(
            "Dispose",
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(bool)]);
        if (disposeMethod?.DeclaringType != typeof(TrayApplicationContext))
            throw new Exception($"TrayApplicationContext must override Dispose(bool), declaring type was {disposeMethod?.DeclaringType?.Name}.");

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
                throw new Exception("Could not locate isolated child test window.");

            long origStyle = Win32.GetWindowLongPtr(childHwnd, Win32.GWL_STYLE).ToInt64();

            // 1. Dispose() without ExitThread() must restore windows and free the bridge port
            var ctx1 = new TrayApplicationContext(settings);
            if (!ctx1.WindowManager.EnableBorderless(childHwnd, WindowModificationMode.Borderless))
                throw new Exception("Failed to enable borderless on child window (phase 1).");
            if (ctx1.WindowManager.ManagedWindows.Count != 1)
                throw new Exception("Expected 1 tracked window before Dispose().");

            ctx1.Dispose();
            ctx1.Dispose(); // idempotent
            ctx1.ExitThread(); // calling ExitThread after Dispose must also be safe

            if (ctx1.WindowManager.ManagedWindows.Count != 0)
                throw new Exception("Dispose() did not restore modified windows.");

            long restoredStyle = Win32.GetWindowLongPtr(childHwnd, Win32.GWL_STYLE).ToInt64();
            if ((restoredStyle & Win32.WS_CAPTION) != (origStyle & Win32.WS_CAPTION))
                throw new Exception("Child window caption style was not restored on Dispose().");

            AssertPortIsFree(testPort);

            // 2. SessionEnding must restore modified windows immediately
            using (var ctx2 = new TrayApplicationContext(settings))
            {
                if (!ctx2.WindowManager.EnableBorderless(childHwnd, WindowModificationMode.Borderless))
                    throw new Exception("Failed to enable borderless on child window (phase 2).");

                ctx2.OnSessionEnding(null, new SessionEndingEventArgs(SessionEndReasons.Logoff));

                if (ctx2.WindowManager.ManagedWindows.Count != 0)
                    throw new Exception("OnSessionEnding did not restore modified windows.");

                long sessionRestoredStyle = Win32.GetWindowLongPtr(childHwnd, Win32.GWL_STYLE).ToInt64();
                if ((sessionRestoredStyle & Win32.WS_CAPTION) != (origStyle & Win32.WS_CAPTION))
                    throw new Exception("Child window caption style was not restored on OnSessionEnding.");
            }

            AssertPortIsFree(testPort);

            // 3. Program.cs pattern: Application.Exit() exits Application.Run(ctx) without ExitThreadCore(), then using-Dispose cleans up
            using (var ctx3 = new TrayApplicationContext(settings))
            {
                if (!ctx3.WindowManager.EnableBorderless(childHwnd, WindowModificationMode.Borderless))
                    throw new Exception("Failed to enable borderless on child window (phase 3).");

                using var exitTimer = new System.Windows.Forms.Timer { Interval = 50 };
                exitTimer.Tick += (_, _) =>
                {
                    exitTimer.Stop();
                    Application.Exit();
                };
                exitTimer.Start();
                Application.Run(ctx3);
            }

            if ((Win32.GetWindowLongPtr(childHwnd, Win32.GWL_STYLE).ToInt64() & Win32.WS_CAPTION) != (origStyle & Win32.WS_CAPTION))
                throw new Exception("Application.Exit() + using-Dispose did not restore modified window.");

            AssertPortIsFree(testPort);
        }
        finally
        {
            try { if (childProc != null && !childProc.HasExited) childProc.Kill(); } catch { }
            childProc?.Dispose();
        }
    }

    private static void AssertPortIsFree(int port)
    {
        using var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
    }
}
