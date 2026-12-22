using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Tests;

internal static class RestoreFilterTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    public static void TestRestoreAllAndDisposeSkipModeNoneWindows()
    {
        using var positionedForm = new Form
        {
            Text = "BWM ModeNone Test",
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(120, 120, 400, 300),
            ShowInTaskbar = false
        };
        using var borderlessForm = new Form
        {
            Text = "BWM Borderless Test",
            FormBorderStyle = FormBorderStyle.Sizable,
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(180, 180, 400, 300),
            ShowInTaskbar = false
        };

        positionedForm.Show();
        borderlessForm.Show();
        Application.DoEvents();

        Win32.GetWindowRect(positionedForm.Handle, out var posOrigRect);
        Win32.GetWindowRect(borderlessForm.Handle, out var borderlessOrigRect);

        using var wm = new WindowManagerService { AllowOwnProcessForTest = true };

        // Move positionedForm without changing its modification mode (Mode == WindowModificationMode.None)
        Assert(wm.MoveAndResizeRaw(positionedForm.Handle, 260, 220, 450, 320), "MoveAndResizeRaw failed");
        Application.DoEvents();
        Assert(wm.GetSnapshot(positionedForm.Handle)?.Mode == WindowModificationMode.None,
            "Positioned window should remain Mode=None");

        // Enable borderless on borderlessForm (Mode == WindowModificationMode.Borderless)
        Assert(wm.EnableBorderless(borderlessForm.Handle, WindowModificationMode.Borderless),
            "EnableBorderless failed");
        Application.DoEvents();

        // Simulate Emergency Restore (Ctrl+Alt+E): only Mode != None should be restored
        int restoredCount = wm.RestoreAllWindows();
        Application.DoEvents();

        Assert(restoredCount == 1, $"Expected RestoreAllWindows to restore only 1 modified window, restored {restoredCount}");

        Win32.GetWindowRect(positionedForm.Handle, out var posAfterEmergency);
        Assert(posAfterEmergency.Left == 260 && posAfterEmergency.Top == 220 && posAfterEmergency.Width == 450,
            $"Mode=None window was reverted by RestoreAllWindows from (260,220,450x320) to {posAfterEmergency}");

        Win32.GetWindowRect(borderlessForm.Handle, out var borderlessAfterRestore);
        Assert(Math.Abs(borderlessAfterRestore.Left - borderlessOrigRect.Left) <= 2 &&
               Math.Abs(borderlessAfterRestore.Top - borderlessOrigRect.Top) <= 2,
            $"Borderless window was not restored to {borderlessOrigRect}: got {borderlessAfterRestore}");

        // Explicit single-window restore (e.g., Ctrl+Alt+R or WindowPositionForm "Restore Original") still works
        Assert(wm.RestoreWindow(positionedForm.Handle), "Explicit RestoreWindow on Mode=None window should still succeed");
        Application.DoEvents();
        Win32.GetWindowRect(positionedForm.Handle, out var posAfterExplicitRestore);
        Assert(Math.Abs(posAfterExplicitRestore.Left - posOrigRect.Left) <= 2 &&
               Math.Abs(posAfterExplicitRestore.Top - posOrigRect.Top) <= 2,
            $"Explicit RestoreWindow did not restore positionedForm to {posOrigRect}: got {posAfterExplicitRestore}");

        // Also test MoveAndResizeVisibleBounds + Dispose() (Exit path) leaves Mode=None positioned windows intact
        var splitRect = Win32.RECT.FromXYWH(300, 240, 460, 340);
        Assert(wm.MoveAndResizeVisibleBounds(positionedForm.Handle, splitRect), "MoveAndResizeVisibleBounds failed");
        Application.DoEvents();
        Win32.GetWindowRect(positionedForm.Handle, out var splitActualRect);

        wm.Dispose();
        Application.DoEvents();

        Win32.GetWindowRect(positionedForm.Handle, out var posAfterDispose);
        Assert(posAfterDispose.Left == splitActualRect.Left && posAfterDispose.Top == splitActualRect.Top &&
               posAfterDispose.Width == splitActualRect.Width && posAfterDispose.Height == splitActualRect.Height,
            $"Mode=None window was reverted on Dispose() from {splitActualRect} to {posAfterDispose}");
    }

    public static void TestDocsAndManifestAccuracy()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string readme = File.ReadAllText(Path.Combine(repoRoot, "README.md"));
        Assert(readme.Contains("WindowCoordinator.cs", StringComparison.Ordinal), "README.md must list WindowCoordinator.cs");
        Assert(readme.Contains("WindowStateSnapshot.cs", StringComparison.Ordinal), "README.md must list WindowStateSnapshot.cs");
        Assert(readme.Contains("AppSettings.cs", StringComparison.Ordinal), "README.md must list AppSettings.cs");
        Assert(readme.Contains("toolbar", StringComparison.OrdinalIgnoreCase),
            "README.md must clarify toolbar-icon requirement for non-YouTube HTML5 video");

        string manifestJson = File.ReadAllText(Path.Combine(repoRoot, "extension", "manifest.json"));
        using var doc = JsonDocument.Parse(manifestJson);
        string desc = doc.RootElement.GetProperty("description").GetString() ?? string.Empty;
        Assert(desc.Contains("toolbar", StringComparison.OrdinalIgnoreCase) && desc.Contains("YouTube", StringComparison.OrdinalIgnoreCase),
            $"extension/manifest.json description should clarify YouTube hotkeys vs generic toolbar click: {desc}");
    }
}
