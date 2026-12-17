using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.UI;

namespace BorderlessWindowManager.Tests;

internal static class UiRegressionTests
{
    public static void TestSettingsRebuildMenuItemsAndClickHandlers()
    {
        var settings = new AppSettings
        {
            BridgePort = 48105,
            ShowNotifications = false,
            OffScreenMovementDefault = true,
            ToggleWindowedFullscreen = new HotkeyBinding(),
            RestoreSelectedWindow = new HotkeyBinding(),
            ToggleOffScreenMovement = new HotkeyBinding(),
            SplitFiftyFifty = new HotkeyBinding(),
            EmergencyRestoreAll = new HotkeyBinding(),
            SplitSeventyThirty = new HotkeyBinding()
        };

        var ctx = new TrayApplicationContext(settings);
        try
        {
            settings.ToggleOffScreenMovement = new HotkeyBinding { Ctrl = true, Alt = true, Shift = true, Key = Keys.F23 };
            ctx.ApplyUpdatedSettings();

            var menu1 = ctx.ContextMenu!;
            var status1 = menu1.Items.OfType<ToolStripMenuItem>().First(i => i.Text != null && i.Text.StartsWith("Tracked Windows:", StringComparison.Ordinal));
            var offScreen1 = menu1.Items.OfType<ToolStripMenuItem>().First(i => i.Text == "Enable Off-Screen Positioning");

            if (status1.IsDisposed)
                throw new Exception("Status menu item is disposed after rebuilding context menu.");
            if (offScreen1.IsDisposed)
                throw new Exception("Off-screen menu item is disposed after rebuilding context menu.");
            if (offScreen1.ShortcutKeyDisplayString != "Ctrl + Alt + Shift + F23")
                throw new Exception($"Shortcut label was not updated: {offScreen1.ShortcutKeyDisplayString}");

            offScreen1.PerformClick();
            if (ctx.WindowManager.OffScreenMovementEnabled || offScreen1.Checked)
                throw new Exception("First click after rebuild did not toggle OffScreenMovementEnabled off.");

            // Rebuild a second time while disabled and verify state & single-toggle behavior persist
            settings.ToggleOffScreenMovement = new HotkeyBinding();
            ctx.ApplyUpdatedSettings();

            var menu2 = ctx.ContextMenu!;
            var status2 = menu2.Items.OfType<ToolStripMenuItem>().First(i => i.Text != null && i.Text.StartsWith("Tracked Windows:", StringComparison.Ordinal));
            var offScreen2 = menu2.Items.OfType<ToolStripMenuItem>().First(i => i.Text == "Enable Off-Screen Positioning");

            if (status2.IsDisposed || offScreen2.IsDisposed)
                throw new Exception("Menu items disposed after second rebuild.");
            if (offScreen2.Checked)
                throw new Exception("Rebuilt Off-Screen menu item did not preserve disabled state.");

            offScreen2.PerformClick();
            if (!ctx.WindowManager.OffScreenMovementEnabled || !offScreen2.Checked)
                throw new Exception("Click after second rebuild did not toggle OffScreenMovementEnabled back on.");
        }
        finally
        {
            ctx.ExitThread();
            ctx.Dispose();
        }
    }
}
