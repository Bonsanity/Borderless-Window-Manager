using System.Diagnostics;
using System.Windows.Automation;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

internal static class UiAutomationHelper
{
    private const int MaxDepth = 10;
    private const int MaxVisitedNodes = 160;
    private const int SearchBudgetMs = 120;
    private const int BackgroundTimeoutMs = 220;

    private static readonly string[] ViewportClassCandidates =
    [
        "SidebarContentsSplitView",
        "ContentsWebView",
        "AppLayerView"
    ];

    public static bool TryGetBrowserViewportRect(IntPtr hwnd, Win32.RECT winRect, out Win32.RECT viewportRect)
    {
        viewportRect = default;
        if (hwnd == IntPtr.Zero)
            return false;

        Win32.GetWindowThreadProcessId(hwnd, out uint targetPid);
        if (targetPid != 0 && targetPid != Environment.ProcessId)
        {
            Win32.RECT captured = default;
            using var cts = new CancellationTokenSource(SearchBudgetMs);
            var task = Task.Run(() => TryFindViewportBounded(hwnd, winRect, cts.Token, out captured));
            if (task.Wait(BackgroundTimeoutMs) && task.Result)
            {
                viewportRect = captured;
                return true;
            }
            return false;
        }

        using var localCts = new CancellationTokenSource(SearchBudgetMs);
        return TryFindViewportBounded(hwnd, winRect, localCts.Token, out viewportRect);
    }

    private static bool TryFindViewportBounded(IntPtr hwnd, Win32.RECT winRect, CancellationToken ct, out Win32.RECT viewportRect)
    {
        viewportRect = default;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null)
                return false;

            var cacheRequest = new CacheRequest
            {
                TreeScope = TreeScope.Element,
                AutomationElementMode = AutomationElementMode.Full
            };
            cacheRequest.Add(AutomationElement.ClassNameProperty);
            cacheRequest.Add(AutomationElement.ControlTypeProperty);
            cacheRequest.Add(AutomationElement.BoundingRectangleProperty);

            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<(AutomationElement Element, int Depth)>();
            queue.Enqueue((root, 0));

            Win32.RECT? topFallback = null;
            var sw = Stopwatch.StartNew();
            int visited = 0;

            using (cacheRequest.Activate())
            {
                while (queue.Count > 0 && visited < MaxVisitedNodes && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < SearchBudgetMs)
                {
                    var (el, depth) = queue.Dequeue();
                    visited++;

                    if (depth > 0)
                    {
                        string cls = string.Empty;
                        ControlType? controlType = null;
                        System.Windows.Rect br = System.Windows.Rect.Empty;

                        try
                        {
                            cls = el.Cached.ClassName ?? string.Empty;
                            controlType = el.Cached.ControlType;
                            br = el.Cached.BoundingRectangle;
                        }
                        catch
                        {
                            continue;
                        }

                        if (Array.IndexOf(ViewportClassCandidates, cls) >= 0)
                        {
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
                        else if (cls == "TopContainerView" && !topFallback.HasValue)
                        {
                            if (!br.IsEmpty && br.Bottom > winRect.Top && br.Bottom < winRect.Bottom - 100)
                            {
                                var dwm = Win32.GetDwmFrameBounds(hwnd);
                                topFallback = new Win32.RECT
                                {
                                    Left = dwm.Left,
                                    Top = (int)Math.Round(br.Bottom),
                                    Right = dwm.Right,
                                    Bottom = dwm.Bottom
                                };
                            }
                        }

                        // Never descend into web page Document DOM trees
                        if (controlType == ControlType.Document)
                            continue;
                    }

                    if (depth >= MaxDepth)
                        continue;

                    AutomationElement? child;
                    try { child = walker.GetFirstChild(el, cacheRequest); }
                    catch { continue; }

                    while (child != null && visited + queue.Count < MaxVisitedNodes && !ct.IsCancellationRequested && sw.ElapsedMilliseconds < SearchBudgetMs)
                    {
                        queue.Enqueue((child, depth + 1));
                        try { child = walker.GetNextSibling(child, cacheRequest); }
                        catch { break; }
                    }
                }
            }

            if (topFallback.HasValue)
            {
                viewportRect = topFallback.Value;
                return true;
            }
        }
        catch
        {
            // UIA element may disappear if window is closing
        }
        return false;
    }
}
