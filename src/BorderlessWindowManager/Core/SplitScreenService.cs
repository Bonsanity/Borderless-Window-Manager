using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

public sealed class SplitScreenService
{
    private readonly WindowManagerService _windowManager;

    public SplitScreenService(WindowManagerService windowManager)
    {
        _windowManager = windowManager;
    }

    public static (Win32.RECT First, Win32.RECT Second) ComputeSplitRects(
        Win32.RECT workArea,
        double primaryRatio = 0.5,
        bool verticalStack = false)
    {
        primaryRatio = Math.Clamp(primaryRatio, 0.15, 0.85);

        if (!verticalStack)
        {
            int leftW = (int)Math.Round(workArea.Width * primaryRatio);
            int rightW = workArea.Width - leftW;

            var left = Win32.RECT.FromXYWH(workArea.Left, workArea.Top, leftW, workArea.Height);
            var right = Win32.RECT.FromXYWH(workArea.Left + leftW, workArea.Top, rightW, workArea.Height);
            return (left, right);
        }
        else
        {
            int topH = (int)Math.Round(workArea.Height * primaryRatio);
            int bottomH = workArea.Height - topH;

            var top = Win32.RECT.FromXYWH(workArea.Left, workArea.Top, workArea.Width, topH);
            var bottom = Win32.RECT.FromXYWH(workArea.Left, workArea.Top + topH, workArea.Width, bottomH);
            return (top, bottom);
        }
    }

    public (IntPtr Primary, IntPtr Secondary) DetectSplitPair()
    {
        IntPtr primary = _windowManager.GetForegroundManageableWindow();
        var open = _windowManager.GetOpenManageableWindows();

        if (primary == IntPtr.Zero && open.Count > 0)
            primary = open[0].Hwnd;

        IntPtr secondary = IntPtr.Zero;
        foreach (var w in open)
        {
            if (w.Hwnd != primary)
            {
                secondary = w.Hwnd;
                break;
            }
        }

        return (primary, secondary);
    }

    public bool ArrangeSplit(
        IntPtr primaryHwnd,
        IntPtr secondaryHwnd,
        double primaryRatio = 0.5,
        bool verticalStack = false)
    {
        if (primaryHwnd == IntPtr.Zero || !WindowManagerService.CanManageWindow(primaryHwnd))
            return false;

        var monitorInfo = Win32.GetMonitorInfoForWindow(primaryHwnd);
        var (firstRect, secondRect) = ComputeSplitRects(monitorInfo.rcWork, primaryRatio, verticalStack);

        bool okPrimary = _windowManager.MoveAndResizeVisibleBounds(primaryHwnd, firstRect, allowOffScreen: true);

        bool okSecondary = true;
        if (secondaryHwnd != IntPtr.Zero && secondaryHwnd != primaryHwnd && WindowManagerService.CanManageWindow(secondaryHwnd))
        {
            okSecondary = _windowManager.MoveAndResizeVisibleBounds(secondaryHwnd, secondRect, allowOffScreen: true);
        }

        return okPrimary && okSecondary;
    }

    public bool SnapSingleWindowToHalf(IntPtr hwnd, bool leftSide = true, double ratio = 0.5)
    {
        if (hwnd == IntPtr.Zero || !WindowManagerService.CanManageWindow(hwnd))
            return false;

        var monitorInfo = Win32.GetMonitorInfoForWindow(hwnd);
        var (firstRect, secondRect) = ComputeSplitRects(monitorInfo.rcWork, ratio, verticalStack: false);
        return _windowManager.MoveAndResizeVisibleBounds(hwnd, leftSide ? firstRect : secondRect, allowOffScreen: true);
    }
}
