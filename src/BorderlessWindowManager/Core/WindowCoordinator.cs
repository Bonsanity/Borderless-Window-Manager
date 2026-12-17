using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

public sealed class WindowCoordinator : IDisposable
{
    private readonly WindowManagerService _windowManager;
    private readonly BrowserBridgeServer _bridge;
    private readonly SplitScreenService _splitService;
    private readonly Win32.WinEventDelegate _fgDelegate;
    private IntPtr _fgHook;
    private IntPtr _lastTargetHwnd;

    public WindowManagerService WindowManager => _windowManager;
    public BrowserBridgeServer Bridge => _bridge;
    public SplitScreenService SplitService => _splitService;
    public IntPtr LastTargetHwnd => _lastTargetHwnd;

    public event Action<string>? NotifyUser;

    public WindowCoordinator(WindowManagerService windowManager, BrowserBridgeServer bridge, SplitScreenService splitService)
    {
        _windowManager = windowManager;
        _bridge = bridge;
        _splitService = splitService;
        _fgDelegate = OnForegroundChanged;

        _fgHook = Win32.SetWinEventHook(
            Win32.EVENT_SYSTEM_FOREGROUND,
            Win32.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _fgDelegate,
            0, 0,
            Win32.WINEVENT_OUTOFCONTEXT | Win32.WINEVENT_SKIPOWNPROCESS);

        IntPtr currentFg = _windowManager.GetForegroundManageableWindow();
        if (currentFg != IntPtr.Zero)
            _lastTargetHwnd = currentFg;
    }

    private void OnForegroundChanged(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (hwnd != IntPtr.Zero && WindowManagerService.CanManageWindow(hwnd))
        {
            _lastTargetHwnd = hwnd;
        }
    }

    public IntPtr ResolveTargetWindow()
    {
        IntPtr fg = _windowManager.GetForegroundManageableWindow();
        if (fg != IntPtr.Zero)
        {
            _lastTargetHwnd = fg;
            return fg;
        }

        if (_lastTargetHwnd != IntPtr.Zero && WindowManagerService.CanManageWindow(_lastTargetHwnd))
            return _lastTargetHwnd;

        var open = _windowManager.GetOpenManageableWindows();
        return open.Count > 0 ? open[0].Hwnd : IntPtr.Zero;
    }

    public async Task ToggleWindowedFullscreenAsync(IntPtr? explicitHwnd = null)
    {
        IntPtr hwnd = explicitHwnd ?? ResolveTargetWindow();
        if (hwnd == IntPtr.Zero)
        {
            NotifyUser?.Invoke("No eligible active window found.");
            return;
        }

        var existing = _windowManager.GetSnapshot(hwnd);
        if (existing != null && existing.Mode == WindowModificationMode.WindowedFullscreen)
        {
            string liveTitle = GetLiveTitle(hwnd, existing.Title);
            if (existing.IsBrowserWindow && _bridge.ConnectedClientCount > 0)
            {
                await _bridge.SendCommandAsync("exit_fullscreen", liveTitle);
            }
            _windowManager.RestoreWindow(hwnd);
            NotifyUser?.Invoke($"Restored \"{Truncate(liveTitle)}\" to normal mode.");
            return;
        }

        string title = Win32.GetWindowTitle(hwnd);
        bool ok = _windowManager.EnableBorderless(hwnd, WindowModificationMode.WindowedFullscreen);
        if (!ok)
        {
            NotifyUser?.Invoke("Unable to modify the selected window.");
            return;
        }

        var snapshot = _windowManager.GetSnapshot(hwnd);
        if (snapshot != null && snapshot.IsBrowserWindow)
        {
            if (_bridge.ConnectedClientCount > 0)
            {
                await _bridge.SendCommandAsync("enter_fullscreen", title);
                NotifyUser?.Invoke($"Windowed fullscreen enabled for \"{Truncate(title)}\".");
            }
            else
            {
                NotifyUser?.Invoke($"Browser frame removed for \"{Truncate(title)}\". Install the companion extension (Tray -> Companion Extension Setup) for full YouTube video zoom.");
            }
        }
        else
        {
            NotifyUser?.Invoke($"Borderless fullscreen enabled for \"{Truncate(title)}\".");
        }
    }

    public async Task ToggleBorderlessOnlyAsync(IntPtr? explicitHwnd = null)
    {
        IntPtr hwnd = explicitHwnd ?? ResolveTargetWindow();
        if (hwnd == IntPtr.Zero)
        {
            NotifyUser?.Invoke("No eligible active window found.");
            return;
        }

        var existing = _windowManager.GetSnapshot(hwnd);
        if (existing != null && existing.Mode != WindowModificationMode.None)
        {
            string liveTitle = GetLiveTitle(hwnd, existing.Title);
            if (existing.Mode == WindowModificationMode.WindowedFullscreen && existing.IsBrowserWindow && _bridge.ConnectedClientCount > 0)
                await _bridge.SendCommandAsync("exit_fullscreen", liveTitle);

            _windowManager.RestoreWindow(hwnd);
            NotifyUser?.Invoke($"Restored \"{Truncate(liveTitle)}\".");
            return;
        }

        string title = Win32.GetWindowTitle(hwnd);
        if (_windowManager.EnableBorderless(hwnd, WindowModificationMode.Borderless))
            NotifyUser?.Invoke($"Borderless mode enabled for \"{Truncate(title)}\".");
        else
            NotifyUser?.Invoke("Unable to make the selected window borderless.");
    }

    public async Task RestoreSelectedWindowAsync(IntPtr? explicitHwnd = null)
    {
        IntPtr hwnd = explicitHwnd ?? ResolveTargetWindow();
        if (hwnd == IntPtr.Zero)
        {
            NotifyUser?.Invoke("No active window to restore.");
            return;
        }

        var snapshot = _windowManager.GetSnapshot(hwnd);
        if (snapshot != null)
        {
            string liveTitle = GetLiveTitle(hwnd, snapshot.Title);
            if (snapshot.Mode == WindowModificationMode.WindowedFullscreen && snapshot.IsBrowserWindow && _bridge.ConnectedClientCount > 0)
            {
                await _bridge.SendCommandAsync("exit_fullscreen", liveTitle);
            }
            _windowManager.RestoreWindow(hwnd);
            NotifyUser?.Invoke($"Restored \"{Truncate(liveTitle)}\".");
        }
        else if (_windowManager.RecoverWindowToScreen(hwnd))
        {
            NotifyUser?.Invoke("Recovered window back onto screen.");
        }
    }

    public async Task EmergencyRestoreAllAsync()
    {
        var tracked = _windowManager.ManagedWindows.ToArray();
        if (_bridge.ConnectedClientCount > 0)
        {
            foreach (var s in tracked.Where(x => x.IsBrowserWindow && x.Mode == WindowModificationMode.WindowedFullscreen))
            {
                string liveTitle = GetLiveTitle(s.Hwnd, s.Title);
                await _bridge.SendCommandAsync("exit_fullscreen", liveTitle);
            }
        }

        int count = _windowManager.RestoreAllWindows();
        NotifyUser?.Invoke(count > 0
            ? $"Emergency restore completed ({count} window{(count == 1 ? "" : "s")} restored)."
            : "No modified windows to restore.");
    }

    public void ArrangeSplit(double primaryRatio, bool verticalStack = false)
    {
        var (primary, secondary) = _splitService.DetectSplitPair();
        if (primary == IntPtr.Zero)
        {
            NotifyUser?.Invoke("No open window found to arrange.");
            return;
        }

        if (secondary == IntPtr.Zero)
        {
            _splitService.SnapSingleWindowToHalf(primary, leftSide: true, ratio: primaryRatio);
            NotifyUser?.Invoke($"Snapped window to {(int)(primaryRatio * 100)}% split.");
            return;
        }

        if (_splitService.ArrangeSplit(primary, secondary, primaryRatio, verticalStack))
        {
            int pPct = (int)Math.Round(primaryRatio * 100);
            int sPct = 100 - pPct;
            NotifyUser?.Invoke($"Arranged {pPct}/{sPct} split screen.");
        }
        else
        {
            NotifyUser?.Invoke("Failed to arrange one or both windows.");
        }
    }

    private static string GetLiveTitle(IntPtr hwnd, string fallback)
    {
        string liveTitle = Win32.GetWindowTitle(hwnd);
        return string.IsNullOrWhiteSpace(liveTitle) ? fallback : liveTitle;
    }

    private static string Truncate(string s, int max = 42) =>
        s.Length <= max ? s : s[..(max - 3)] + "...";

    public void Dispose()
    {
        if (_fgHook != IntPtr.Zero)
        {
            Win32.UnhookWinEvent(_fgHook);
            _fgHook = IntPtr.Zero;
        }
    }
}
