using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

internal interface IWindowOps
{
    bool IsWindow(IntPtr hwnd);
    bool IsWindowVisible(IntPtr hwnd);
    bool IsIconic(IntPtr hwnd);
    bool IsZoomed(IntPtr hwnd);
    bool IsWindowCloaked(IntPtr hwnd);
    uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    long GetWindowLongPtr(IntPtr hwnd, int nIndex);
    bool TrySetWindowLongPtr(IntPtr hwnd, int nIndex, long value, out int win32Error);
    string GetWindowClassName(IntPtr hwnd);
    string GetWindowTitle(IntPtr hwnd);
    bool GetWindowRect(IntPtr hwnd, out Win32.RECT rect);
    Win32.RECT GetDwmFrameBounds(IntPtr hwnd);
    bool GetWindowPlacement(IntPtr hwnd, ref Win32.WINDOWPLACEMENT placement);
    uint GetDpiForWindow(IntPtr hwnd);
    bool ShowWindow(IntPtr hwnd, int nCmdShow);
    bool SetWindowPos(IntPtr hwnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags, out int win32Error);
    int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);
    string GetProcessName(uint pid);
}

internal sealed class RealWindowOps : IWindowOps
{
    public static readonly RealWindowOps Instance = new();

    public bool IsWindow(IntPtr hwnd) => Win32.IsWindow(hwnd);
    public bool IsWindowVisible(IntPtr hwnd) => Win32.IsWindowVisible(hwnd);
    public bool IsIconic(IntPtr hwnd) => Win32.IsIconic(hwnd);
    public bool IsZoomed(IntPtr hwnd) => Win32.IsZoomed(hwnd);
    public bool IsWindowCloaked(IntPtr hwnd) => Win32.IsWindowCloaked(hwnd);
    public uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid) => Win32.GetWindowThreadProcessId(hwnd, out pid);
    public long GetWindowLongPtr(IntPtr hwnd, int nIndex) => Win32.GetWindowLongPtr(hwnd, nIndex).ToInt64();

    public bool TrySetWindowLongPtr(IntPtr hwnd, int nIndex, long value, out int win32Error)
    {
        Marshal.SetLastPInvokeError(0);
        IntPtr prev = Win32.SetWindowLongPtr(hwnd, nIndex, new IntPtr(value));
        win32Error = Marshal.GetLastPInvokeError();
        return prev != IntPtr.Zero || win32Error == 0;
    }

    public string GetWindowClassName(IntPtr hwnd) => Win32.GetWindowClassName(hwnd);
    public string GetWindowTitle(IntPtr hwnd) => Win32.GetWindowTitle(hwnd);
    public bool GetWindowRect(IntPtr hwnd, out Win32.RECT rect) => Win32.GetWindowRect(hwnd, out rect);
    public Win32.RECT GetDwmFrameBounds(IntPtr hwnd) => Win32.GetDwmFrameBounds(hwnd);
    public bool GetWindowPlacement(IntPtr hwnd, ref Win32.WINDOWPLACEMENT placement) => Win32.GetWindowPlacement(hwnd, ref placement);
    public uint GetDpiForWindow(IntPtr hwnd) => Win32.GetDpiForWindow(hwnd);
    public bool ShowWindow(IntPtr hwnd, int nCmdShow) => Win32.ShowWindow(hwnd, nCmdShow);

    public bool SetWindowPos(IntPtr hwnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags, out int win32Error)
    {
        Marshal.SetLastPInvokeError(0);
        bool ok = Win32.SetWindowPos(hwnd, hWndInsertAfter, x, y, cx, cy, flags);
        win32Error = ok ? 0 : Marshal.GetLastPInvokeError();
        return ok;
    }

    public int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw) => Win32.SetWindowRgn(hwnd, hRgn, redraw);

    public string GetProcessName(uint pid)
    {
        try { return Process.GetProcessById((int)pid).ProcessName; }
        catch { return string.Empty; }
    }
}

public sealed class WindowManagerService : IDisposable
{
    private readonly ConcurrentDictionary<IntPtr, WindowStateSnapshot> _snapshots = new();
    private readonly Dictionary<IntPtr, (int Width, int Height)> _lastRegionSizes = new();
    private readonly Win32.WinEventDelegate _winEventDelegate;
    private readonly Win32.LowLevelMouseProc _mouseHookDelegate;
    private readonly SynchronizationContext? _uiContext;
    private readonly IWindowOps _windowOps;

    private IntPtr _locationHook;
    private IntPtr _destroyHook;
    private IntPtr _mouseHook;
    private bool _offScreenMovementEnabled = true;
    private bool _disposed;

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
    public string? LastError { get; private set; }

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

    public WindowManagerService() : this(RealWindowOps.Instance)
    {
    }

    internal WindowManagerService(IWindowOps windowOps)
    {
        _windowOps = windowOps;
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
        if (_uiContext != null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => UpdateMouseHookState(), null);
            return;
        }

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
        if (hwnd == IntPtr.Zero || idObject != 0 || idChild != 0)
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
        if (nCode >= 0)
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
                    _dragSignal.Set();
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
                        _dragSignal.Set();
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
        _dragSignal.Set();
    }

    private void DragWorkerLoop()
    {
        while (!_disposed)
        {
            _dragSignal.WaitOne();
            if (_disposed) break;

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

    public static bool CanManageWindow(IntPtr hwnd) => CanManageWindow(hwnd, RealWindowOps.Instance);

    internal static bool CanManageWindow(IntPtr hwnd, IWindowOps windowOps)
    {
        if (hwnd == IntPtr.Zero || !windowOps.IsWindow(hwnd) || !windowOps.IsWindowVisible(hwnd))
            return false;

        if (windowOps.IsIconic(hwnd))
            return false;

        if (windowOps.IsWindowCloaked(hwnd))
            return false;

        windowOps.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId)
            return false;

        long style = windowOps.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
        if ((style & Win32.WS_CHILD) != 0)
            return false;

        string cls = windowOps.GetWindowClassName(hwnd);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland")
            return false;

        if (!windowOps.GetWindowRect(hwnd, out var rect) || rect.Width < 50 || rect.Height < 50)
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
                list.Add(CreateTransientInfo(hwnd, _windowOps, title));
            }
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static WindowStateSnapshot CreateTransientInfo(IntPtr hwnd, IWindowOps windowOps, string? title = null)
    {
        windowOps.GetWindowRect(hwnd, out var rect);
        var dwmBounds = windowOps.GetDwmFrameBounds(hwnd);
        var placement = new Win32.WINDOWPLACEMENT { length = Marshal.SizeOf<Win32.WINDOWPLACEMENT>() };
        windowOps.GetWindowPlacement(hwnd, ref placement);
        long style = windowOps.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
        long exStyle = windowOps.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
        bool maximized = windowOps.IsZoomed(hwnd);
        uint dpi = windowOps.GetDpiForWindow(hwnd);

        windowOps.GetWindowThreadProcessId(hwnd, out uint pid);
        string procName = windowOps.GetProcessName(pid);

        return new WindowStateSnapshot
        {
            Hwnd = hwnd,
            Title = title ?? windowOps.GetWindowTitle(hwnd),
            ProcessName = procName,
            ClassName = windowOps.GetWindowClassName(hwnd),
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
        if (!CanManageWindow(hwnd, _windowOps))
            return null;

        var snapshot = _snapshots.GetOrAdd(hwnd, h => CreateTransientInfo(h, _windowOps));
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
        LastError = null;
        if (!CanManageWindow(hwnd, _windowOps))
        {
            LastError = "Unable to modify the selected window.";
            return false;
        }

        bool wasTracked = _snapshots.TryGetValue(hwnd, out var existingSnapshot);
        var snapshot = existingSnapshot ?? CreateTransientInfo(hwnd, _windowOps);

        if (_windowOps.IsZoomed(hwnd))
        {
            _windowOps.ShowWindow(hwnd, Win32.SW_RESTORE);
            Thread.Sleep(50);
        }

        // Determine desired visible bounds before modifying styles
        Win32.RECT targetVisible = desiredVisibleRect ?? _windowOps.GetDwmFrameBounds(hwnd);

        // Measure browser viewport insets BEFORE stripping styles if not already cropped
        int cropLeft = snapshot.CropLeft;
        int cropTop = snapshot.CropTop;
        int cropRight = snapshot.CropRight;
        int cropBottom = snapshot.CropBottom;
        bool usesRegionCrop = snapshot.UsesRegionCrop;

        if (snapshot.IsBrowserWindow && !usesRegionCrop)
        {
            if (TryGetChromiumViewportInsets(hwnd, out int cL, out int cT, out int cR, out int cB, out _))
            {
                cropLeft = cL;
                cropTop = cT;
                cropRight = cR;
                cropBottom = cB;
                usesRegionCrop = cT > 0 || cL > 0 || cR > 0 || cB > 0;
            }
        }

        long prevStyle = _windowOps.GetWindowLongPtr(hwnd, Win32.GWL_STYLE);
        long prevExStyle = _windowOps.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);

        // Strip caption/frame styles
        long newStyle = snapshot.OriginalStyle & ~(Win32.WS_CAPTION | Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_SYSMENU);
        if (!snapshot.IsBrowserWindow)
        {
            newStyle &= ~Win32.WS_THICKFRAME;
        }
        if (!_windowOps.TrySetWindowLongPtr(hwnd, Win32.GWL_STYLE, newStyle, out int styleErr))
        {
            FailModify(styleErr, "Unable to modify the selected window.");
            return false;
        }

        bool exModified = false;
        if (!snapshot.IsBrowserWindow)
        {
            long newEx = snapshot.OriginalExStyle & ~(Win32.WS_EX_DLGMODALFRAME | Win32.WS_EX_WINDOWEDGE | Win32.WS_EX_CLIENTEDGE | Win32.WS_EX_STATICEDGE);
            if (!_windowOps.TrySetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, newEx, out int exErr))
            {
                _windowOps.TrySetWindowLongPtr(hwnd, Win32.GWL_STYLE, prevStyle, out _);
                FailModify(exErr, "Unable to modify the selected window.");
                return false;
            }
            exModified = true;
        }

        int winX, winY, winW, winH;
        if (usesRegionCrop)
        {
            winX = targetVisible.Left - cropLeft;
            winY = targetVisible.Top - cropTop;
            winW = targetVisible.Width + cropLeft + cropRight;
            winH = targetVisible.Height + cropTop + cropBottom;
        }
        else
        {
            winX = targetVisible.Left;
            winY = targetVisible.Top;
            winW = targetVisible.Width;
            winH = targetVisible.Height;
        }

        if (!_windowOps.SetWindowPos(hwnd, IntPtr.Zero, winX, winY, winW, winH,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED | Win32.SWP_NOSENDCHANGING,
                out int posErr))
        {
            _windowOps.TrySetWindowLongPtr(hwnd, Win32.GWL_STYLE, prevStyle, out _);
            if (exModified)
                _windowOps.TrySetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, prevExStyle, out _);
            FailModify(posErr, "Unable to resize or reposition the selected window.");
            return false;
        }

        snapshot.CropLeft = cropLeft;
        snapshot.CropTop = cropTop;
        snapshot.CropRight = cropRight;
        snapshot.CropBottom = cropBottom;
        snapshot.UsesRegionCrop = usesRegionCrop;

        if (!wasTracked)
            _snapshots.TryAdd(hwnd, snapshot);

        if (snapshot.UsesRegionCrop)
        {
            _windowOps.GetWindowRect(hwnd, out var actualRect);
            _lastRegionSizes[hwnd] = (actualRect.Width, actualRect.Height);
            ApplyRegionCrop(hwnd, snapshot, actualRect.Width, actualRect.Height);
        }

        snapshot.Mode = targetMode;
        snapshot.Title = _windowOps.GetWindowTitle(hwnd);
        UpdateMouseHookState();
        WindowStateChanged?.Invoke(hwnd, targetMode.ToString());
        return true;
    }

    private void FailModify(int win32Error, string fallbackMessage)
    {
        string message = win32Error == Win32.ERROR_ACCESS_DENIED
            ? "Cannot modify elevated window (blocked by Windows UIPI; run as administrator)."
            : fallbackMessage;
        LastError = message;
        StatusMessage?.Invoke(message);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _dragSignal.Set();
        if (_dragWorkerThread.IsAlive)
            _dragWorkerThread.Join(500);
        _dragSignal.Dispose();

        RestoreAllWindows();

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
}
