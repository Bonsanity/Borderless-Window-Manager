using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Tests;

internal static class DisposalTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    public static void TestDisposeUnhooksBeforeRestoreAndGuardsMouseHook()
    {
        using var wm = new WindowManagerService();
        Assert(wm.HasActiveMouseHook && wm.HasActiveLocationHook && wm.HasActiveDestroyHook,
            "Expected Win32 hooks to be installed initially");

        // Simulate an active drag when Dispose starts
        wm.SetActiveDragStateForTest(new IntPtr(0x1234));

        bool hooksStillActiveBeforeRestore = false;
        Exception? hookExDuringRestore = null;

        wm.BeforeRestoreInDisposeHook = () =>
        {
            hooksStillActiveBeforeRestore = wm.HasActiveMouseHook || wm.HasActiveLocationHook || wm.HasActiveDestroyHook;
            try
            {
                wm.SimulateMouseHookForTest(Win32.WM_MOUSEMOVE, 120, 120);
            }
            catch (Exception ex)
            {
                hookExDuringRestore = ex;
            }
        };

        wm.Dispose();

        Assert(!hooksStillActiveBeforeRestore,
            "Mouse/WinEvent hooks must be unhooked BEFORE RestoreAllWindows() in Dispose()");
        Assert(hookExDuringRestore == null,
            $"OnLowLevelMouse during Dispose threw {hookExDuringRestore?.GetType().Name}: {hookExDuringRestore?.Message}");

        // Direct hook callback after Dispose must also never throw ObjectDisposedException
        wm.SimulateMouseHookForTest(Win32.WM_MOUSEMOVE, 200, 200);

        // Toggling OffScreenMovementEnabled after Dispose must not reinstall _mouseHook
        wm.OffScreenMovementEnabled = true;
        Assert(!wm.HasActiveMouseHook, "Mouse hook must not be reinstalled after Dispose()");
    }

    public static void TestDisposeWaitsCleanlyForSlowDragWorkerBeforeDisposingSignal()
    {
        using var wm = new WindowManagerService();
        using var workerEntered = new ManualResetEventSlim(false);
        using var allowWorkerExit = new ManualResetEventSlim(false);
        bool signalDisposedWhileWorkerStillRunning = false;

        wm.WorkerStepHook = () =>
        {
            workerEntered.Set();
            // Simulate a >500ms operation in DragWorkerLoop (700ms)
            Thread.Sleep(700);
            signalDisposedWhileWorkerStillRunning = wm.IsDragSignalDisposed;
            allowWorkerExit.Set();
        };

        wm.SetActiveDragStateForTest(new IntPtr(0x1234));
        wm.SimulateMouseHookForTest(Win32.WM_MOUSEMOVE, 150, 150);

        Assert(workerEntered.Wait(2000), "DragWorkerLoop did not start processing move");

        wm.Dispose();

        Assert(allowWorkerExit.IsSet, "Dispose() returned before slow DragWorkerLoop completed (>500ms)");
        Assert(!wm.IsDragWorkerAlive, "DragWorkerThread should have exited before Dispose() returned");
        Assert(!signalDisposedWhileWorkerStillRunning,
            "_dragSignal must NOT be disposed while DragWorkerLoop is still running");
        Assert(wm.LastWorkerException == null,
            $"DragWorkerLoop threw {wm.LastWorkerException?.GetType().Name}: {wm.LastWorkerException?.Message}");
    }
}
