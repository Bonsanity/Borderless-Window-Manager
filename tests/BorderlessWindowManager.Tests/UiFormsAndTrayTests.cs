using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.UI;
using Xunit;

namespace BorderlessWindowManager.Tests;

[Collection("DesktopUI")]
public sealed class UiFormsAndTrayTests
{
    private static T? FindControl<T>(Control root, Func<T, bool>? predicate = null) where T : Control
    {
        foreach (Control c in root.Controls)
        {
            if (c is T match && (predicate == null || predicate(match)))
                return match;
            var nested = FindControl(c, predicate);
            if (nested != null)
                return nested;
        }
        return null;
    }

    [Fact]
    public void TrayApplicationContext_InitializesWithEphemeralPort_TogglesOffScreen_AndExitsCleanly()
    {
        StaTestRunner.Run(() =>
        {
            var settings = new AppSettings
            {
                BridgePort = 0,
                ShowNotifications = false,
                OffScreenMovementDefault = true
            };

            var ctx = new TrayApplicationContext(settings);
            try
            {
                Assert.True(ctx.BridgePort > 0, $"Expected ephemeral bridge port > 0, got {ctx.BridgePort}");
                Assert.True(ctx.OffScreenMovementEnabled);
                Assert.NotNull(ctx.ContextMenu);
                Assert.Contains(ctx.ContextMenu!.Items.Cast<ToolStripItem>(),
                    item => item.Text?.Contains("Split Screen", StringComparison.Ordinal) == true);

                ctx.ToggleOffScreenModeForTest();
                Assert.False(ctx.OffScreenMovementEnabled);

                ctx.ToggleOffScreenModeForTest();
                Assert.True(ctx.OffScreenMovementEnabled);
            }
            finally
            {
                ctx.ExitThread();
            }
        });
    }

    [Fact]
    public void SettingsForm_LoadsBindings_ResetsDefaults_AndSavesViaCallback()
    {
        StaTestRunner.Run(() =>
        {
            var settings = new AppSettings
            {
                OffScreenMovementDefault = false,
                ShowNotifications = false,
                CustomSplitRatio = 0.60,
                ToggleWindowedFullscreen = new HotkeyBinding { Ctrl = true, Alt = false, Shift = true, Key = Keys.K }
            };

            AppSettings? savedSettings = null;
            using var form = new SettingsForm(settings, s => savedSettings = s);
            form.Show();
            Application.DoEvents();

            var txt = FindControl<TextBox>(form);
            Assert.NotNull(txt);
            Assert.Equal("Ctrl + Shift + K", txt!.Text);

            var btnDefaults = FindControl<Button>(form, b => b.Text == "Reset Defaults");
            Assert.NotNull(btnDefaults);
            btnDefaults!.PerformClick();
            Application.DoEvents();
            Assert.Equal("Ctrl + Alt + F", txt.Text);

            var btnSave = FindControl<Button>(form, b => b.Text == "Save");
            Assert.NotNull(btnSave);
            btnSave!.PerformClick();
            Application.DoEvents();

            Assert.Same(settings, savedSettings);
            Assert.True(settings.OffScreenMovementDefault);
            Assert.True(settings.ShowNotifications);
            Assert.Equal(0.70, settings.CustomSplitRatio);
            form.Close();
        });
    }

    [Fact]
    public void SplitConfigForm_InitializesControls_AndUpdatesRatioPresets()
    {
        StaTestRunner.Run(() =>
        {
            using var wm = new WindowManagerService();
            using var bridge = new BrowserBridgeServer(0);
            var split = new SplitScreenService(wm);
            using var coordinator = new WindowCoordinator(wm, bridge, split);

            using var form = new SplitConfigForm(coordinator, 0.70);
            form.Show();
            Application.DoEvents();

            var ratioBox = FindControl<NumericUpDown>(form);
            Assert.NotNull(ratioBox);
            Assert.Equal(70m, ratioBox!.Value);

            var btn50 = FindControl<Button>(form, b => b.Text == "50/50");
            var btn30 = FindControl<Button>(form, b => b.Text == "30/70");
            Assert.NotNull(btn50);
            Assert.NotNull(btn30);

            btn50!.PerformClick();
            Assert.Equal(50m, ratioBox.Value);

            btn30!.PerformClick();
            Assert.Equal(30m, ratioBox.Value);

            form.Close();
        });
    }

    [Fact]
    public void WindowPositionForm_InitializesCoordinateInputsAndPresetButtons()
    {
        StaTestRunner.Run(() =>
        {
            using var wm = new WindowManagerService();
            using var form = new WindowPositionForm(wm, IntPtr.Zero);
            form.Show();
            Application.DoEvents();

            Assert.NotNull(FindControl<Button>(form, b => b.Text == "Push Top -80px"));
            Assert.NotNull(FindControl<Button>(form, b => b.Text == "Recover On-Screen"));
            Assert.NotNull(FindControl<Button>(form, b => b.Text == "Restore Original"));
            Assert.NotNull(FindControl<Button>(form, b => b.Text == "Apply"));

            form.Close();
        });
    }
}
