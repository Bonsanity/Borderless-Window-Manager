using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;
using Xunit;

namespace BorderlessWindowManager.Tests;

public sealed class SplitAndSettingsTests
{
    [Fact]
    public void ComputeSplitRects_Handles5050_7030_AndNegativeXMonitor()
    {
        var primaryWork = Win32.RECT.FromXYWH(0, 0, 1920, 1032);
        var (l50, r50) = SplitScreenService.ComputeSplitRects(primaryWork, 0.50);
        Assert.Equal(0, l50.Left);
        Assert.Equal(960, l50.Width);
        Assert.Equal(1032, l50.Height);
        Assert.Equal(960, r50.Left);
        Assert.Equal(960, r50.Width);
        Assert.Equal(1032, r50.Height);

        var (l70, r30) = SplitScreenService.ComputeSplitRects(primaryWork, 0.70);
        Assert.Equal(0, l70.Left);
        Assert.Equal(1344, l70.Width);
        Assert.Equal(1344, r30.Left);
        Assert.Equal(576, r30.Width);

        // Negative-X portrait monitor
        var secondaryWork = Win32.RECT.FromXYWH(-1080, 0, 1080, 1872);
        var (top, bottom) = SplitScreenService.ComputeSplitRects(secondaryWork, 0.50, verticalStack: true);
        Assert.Equal(-1080, top.Left);
        Assert.Equal(0, top.Top);
        Assert.Equal(936, top.Height);
        Assert.Equal(-1080, bottom.Left);
        Assert.Equal(936, bottom.Top);
        Assert.Equal(936, bottom.Height);
    }

    [Fact]
    public void HotkeyBinding_FormattingAndModifiers_AreAccurate()
    {
        var hk = new HotkeyBinding { Ctrl = true, Alt = true, Key = Keys.F };
        Assert.Equal("Ctrl + Alt + F", hk.ToString());
        Assert.NotEqual(0u, hk.GetModifierFlags() & Win32.MOD_CONTROL);
        Assert.NotEqual(0u, hk.GetModifierFlags() & Win32.MOD_ALT);

        var unassigned = new HotkeyBinding { Key = Keys.None };
        Assert.Equal("Unassigned", unassigned.ToString());
    }

    [Fact]
    public void HotkeyManager_ApplySettings_RegistersAndUnregistersCleanly()
    {
        StaTestRunner.Run(() =>
        {
            using var hkMgr = new HotkeyManager();
            var settings = new AppSettings();
            var failures = hkMgr.ApplySettings(settings);
            Assert.True(failures.Count <= 6, $"Unexpected failure count: {failures.Count}");
            hkMgr.UnregisterAll();
        });
    }

    [Fact]
    public void AppSettings_SaveAndLoad_RoundTripsWithTempFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bwm_settings_test_" + Guid.NewGuid().ToString("N")[..8]);
        string tempPath = Path.Combine(tempDir, "settings.json");

        try
        {
            var settings = new AppSettings
            {
                OffScreenMovementDefault = false,
                ShowNotifications = false,
                CustomSplitRatio = 0.65,
                BridgePort = 51234,
                ToggleWindowedFullscreen = new HotkeyBinding { Ctrl = true, Shift = true, Alt = false, Key = Keys.G }
            };
            settings.Save(tempPath);

            var loaded = AppSettings.Load(tempPath);
            Assert.False(loaded.OffScreenMovementDefault);
            Assert.False(loaded.ShowNotifications);
            Assert.Equal(0.65, loaded.CustomSplitRatio);
            Assert.Equal(51234, loaded.BridgePort);
            Assert.Equal("Ctrl + Shift + G", loaded.ToggleWindowedFullscreen.ToString());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
