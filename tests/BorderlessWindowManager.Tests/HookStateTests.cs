using System.Drawing;
using System.Windows.Forms;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Tests;

internal static class HookStateTests
{
    private sealed class FakeMouseHookInput : IMouseHookInput
    {
        public bool AltDown { get; set; }
        public bool LeftDown { get; set; }
        public bool RightDown { get; set; }
        public IntPtr RootHwnd { get; set; }
        public bool AllowQuickDrag { get; set; } = true;

        public bool IsAltDown() => AltDown;

        public bool IsDragButtonDown(DragMode mode) => mode switch
        {
            DragMode.Move => LeftDown,
            DragMode.Resize => RightDown,
            _ => false
        };

        public IntPtr GetRootWindowAtPoint(Win32.POINT pt) => RootHwnd;
        public bool CanQuickDrag(IntPtr rootHwnd) => AllowQuickDrag;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    public static void TestSecondaryClickDuringActiveDragDoesNotOverwriteOrStrandSuppress()
    {
        var state = new MouseDragHookState();
        var h1 = new IntPtr(0x1111);
        var h2 = new IntPtr(0x2222);
        var input = new FakeMouseHookInput
        {
            AltDown = true,
            LeftDown = true,
            RootHwnd = h1
        };

        bool swallowedStart = state.HandleMouseEvent(
            Win32.WM_LBUTTONDOWN,
            new Win32.POINT { X = 100, Y = 100 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out bool signalStart);

        Assert(swallowedStart && signalStart, "Expected initial Alt+LeftDown to start Move drag");
        Assert(state.Mode == DragMode.Move && state.DragHwnd == h1 && state.SuppressNextLeftUp,
            "Unexpected initial Move state");

        // Drain initial start
        state.DequeuePending(out _, out _, out _, out _, out _, out _, out _);

        // Now press Right button while still in Move drag
        input.RightDown = true;
        input.RootHwnd = h2;
        bool swallowedRight = state.HandleMouseEvent(
            Win32.WM_RBUTTONDOWN,
            new Win32.POINT { X = 110, Y = 110 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);

        Assert(!swallowedRight, "Secondary mouse-down during active Move drag should not be swallowed");
        Assert(state.Mode == DragMode.Move, $"Expected DragMode.Move to stay active, got {state.Mode}");
        Assert(state.DragHwnd == h1, $"Expected DragHwnd {h1}, got {state.DragHwnd}");
        Assert(state.SuppressNextLeftUp, "Expected SuppressNextLeftUp to stay true for active Move drag");
        Assert(!state.SuppressNextRightUp, "Expected SuppressNextRightUp to remain false");

        // Releasing right button should pass through; releasing left button ends Move cleanly
        input.RightDown = false;
        bool swallowedRightUp = state.HandleMouseEvent(
            Win32.WM_RBUTTONUP,
            new Win32.POINT { X = 110, Y = 110 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);
        Assert(!swallowedRightUp, "Unrelated right-up should not be swallowed during Move");

        input.LeftDown = false;
        bool swallowedLeftUp = state.HandleMouseEvent(
            Win32.WM_LBUTTONUP,
            new Win32.POINT { X = 110, Y = 110 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out bool signalEnd);
        Assert(swallowedLeftUp && signalEnd, "Expected matching LeftUp to end Move and be swallowed");
        Assert(state.Mode == DragMode.None && !state.SuppressNextLeftUp, "Expected clean idle state after LeftUp");

        // Symmetric: Alt+LeftDown during active Resize drag must also be ignored without stranding SuppressNextRightUp
        input.AltDown = true;
        input.RightDown = true;
        input.RootHwnd = h1;
        bool startedResize = state.HandleMouseEvent(
            Win32.WM_RBUTTONDOWN,
            new Win32.POINT { X = 120, Y = 120 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);
        Assert(startedResize && state.Mode == DragMode.Resize && state.SuppressNextRightUp, "Expected Resize start");

        input.LeftDown = true;
        bool swallowedLeftDuringResize = state.HandleMouseEvent(
            Win32.WM_LBUTTONDOWN,
            new Win32.POINT { X = 125, Y = 125 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);
        Assert(!swallowedLeftDuringResize && state.Mode == DragMode.Resize && state.SuppressNextRightUp && !state.SuppressNextLeftUp,
            "Left-down during active Resize drag must be ignored without stranding right-up suppression");

        input.RightDown = false;
        bool swallowedResizeEnd = state.HandleMouseEvent(
            Win32.WM_RBUTTONUP,
            new Win32.POINT { X = 125, Y = 125 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);
        Assert(swallowedResizeEnd && state.Mode == DragMode.None && !state.SuppressNextRightUp,
            "Expected matching RightUp to end Resize cleanly");
    }

    public static void TestMouseMoveAutoEndsStaleDragWhenButtonUpMissed()
    {
        var state = new MouseDragHookState();
        var h1 = new IntPtr(0x3333);
        var input = new FakeMouseHookInput
        {
            AltDown = true,
            LeftDown = true,
            RootHwnd = h1
        };

        state.HandleMouseEvent(
            Win32.WM_LBUTTONDOWN,
            new Win32.POINT { X = 50, Y = 50 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);
        state.DequeuePending(out _, out _, out _, out _, out _, out _, out _);

        // Simulate missed WM_LBUTTONUP (button was released in UAC/elevated window)
        input.AltDown = false;
        input.LeftDown = false;
        bool swallowedMove = state.HandleMouseEvent(
            Win32.WM_MOUSEMOVE,
            new Win32.POINT { X = 250, Y = 250 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out bool signalMove);

        Assert(!swallowedMove, "WM_MOUSEMOVE should never be swallowed");
        Assert(signalMove, "Stale drag auto-end should signal worker to clear drag state");
        Assert(state.Mode == DragMode.None, $"Expected stale Move drag to auto-end, got {state.Mode}");
        Assert(state.DragHwnd == IntPtr.Zero, "Expected DragHwnd cleared on stale auto-end");
        Assert(!state.SuppressNextLeftUp && !state.SuppressNextRightUp,
            "Expected suppression flags cleared when stale drag auto-ends");

        state.DequeuePending(out _, out _, out _, out _, out bool doMove, out _, out bool doEnd);
        Assert(doEnd && !doMove, $"Expected worker end without move, got doEnd={doEnd}, doMove={doMove}");

        // Symmetric check for Resize
        input.AltDown = true;
        input.RightDown = true;
        state.HandleMouseEvent(
            Win32.WM_RBUTTONDOWN,
            new Win32.POINT { X = 60, Y = 60 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out _);
        state.DequeuePending(out _, out _, out _, out _, out _, out _, out _);

        input.AltDown = false;
        input.RightDown = false;
        state.HandleMouseEvent(
            Win32.WM_MOUSEMOVE,
            new Win32.POINT { X = 260, Y = 260 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out bool signalResizeEnd);

        Assert(signalResizeEnd && state.Mode == DragMode.None && !state.SuppressNextRightUp,
            "Expected stale Resize drag to auto-end and clear SuppressNextRightUp");
    }

    public static void TestCanQuickDragWindowRejectsTinyAndElevatedWindows()
    {
        using var tinyForm = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            MinimumSize = Size.Empty,
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(100, 100, 30, 30),
            ShowInTaskbar = false
        };
        tinyForm.Show();
        Application.DoEvents();

        bool allowTiny = WindowManagerService.CanQuickDragWindow(
            tinyForm.Handle,
            allowOwnProcess: true,
            isElevatedCheck: _ => false);
        Assert(!allowTiny, "CanQuickDragWindow must reject tiny (<50x50) windows");

        using var normalForm = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(150, 150, 200, 150),
            ShowInTaskbar = false
        };
        normalForm.Show();
        Application.DoEvents();

        bool allowNormal = WindowManagerService.CanQuickDragWindow(
            normalForm.Handle,
            allowOwnProcess: true);
        Assert(allowNormal, "CanQuickDragWindow should allow visible >=50x50 non-elevated windows");

        bool allowElevated = WindowManagerService.CanQuickDragWindow(
            normalForm.Handle,
            allowOwnProcess: true,
            isElevatedCheck: _ => true);
        Assert(!allowElevated, "CanQuickDragWindow must reject elevated windows before swallowing clicks");

        Assert(Win32.IsProcessHigherIntegrityOrInaccessible(4), "System PID 4 must be treated as higher integrity / inaccessible");
        Assert(!Win32.IsProcessHigherIntegrityOrInaccessible((uint)Environment.ProcessId), "Current process must not be treated as higher integrity");

        // Verify hook does not swallow click when CanQuickDrag returns false
        var state = new MouseDragHookState();
        var input = new FakeMouseHookInput
        {
            AltDown = true,
            LeftDown = true,
            RootHwnd = tinyForm.Handle,
            AllowQuickDrag = false
        };
        bool swallowed = state.HandleMouseEvent(
            Win32.WM_LBUTTONDOWN,
            new Win32.POINT { X = 110, Y = 110 },
            offScreenMovementEnabled: true,
            _ => false,
            input,
            out bool signaled);
        Assert(!swallowed && !signaled && state.Mode == DragMode.None,
            "Ineligible window click must not be swallowed or start drag");
    }
}
