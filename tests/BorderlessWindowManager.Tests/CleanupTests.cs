using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;
using BorderlessWindowManager.UI;

namespace BorderlessWindowManager.Tests;

internal static class CleanupTests
{
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private const uint GR_GDIOBJECTS = 0;
    private const uint GR_USEROBJECTS = 1;

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    public static void TestCreateAppIconDoesNotLeakGdiOrUserHandles()
    {
        // Warm up GDI+/icon creation before baseline measurement
        using (TrayApplicationContext.CreateAppIcon()) { }

        IntPtr proc = GetCurrentProcess();
        uint gdiBefore = GetGuiResources(proc, GR_GDIOBJECTS);
        uint userBefore = GetGuiResources(proc, GR_USEROBJECTS);

        for (int i = 0; i < 50; i++)
        {
            using var icon = TrayApplicationContext.CreateAppIcon();
        }

        uint gdiAfter = GetGuiResources(proc, GR_GDIOBJECTS);
        uint userAfter = GetGuiResources(proc, GR_USEROBJECTS);

        int gdiDelta = (int)gdiAfter - (int)gdiBefore;
        int userDelta = (int)userAfter - (int)userBefore;

        Assert(gdiDelta <= 2 && userDelta <= 2,
            $"CreateAppIcon leaked handles over 50 iterations: GDI delta={gdiDelta}, USER delta={userDelta}");
    }

    public static void TestBrowserBridgeServerDisposesTcpListener()
    {
        var bridge = new BrowserBridgeServer(0);
        bridge.Start();

        var listenerField = typeof(BrowserBridgeServer).GetField("_listener", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(listenerField != null, "Expected BrowserBridgeServer._listener field");
        object? listenerBefore = listenerField!.GetValue(bridge);
        Assert(listenerBefore != null, "Expected _listener to be initialized after Start()");

        bridge.Dispose();

        object? listenerAfter = listenerField.GetValue(bridge);
        Assert(listenerAfter == null, "BrowserBridgeServer.Dispose() should dispose and clear _listener");
    }

    public static void TestWindowManagerLastRegionSizesIsConcurrentDictionary()
    {
        var field = typeof(WindowManagerService).GetField("_lastRegionSizes", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert(field != null, "Expected WindowManagerService._lastRegionSizes field");
        Assert(field!.FieldType == typeof(ConcurrentDictionary<IntPtr, (int Width, int Height)>),
            $"Expected ConcurrentDictionary for _lastRegionSizes, got {field.FieldType.Name}");
    }

    public static void TestDeadWin32AndSnapshotDeclarationsRemoved()
    {
        Assert(typeof(WindowStateSnapshot).GetProperty("OriginalPlacement") == null,
            "Unused WindowStateSnapshot.OriginalPlacement should be removed");
        Assert(typeof(WindowStateSnapshot).GetProperty("OriginalDpi") == null,
            "Unused WindowStateSnapshot.OriginalDpi should be removed");
        Assert(typeof(Win32).GetField("WM_GETOBJECT") == null,
            "Unused Win32.WM_GETOBJECT should be removed");
        Assert(typeof(Win32).GetField("SMTO_ABORTIFHUNG") == null,
            "Unused Win32.SMTO_ABORTIFHUNG should be removed");
        Assert(typeof(Win32).GetMethod("SendMessageTimeout") == null,
            "Unused Win32.SendMessageTimeout should be removed");
        Assert(typeof(Win32).GetNestedType("WINDOWPLACEMENT") == null,
            "Unused Win32.WINDOWPLACEMENT should be removed");
        Assert(typeof(Win32).GetMethod("GetWindowPlacement") == null,
            "Unused Win32.GetWindowPlacement should be removed");
        Assert(typeof(Win32).GetMethod("SetWindowPlacement") == null,
            "Unused Win32.SetWindowPlacement should be removed");
    }
}
