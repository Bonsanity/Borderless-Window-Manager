using System.Windows.Automation;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

internal static class UiAutomationHelper
{
    private static readonly string[] ViewportClassCandidates =
    [
        "SidebarContentsSplitView",
        "ContentsWebView",
        "AppLayerView"
    ];

    public static bool TryGetBrowserViewportRect(IntPtr hwnd, Win32.RECT winRect, out Win32.RECT viewportRect)
    {
        viewportRect = default;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null)
                return false;

            foreach (string cls in ViewportClassCandidates)
            {
                var cond = new PropertyCondition(AutomationElement.ClassNameProperty, cls);
                var el = root.FindFirst(TreeScope.Descendants, cond);
                if (el != null)
                {
                    var br = el.Current.BoundingRectangle;
                    if (!br.IsEmpty && br.Width >= 120 && br.Height >= 120)
                    {
                        viewportRect = new Win32.RECT
                        {
                            Left = (int)Math.Round(br.Left),
                            Top = (int)Math.Round(br.Top),
                            Right = (int)Math.Round(br.Right),
                            Bottom = (int)Math.Round(br.Bottom)
                        };
                        return true;
                    }
                }
            }

            // Fallback: use TopContainerView bottom as top edge of viewport
            var topCond = new PropertyCondition(AutomationElement.ClassNameProperty, "TopContainerView");
            var topEl = root.FindFirst(TreeScope.Descendants, topCond);
            if (topEl != null)
            {
                var tr = topEl.Current.BoundingRectangle;
                if (!tr.IsEmpty && tr.Bottom > winRect.Top && tr.Bottom < winRect.Bottom - 100)
                {
                    var dwm = Win32.GetDwmFrameBounds(hwnd);
                    viewportRect = new Win32.RECT
                    {
                        Left = dwm.Left,
                        Top = (int)Math.Round(tr.Bottom),
                        Right = dwm.Right,
                        Bottom = dwm.Bottom
                    };
                    return true;
                }
            }
        }
        catch
        {
            // UIA element may disappear if window is closing
        }
        return false;
    }
}
