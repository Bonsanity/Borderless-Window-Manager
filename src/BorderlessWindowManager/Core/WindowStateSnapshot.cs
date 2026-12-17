using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

public enum WindowModificationMode
{
    None = 0,
    Borderless = 1,
    WindowedFullscreen = 2
}

public sealed class WindowStateSnapshot
{
    public required IntPtr Hwnd { get; init; }
    public required string Title { get; set; }
    public required string ProcessName { get; init; }
    public required string ClassName { get; init; }

    public required Win32.RECT OriginalRect { get; init; }
    public required Win32.RECT OriginalDwmBounds { get; init; }
    public required Win32.WINDOWPLACEMENT OriginalPlacement { get; init; }
    public required long OriginalStyle { get; init; }
    public required long OriginalExStyle { get; init; }
    public required bool WasMaximized { get; init; }
    public required uint OriginalDpi { get; init; }

    // Viewport crop insets relative to GetWindowRect when Chromium viewport cropping is active
    public int CropLeft { get; set; }
    public int CropTop { get; set; }
    public int CropRight { get; set; }
    public int CropBottom { get; set; }
    public bool UsesRegionCrop { get; set; }

    public WindowModificationMode Mode { get; set; }
    public DateTime ModifiedAtUtc { get; init; } = DateTime.UtcNow;
    internal bool? IsBrowserOverride { get; set; }

    public bool IsBrowserWindow =>
        IsBrowserOverride ??
        (ClassName == "Chrome_WidgetWin_1" &&
         (ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
          ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
          ProcessName.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
          ProcessName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase)));
}
