using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

internal enum DragMode
{
    None,
    Move,
    Resize
}

internal interface IMouseHookInput
{
    bool IsAltDown();
    bool IsDragButtonDown(DragMode mode);
    IntPtr GetRootWindowAtPoint(Win32.POINT pt);
    bool CanQuickDrag(IntPtr rootHwnd);
}

internal sealed class MouseDragHookState
{
    private readonly object _sync = new();
    private DragMode _mode = DragMode.None;
    private IntPtr _dragHwnd = IntPtr.Zero;
    private bool _suppressNextRightUp;
    private bool _suppressNextLeftUp;

    private bool _pendingDragStart;
    private IntPtr _pendingStartHwnd;
    private DragMode _pendingStartMode;
    private Win32.POINT _pendingStartCursor;
    private bool _pendingDragMove;
    private Win32.POINT _pendingMoveCursor;
    private bool _pendingDragEnd;

    public DragMode Mode => _mode;
    public IntPtr DragHwnd => _dragHwnd;
    public bool SuppressNextLeftUp => _suppressNextLeftUp;
    public bool SuppressNextRightUp => _suppressNextRightUp;

    public bool HandleMouseEvent(
        int msg,
        Win32.POINT pt,
        bool offScreenMovementEnabled,
        Func<IntPtr, bool> isTrackedWindow,
        IMouseHookInput input,
        out bool signalWorker)
    {
        signalWorker = false;

        if (msg == Win32.WM_MOUSEMOVE)
        {
            if (_mode != DragMode.None && _dragHwnd != IntPtr.Zero)
            {
                if (!input.IsDragButtonDown(_mode))
                {
                    EndDragFromHook(out signalWorker);
                    return false;
                }

                lock (_sync)
                {
                    _pendingMoveCursor = pt;
                    _pendingDragMove = true;
                }
                signalWorker = true;
            }
        }
        else if (msg == Win32.WM_LBUTTONUP && _mode == DragMode.Move)
        {
            bool suppress = _suppressNextLeftUp;
            EndDragFromHook(out signalWorker);
            return suppress;
        }
        else if (msg == Win32.WM_RBUTTONUP && _mode == DragMode.Resize)
        {
            bool suppress = _suppressNextRightUp;
            EndDragFromHook(out signalWorker);
            return suppress;
        }
        else if ((msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN) &&
                 _mode == DragMode.None &&
                 input.IsAltDown())
        {
            IntPtr rootHwnd = input.GetRootWindowAtPoint(pt);
            if (rootHwnd != IntPtr.Zero && input.CanQuickDrag(rootHwnd))
            {
                bool allowDrag = offScreenMovementEnabled || isTrackedWindow(rootHwnd);
                if (allowDrag)
                {
                    DragMode mode = msg == Win32.WM_LBUTTONDOWN ? DragMode.Move : DragMode.Resize;
                    _dragHwnd = rootHwnd;
                    _mode = mode;
                    if (mode == DragMode.Move)
                        _suppressNextLeftUp = true;
                    else
                        _suppressNextRightUp = true;

                    lock (_sync)
                    {
                        _pendingStartHwnd = rootHwnd;
                        _pendingStartMode = mode;
                        _pendingStartCursor = pt;
                        _pendingDragStart = true;
                        _pendingDragMove = false;
                        _pendingDragEnd = false;
                    }
                    signalWorker = true;
                    return true;
                }
            }
        }

        return false;
    }

    public void DequeuePending(
        out bool doStart,
        out IntPtr startHwnd,
        out DragMode startMode,
        out Win32.POINT startCursor,
        out bool doMove,
        out Win32.POINT moveCursor,
        out bool doEnd)
    {
        doStart = false;
        doMove = false;
        doEnd = false;
        startHwnd = IntPtr.Zero;
        startMode = DragMode.None;
        startCursor = default;
        moveCursor = default;

        lock (_sync)
        {
            if (_pendingDragEnd)
            {
                doEnd = true;
                _pendingDragEnd = false;
                _pendingDragStart = false;
                _pendingDragMove = false;
            }
            if (_pendingDragStart)
            {
                doStart = true;
                startHwnd = _pendingStartHwnd;
                startMode = _pendingStartMode;
                startCursor = _pendingStartCursor;
                _pendingDragStart = false;
            }
            if (_pendingDragMove)
            {
                doMove = true;
                moveCursor = _pendingMoveCursor;
                _pendingDragMove = false;
            }
        }
    }

    private void EndDragFromHook(out bool signalWorker)
    {
        _mode = DragMode.None;
        _dragHwnd = IntPtr.Zero;
        _suppressNextLeftUp = false;
        _suppressNextRightUp = false;
        lock (_sync)
        {
            _pendingDragEnd = true;
            _pendingDragMove = false;
        }
        signalWorker = true;
    }
}
