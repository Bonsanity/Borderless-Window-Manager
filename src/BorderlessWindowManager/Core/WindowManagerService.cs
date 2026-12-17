using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

public sealed class WindowManagerService : IDisposable
{
    private readonly ConcurrentDictionary<IntPtr, WindowStateSnapshot> _snapshots = new();
    private readonly Dictionary<IntPtr, (int Width, int Height)> _lastRegionSizes = new();
    private readonly Win32.WinEventDelegate _winEventDelegate;
    private readonly Win32.LowLevelMouseProc _mouseHookDelegate;
    private readonly SynchronizationContext? _uiContext;

    private IntPtr _locationHook;
    private IntPtr _destroyHook;
    private IntPtr _mouseHook;
    private bool _offScreenMovementEnabled = true;
    private int _disposed;
    private readonly object _signalSync = new();
    private bool _signalDisposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal bool HasActiveMouseHook => _mouseHook != IntPtr.Zero;
    internal bool HasActiveLocationHook => _locationHook != IntPtr.Zero;
    internal bool HasActiveDestroyHook => _destroyHook != IntPtr.Zero;
    internal bool IsDragWorkerAlive => _dragWorkerThread.IsAlive;
    internal bool IsDragSignalDisposed => Volatile.Read(ref _signalDisposed);
    internal Action? BeforeRestoreInDisposeHook { get; set; }
    internal Action? WorkerStepHook { get; set; }
    internal Exception? LastWorkerException { get; private set; }

    // Alt-drag hook & off-hook background worker state
    private enum DragMode { None, Move, Resize }
    private DragMode _dragMode = DragMode.None;
    private IntPtr _dragHwnd = IntPtr.Zero;
    private bool _suppressNextRightUp;
    private bool _suppressNextLeftUp;

    private readonly object _dragSync = new();
    private readonly AutoResetEvent _dragSignal = new(false);
    private readonly Thread _dragWorkerThread;
    private bool _pendingDragStart;
    private IntPtr _pendingStartHwnd;
    private DragMode _pendingStartMode;
    private Win32.POINT _pendingStartCursor;
    private bool _pendingDragMove;
    private Win32.POINT _pendingMoveCursor;
    private bool _pendingDragEnd;
    private IntPtr _workerDragHwnd = IntPtr.Zero;
    private DragMode _workerDragMode = DragMode.None;
    private Win32.POINT _workerStartCursor;
    private Win32.RECT _workerStartRect;

    public event Action<IntPtr, string>? WindowStateChanged;
    public event Action<string>? StatusMessage;

    public bool OffScreenMovementEnabled
    {
        get => _offScreenMovementEnabled;
        set
        {
            _offScreenMovementEnabled = value;
            UpdateMouseHookState();
            StatusMessage?.Invoke(value
                ? "Off-screen movement enabled (Alt+LeftDrag move, Alt+RightDrag resize)"
                : "Off-screen movement disabled");
        }
    }

    public IReadOnlyCollection<WindowStateSnapshot> ManagedWindows => _snapshots.Values.ToArray();

    public WindowManagerService()
    {
        _uiContext = SynchronizationContext.Current;
        _winEventDelegate = OnWinEvent;
        _mouseHookDelegate = OnLowLevelMouse;

        _dragWorkerThread = new Thread(DragWorkerLoop)
        {
            IsBackground = true,
            Name = "BWM-DragWorker"
        };
        _dragWorkerThread.Start();

        InstallWinEventHooks();
        UpdateMouseHookState();
    }

    private void InstallWinEventHooks()
    {
        _locationHook = Win32.SetWinEventHook(
            Win32.EVENT_OBJECT_LOCATIONCHANGE,
            Win32.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _winEventDelegate,
            0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);

        _destroyHook = Win32.SetWinEventHook(
            Win32.EVENT_OBJECT_DESTROY,
            Win32.EVENT_OBJECT_DESTROY,
            IntPtr.Zero,
            _winEventDelegate,
            0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);
    }

    private void UpdateMouseHookState()
    {
        if (IsDisposed)
            return;

        if (_uiContext != null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => UpdateMouseHookState(), null);
            return;
        }

        if (IsDisposed)
            return;

        bool needHook = _offScreenMovementEnabled || !_snapshots.IsEmpty;
        if (needHook && _mouseHook == IntPtr.Zero)
        {
            IntPtr mod = Win32.GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName);
            _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseHookDelegate, mod, 0);
        }
        else if (!needHook && _mouseHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (IsDisposed || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0)
            return;

        if (!_snapshots.TryGetValue(hwnd, out var snapshot))
            return;

        if (eventType == Win32.EVENT_OBJECT_DESTROY)
        {
            _snapshots.TryRemove(hwnd, out _);
            _lastRegionSizes.Remove(hwnd);
            UpdateMouseHookState();
            WindowStateChanged?.Invoke(hwnd, "Closed");
            return;
        }

        if (eventType == Win32.EVENT_OBJECT_LOCATIONCHANGE && snapshot.UsesRegionCrop)
        {
            if (!Win32.GetWindowRect(hwnd, out var rect))
                return;

            int w = rect.Width;
            int h = rect.Height;
            if (w <= 0 || h <= 0)
                return;

            if (_lastRegionSizes.TryGetValue(hwnd, out var prev) && prev.Width == w && prev.Height == h)
                return;

            _lastRegionSizes[hwnd] = (w, h);
            ApplyRegionCrop(hwnd, snapshot, w, h);
        }
    }

    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !IsDisposed)
        {
            int msg = wParam.ToInt32();

            if (msg == Win32.WM_MOUSEMOVE)
            {
                if (_dragMode != DragMode.None && _dragHwnd != IntPtr.Zero)
                {
                    var pt = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam).pt;
                    lock (_dragSync)
                    {
                        _pendingMoveCursor = pt;
                        _pendingDragMove = true;
                    }
                    TrySignalDragWorker();
                }
            }
            else if (msg == Win32.WM_LBUTTONUP && _dragMode == DragMode.Move)
            {
                EndDragFromHook();
                if (_suppressNextLeftUp)
                {
                    _suppressNextLeftUp = false;
                    return new IntPtr(1);
                }
            }
            else if (msg == Win32.WM_RBUTTONUP && _dragMode == DragMode.Resize)
            {
                EndDragFromHook();
                if (_suppressNextRightUp)
                {
                    _suppressNextRightUp = false;
                    return new IntPtr(1);
                }
            }
            else if ((msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN) &&
                     (Win32.GetAsyncKeyState(Win32.VK_MENU) & 0x8000) != 0)
            {
                var pt = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam).pt;
                IntPtr hitHwnd = Win32.WindowFromPoint(pt);
                IntPtr rootHwnd = hitHwnd != IntPtr.Zero ? Win32.GetAncestor(hitHwnd, Win32.GA_ROOT) : IntPtr.Zero;
                if (rootHwnd != IntPtr.Zero && CanQuickDragWindow(rootHwnd))
                {
                    bool allowDrag = _offScreenMovementEnabled || _snapshots.ContainsKey(rootHwnd);
                    if (allowDrag)
                    {
                        DragMode mode = msg == Win32.WM_LBUTTONDOWN ? DragMode.Move : DragMode.Resize;
                        _dragHwnd = rootHwnd;
                        _dragMode = mode;
                        if (mode == DragMode.Move)
                            _suppressNextLeftUp = true;
                        else
                            _suppressNextRightUp = true;

                        lock (_dragSync)
                        {
                            _pendingStartHwnd = rootHwnd;
                            _pendingStartMode = mode;
                            _pendingStartCursor = pt;
                            _pendingDragStart = true;
                            _pendingDragMove = false;
                            _pendingDragEnd = false;
                        }
                        TrySignalDragWorker();
                        return new IntPtr(1);
                    }
                }
            }
        }

        return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private void EndDragFromHook()
    {
        _dragMode = DragMode.None;
        _dragHwnd = IntPtr.Zero;
        lock (_dragSync)
        {
            _pendingDragEnd = true;
            _pendingDragMove = false;
        }
        TrySignalDragWorker();
    }

    private void TrySignalDragWorker(bool forceDuringDispose = false)
    {
        lock (_signalSync)
        {
            if (_signalDisposed || (!forceDuringDispose && IsDisposed))
                return;
            _dragSignal.Set();
        }
    }

    private void DisposeDragSignal()
    {
        lock (_signalSync)
        {
            if (_signalDisposed)
                return;
            _signalDisposed = true;
            _dragSignal.Dispose();
        }
    }

    internal void SetActiveDragStateForTest(IntPtr hwnd)
    {
        _dragHwnd = hwnd;
        _dragMode = DragMode.Move;
    }

    internal IntPtr SimulateMouseHookForTest(int msg, int x, int y)
    {
        var info = new Win32.MSLLHOOKSTRUCT
        {
            pt = new Win32.POINT { X = x, Y = y }
        };
        IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<Win32.MSLLHOOKSTRUCT>());
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            return OnLowLevelMouse(0, new IntPtr(msg), ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private void DragWorkerLoop()
    {
        try
        {
            while (!IsDisposed)
            {
                _dragSignal.WaitOne();
                if (IsDisposed) break;

                WorkerStepHook?.Invoke();

                bool doStart = false, doMove = false, doEnd = false;
                IntPtr startHwnd = IntPtr.Zero;
                DragMode startMode = DragMode.None;
                Win32.POINT startCursor = default, moveCursor = default;

                lock (_dragSync)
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

                if (doEnd)
                {
                    _workerDragHwnd = IntPtr.Zero;
                    _workerDragMode = DragMode.None;
                    continue;
                }

                if (doStart && startHwnd != IntPtr.Zero && CanManageWindow(startHwnd))
                {
                    CaptureSnapshotIfNeeded(startHwnd);
                    if (Win32.IsZoomed(startHwnd))
                        Win32.ShowWindow(startHwnd, Win32.SW_RESTORE);

                    if (Win32.GetWindowRect(startHwnd, out var rect))
                    {
                        _workerDragHwnd = startHwnd;
                        _workerDragMode = startMode;
                        _workerStartCursor = startCursor;
                        _workerStartRect = rect;
                    }
                }

                if (doMove && _workerDragHwnd != IntPtr.Zero && _workerDragMode != DragMode.None)
                {
                    if (!Win32.IsWindow(_workerDragHwnd))
                    {
                        _workerDragHwnd = IntPtr.Zero;
                        _workerDragMode = DragMode.None;
                        continue;
                    }

                    int dx = moveCursor.X - _workerStartCursor.X;
                    int dy = moveCursor.Y - _workerStartCursor.Y;

                    if (_workerDragMode == DragMode.Move)
                    {
                        int newX = _workerStartRect.Left + dx;
                        int newY = _workerStartRect.Top + dy;
                        Win32.SetWindowPos(_workerDragHwnd, IntPtr.Zero, newX, newY, 0, 0,
                            Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOSENDCHANGING | Win32.SWP_ASYNCWINDOWPOS);
                    }
                    else if (_workerDragMode == DragMode.Resize)
                    {
                        int newW = Math.Max(180, _workerStartRect.Width + dx);
                        int newH = Math.Max(120, _workerStartRect.Height + dy);
                        Win32.SetWindowPos(_workerDragHwnd, IntPtr.Zero, 0, 0, newW, newH,
                            Win32.SWP_NOMOVE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOSENDCHANGING | Win32.SWP_ASYNCWINDOWPOS);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LastWorkerException = ex;
        }
        finally
        {
            if (IsDisposed)
                DisposeDragSignal();
        }
    }

    private static bool CanQuickDragWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindowVisible(hwnd) || Win32.IsWindowCloaked(hwnd))
            return false;

        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId)
            return false;

        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        if ((style & Win32.WS_CHILD) != 0)
            return false;

        string cls = Win32.GetWindowClassName(hwnd);
        return cls is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland");
    }

    public static bool CanManageWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd) || !Win32.IsWindowVisible(hwnd))
            return false;

        if (Win32.IsWindowCloaked(hwnd))
            return false;

        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId)
            return false;

        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        if ((style & Win32.WS_CHILD) != 0)
            return false;

        string cls = Win32.GetWindowClassName(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland")
            return false;

        if (!Win32.GetWindowRect(hwnd, out var rect) || rect.Width < 50 || rect.Height < 50)
            return false;

        return true;
    }

    public IntPtr GetForegroundManageableWindow()
    {
        IntPtr fg = Win32.GetForegroundWindow();
        if (CanManageWindow(fg))
            return fg;
        return IntPtr.Zero;
    }

    public IReadOnlyList<WindowStateSnapshot> GetOpenManageableWindows()
    {
        var list = new List<WindowStateSnapshot>();
        Win32.EnumWindows((hwnd, _) =>
        {
            if (!CanManageWindow(hwnd) || Win32.IsIconic(hwnd))
                return true;

            string title = Win32.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0 && (exStyle & Win32.WS_EX_APPWINDOW) == 0)
                return true;

            if (_snapshots.TryGetValue(hwnd, out var existing))
            {
                existing.Title = title;
                list.Add(existing);
            }
            else
            {
                list.Add(CreateTransientInfo(hwnd, title));
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static WindowStateSnapshot CreateTransientInfo(IntPtr hwnd, string? title = null)
    {
        Win32.GetWindowRect(hwnd, out var rect);
        var dwmBounds = Win32.GetDwmFrameBounds(hwnd);
        var placement = new Win32.WINDOWPLACEMENT { length = Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
        Win32.GetWindowPlacement(hwnd, ref placement);
        long style = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        long exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE).ToInt64();
        bool maximized = Win32.IsZoomed(hwnd);
        uint dpi = Win32.GetDpiForWindow(hwnd);

        Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        string procName = string.Empty;
        try { procName = Process.GetProcessById((int)pid).ProcessName; } catch { }

        return new WindowStateSnapshot
        {
            Hwnd = hwnd,
            Title = title ?? Win32.GetWindowTitle(hwnd),
            ProcessName = procName,
            ClassName = Win32.GetWindowClassName(hwnd),
            OriginalRect = rect,
            OriginalDwmBounds = dwmBounds,
            OriginalPlacement = placement,
            OriginalStyle = style,
            OriginalExStyle = exStyle,
            WasMaximized = maximized,
            OriginalDpi = dpi,
            Mode = WindowModificationMode.None
        };
    }

    public WindowStateSnapshot? CaptureSnapshotIfNeeded(IntPtr hwnd)
    {
        if (!CanManageWindow(hwnd))
            return null;

        var snapshot = _snapshots.GetOrAdd(hwnd, h => CreateTransientInfo(h));
        UpdateMouseHookState();
        return snapshot;
    }

    public bool IsWindowModified(IntPtr hwnd) =>
        _snapshots.TryGetValue(hwnd, out var s) && s.Mode != WindowModificationMode.None;

    public bool IsWindowTracked(IntPtr hwnd) => _snapshots.ContainsKey(hwnd);

    public WindowStateSnapshot? GetSnapshot(IntPtr hwnd) =>
        _snapshots.TryGetValue(hwnd, out var s) ? s : null;

    /// <summary>
    /// Attempts to measure Chromium's active web viewport insets relative to GetWindowRect.
    /// </summary>
    public static bool TryGetChromiumViewportInsets(IntPtr hwnd, out int cropLeft, out int cropTop, out int cropRight, out int cropBottom, out Win32.RECT renderRect)
    {
        cropLeft = cropTop = cropRight = cropBottom = 0;
        renderRect = default;

        if (!Win32.GetWindowRect(hwnd, out var winRect))
            return false;

        if (!FindLargestRenderHost(hwnd, winRect, out renderRect))
        {
            // Fallback to Chromium UI Automation layout tree (TopContainerView / SidebarContentsSplitView / ContentsWebView)
            if (!UiAutomationHelper.TryGetBrowserViewportRect(hwnd, winRect, out renderRect))
                return false;
        }

        cropLeft = Math.Max(0, renderRect.Left - winRect.Left);
        cropTop = Math.Max(0, renderRect.Top - winRect.Top);
        cropRight = Math.Max(0, winRect.Right - renderRect.Right);
        cropBottom = Math.Max(0, winRect.Bottom - renderRect.Bottom);
        return true;
    }

    private static bool FindLargestRenderHost(IntPtr hwnd, Win32.RECT winRect, out Win32.RECT bestRect)
    {
        IntPtr bestChild = IntPtr.Zero;
        bestRect = default;
        long bestArea = 0;
        Win32.RECT capturedBest = default;

        Win32.EnumChildWindows(hwnd, (child, _) =>
        {
            if (!Win32.IsWindowVisible(child))
                return true;

            string cls = Win32.GetWindowClassName(child);
            if (cls != "Chrome_RenderWidgetHostHWND")
                return true;

            if (!Win32.GetWindowRect(child, out var cr))
                return true;

            if (cr.Width < 120 || cr.Height < 120)
                return true;

            // Must lie inside parent window bounds
            if (cr.Left < winRect.Left - 2 || cr.Top < winRect.Top - 2 ||
                cr.Right > winRect.Right + 2 || cr.Bottom > winRect.Bottom + 2)
                return true;

            long area = (long)cr.Width * cr.Height;
            if (area > bestArea)
            {
                bestArea = area;
                bestChild = child;
                capturedBest = cr;
            }
            return true;
        }, IntPtr.Zero);

        bestRect = capturedBest;
        return bestChild != IntPtr.Zero;
    }

    public bool EnableBorderless(IntPtr hwnd, WindowModificationMode targetMode = WindowModificationMode.Borderless, Win32.RECT? desiredVisibleRect = null)
    {
        if (!CanManageWindow(hwnd))
            return false;

        var snapshot = CaptureSnapshotIfNeeded(hwnd);
        if (snapshot == null)
            return false;

        if (Win32.IsZoomed(hwnd))
        {
            Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
            Thread.Sleep(50);
        }

        // Determine desired visible bounds before modifying styles
        Win32.RECT targetVisible = desiredVisibleRect ?? Win32.GetDwmFrameBounds(hwnd);

        // Measure browser viewport insets BEFORE stripping styles if not already cropped
        if (snapshot.IsBrowserWindow && !snapshot.UsesRegionCrop)
        {
            if (TryGetChromiumViewportInsets(hwnd, out int cL, out int cT, out int cR, out int cB, out _))
            {
                snapshot.CropLeft = cL;
                snapshot.CropTop = cT;
                snapshot.CropRight = cR;
                snapshot.CropBottom = cB;
                snapshot.UsesRegionCrop = cT > 0 || cL > 0 || cR > 0 || cB > 0;
            }
        }

        // Strip caption/frame styles
        long newStyle = snapshot.OriginalStyle & ~(Win32.WS_CAPTION | Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU);
        if (!snapshot.IsBrowserWindow)
        {
            newStyle &= ~Win32.WS_THICKFRAME;
        }
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, new IntPtr(newStyle));

        if (!snapshot.IsBrowserWindow)
        {
            long newEx = snapshot.OriginalExStyle & ~(Win32.WS_EX_DLGMODALFRAME | Win32.WS_EX_WINDOWEDGE | Win32.WS_EX_CLIENTEDGE | Win32.WS_EX_STATICEDGE);
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(newEx));
        }

        int winX, winY, winW, winH;
        if (snapshot.UsesRegionCrop)
        {
            winX = targetVisible.Left - snapshot.CropLeft;
            winY = targetVisible.Top - snapshot.CropTop;
            winW = targetVisible.Width + snapshot.CropLeft + snapshot.CropRight;
            winH = targetVisible.Height + snapshot.CropTop + snapshot.CropBottom;
        }
        else
        {
            winX = targetVisible.Left;
            winY = targetVisible.Top;
            winW = targetVisible.Width;
            winH = targetVisible.Height;
        }

        Win32.SetWindowPos(hwnd, IntPtr.Zero, winX, winY, winW, winH,
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED | Win32.SWP_NOSENDCHANGING);

        if (snapshot.UsesRegionCrop)
        {
            Win32.GetWindowRect(hwnd, out var actualRect);
            _lastRegionSizes[hwnd] = (actualRect.Width, actualRect.Height);
            ApplyRegionCrop(hwnd, snapshot, actualRect.Width, actualRect.Height);
        }

        snapshot.Mode = targetMode;
        snapshot.Title = Win32.GetWindowTitle(hwnd);
        UpdateMouseHookState();
        WindowStateChanged?.Invoke(hwnd, targetMode.ToString());
        return true;
    }

    private static void ApplyRegionCrop(IntPtr hwnd, WindowStateSnapshot snapshot, int windowWidth, int windowHeight)
    {
        int left = snapshot.CropLeft;
        int top = snapshot.CropTop;
        int right = Math.Max(left + 10, windowWidth - snapshot.CropRight);
        int bottom = Math.Max(top + 10, windowHeight - snapshot.CropBottom);

        IntPtr rgn = Win32.CreateRectRgn(left, top, right, bottom);
        if (rgn == IntPtr.Zero)
            return;

        if (Win32.SetWindowRgn(hwnd, rgn, true) == 0)
        {
            Win32.DeleteObject(rgn);
        }
    }

    public bool MoveAndResizeVisibleBounds(IntPtr hwnd, Win32.RECT targetVisibleRect, bool allowOffScreen = true)
    {
        if (!CanManageWindow(hwnd))
            return false;

        var snapshot = CaptureSnapshotIfNeeded(hwnd);
        if (snapshot == null)
            return false;

        if (Win32.IsZoomed(hwnd))
            Win32.ShowWindow(hwnd, Win32.SW_RESTORE);

        int winX, winY, winW, winH;
        if (snapshot.UsesRegionCrop)
        {
            winX = targetVisibleRect.Left - snapshot.CropLeft;
            winY = targetVisibleRect.Top - snapshot.CropTop;
            winW = targetVisibleRect.Width + snapshot.CropLeft + snapshot.CropRight;
            winH = targetVisibleRect.Height + snapshot.CropTop + snapshot.CropBottom;
        }
        else
        {
            // Compensate for invisible DWM shadow frame so visible edges align accurately
            Win32.GetWindowRect(hwnd, out var winRect);
            var dwmRect = Win32.GetDwmFrameBounds(hwnd);
            int padLeft = dwmRect.Left - winRect.Left;
            int padTop = dwmRect.Top - winRect.Top;
            int padRight = winRect.Right - dwmRect.Right;
            int padBottom = winRect.Bottom - dwmRect.Bottom;

            winX = targetVisibleRect.Left - padLeft;
            winY = targetVisibleRect.Top - padTop;
            winW = targetVisibleRect.Width + padLeft + padRight;
            winH = targetVisibleRect.Height + padTop + padBottom;
        }

        uint flags = Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED;
        if (allowOffScreen)
            flags |= Win32.SWP_NOSENDCHANGING;

        bool ok = Win32.SetWindowPos(hwnd, IntPtr.Zero, winX, winY, winW, winH, flags);

        if (snapshot.UsesRegionCrop && Win32.GetWindowRect(hwnd, out var updatedRect))
        {
            _lastRegionSizes[hwnd] = (updatedRect.Width, updatedRect.Height);
            ApplyRegionCrop(hwnd, snapshot, updatedRect.Width, updatedRect.Height);
        }

        return ok;
    }

    public bool MoveAndResizeRaw(IntPtr hwnd, int x, int y, int width, int height)
    {
        if (!CanManageWindow(hwnd))
            return false;

        CaptureSnapshotIfNeeded(hwnd);
        if (Win32.IsZoomed(hwnd))
            Win32.ShowWindow(hwnd, Win32.SW_RESTORE);

        return Win32.SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height,
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_NOSENDCHANGING | Win32.SWP_FRAMECHANGED);
    }

    public bool RestoreWindow(IntPtr hwnd)
    {
        if (!_snapshots.TryRemove(hwnd, out var snapshot))
            return false;

        _lastRegionSizes.Remove(hwnd);

        if (!Win32.IsWindow(hwnd))
        {
            UpdateMouseHookState();
            return false;
        }

        // 1. Clear custom region first
        if (snapshot.UsesRegionCrop)
        {
            Win32.SetWindowRgn(hwnd, IntPtr.Zero, true);
        }

        // 2. Restore original frame/caption styles while preserving current WS_VISIBLE / WS_DISABLED state
        const long managedStyleMask = Win32.WS_CAPTION | Win32.WS_THICKFRAME | Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU;
        long currentStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_STYLE).ToInt64();
        long restoredStyle = (currentStyle & ~managedStyleMask) | (snapshot.OriginalStyle & managedStyleMask);
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_STYLE, new IntPtr(restoredStyle));
        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(snapshot.OriginalExStyle));

        // 3. Restore position and size (recovering from any off-screen coordinates)
        var orig = snapshot.OriginalRect;
        Win32.SetWindowPos(hwnd, IntPtr.Zero, orig.Left, orig.Top, orig.Width, orig.Height,
            Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED | Win32.SWP_SHOWWINDOW);

        if (snapshot.WasMaximized)
        {
            Win32.ShowWindow(hwnd, Win32.SW_SHOWMAXIMIZED);
        }

        UpdateMouseHookState();
        WindowStateChanged?.Invoke(hwnd, "Restored");
        return true;
    }

    public int RestoreAllWindows()
    {
        int restoredCount = 0;
        foreach (var hwnd in _snapshots.Keys.ToArray())
        {
            if (RestoreWindow(hwnd))
                restoredCount++;
        }
        return restoredCount;
    }

    /// <summary>
    /// Recovers any window (even if untracked or partially off-screen) onto the nearest monitor work area.
    /// </summary>
    public bool RecoverWindowToScreen(IntPtr hwnd)
    {
        if (!Win32.IsWindow(hwnd))
            return false;

        if (IsWindowModified(hwnd))
            return RestoreWindow(hwnd);

        var monitorInfo = Win32.GetMonitorInfoForWindow(hwnd);
        var work = monitorInfo.rcWork;
        Win32.GetWindowRect(hwnd, out var rect);

        int w = Math.Min(rect.Width, work.Width);
        int h = Math.Min(rect.Height, work.Height);
        int x = Math.Clamp(rect.Left, work.Left, Math.Max(work.Left, work.Right - w));
        int y = Math.Clamp(rect.Top, work.Top, Math.Max(work.Top, work.Bottom - h));

        return Win32.SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h,
            Win32.SWP_NOZORDER | Win32.SWP_SHOWWINDOW | Win32.SWP_FRAMECHANGED);
    }

    private void UnhookAllHooks()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
        if (_locationHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_locationHook);
            _locationHook = IntPtr.Zero;
        }
        if (_destroyHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_destroyHook);
            _destroyHook = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        UnhookAllHooks();

        BeforeRestoreInDisposeHook?.Invoke();
        RestoreAllWindows();

        TrySignalDragWorker(forceDuringDispose: true);
        if (!_dragWorkerThread.IsAlive || _dragWorkerThread.Join(5000))
        {
            DisposeDragSignal();
        }
    }
}
