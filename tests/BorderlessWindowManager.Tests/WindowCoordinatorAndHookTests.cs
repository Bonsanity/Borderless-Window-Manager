using System.Drawing;
using System.Windows.Forms;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;
using Xunit;

namespace BorderlessWindowManager.Tests;

[Collection("DesktopUI")]
public sealed class WindowCoordinatorAndHookTests
{
    [Fact]
    public async Task WindowCoordinator_ToggleWindowedFullscreen_AndRestore_ModifiesAndRestoresForm()
    {
        await StaTestRunner.RunAsync(async () =>
        {
            using var form = new Form
            {
                Text = "BWM Coordinator Test",
                FormBorderStyle = FormBorderStyle.Sizable,
                StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(140, 140, 420, 320),
                ShowInTaskbar = false
            };
            form.Show();
            Application.DoEvents();

            long origStyle = Win32.GetWindowLongPtr(form.Handle, Win32.GWL_STYLE).ToInt64();

            using var wm = new WindowManagerService { AllowOwnProcessForTest = true };
            using var bridge = new BrowserBridgeServer(0);
            bridge.Start();
            var split = new SplitScreenService(wm);
            using var coordinator = new WindowCoordinator(wm, bridge, split);

            var notifications = new List<string>();
            coordinator.NotifyUser += notifications.Add;

            await coordinator.ToggleWindowedFullscreenAsync(form.Handle);
            Application.DoEvents();

            Assert.True(wm.IsWindowModified(form.Handle));
            Assert.Equal(WindowModificationMode.WindowedFullscreen, wm.GetSnapshot(form.Handle)?.Mode);
            long borderlessStyle = Win32.GetWindowLongPtr(form.Handle, Win32.GWL_STYLE).ToInt64();
            Assert.Equal(0L, borderlessStyle & Win32.WS_CAPTION);
            Assert.Contains(notifications, n => n.Contains("Borderless fullscreen enabled", StringComparison.Ordinal));

            await coordinator.ToggleWindowedFullscreenAsync(form.Handle);
            Application.DoEvents();

            Assert.False(wm.IsWindowModified(form.Handle));
            long restoredStyle = Win32.GetWindowLongPtr(form.Handle, Win32.GWL_STYLE).ToInt64();
            Assert.Equal(origStyle & Win32.WS_CAPTION, restoredStyle & Win32.WS_CAPTION);
            Assert.Contains(notifications, n => n.Contains("Restored", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task WindowCoordinator_EmergencyRestoreAll_WhenEmpty_NotifiesNoModifiedWindows()
    {
        using var wm = new WindowManagerService();
        using var bridge = new BrowserBridgeServer(0);
        var split = new SplitScreenService(wm);
        using var coordinator = new WindowCoordinator(wm, bridge, split);

        string? message = null;
        coordinator.NotifyUser += msg => message = msg;

        await coordinator.EmergencyRestoreAllAsync();

        Assert.Equal("No modified windows to restore.", message);
    }

    [Fact]
    public void OnLowLevelMouse_PassesThroughNegativeNCode_AndIneligibleClicks()
    {
        using var wm = new WindowManagerService
        {
            OffScreenMovementEnabled = true,
            IsKeyDownForTest = vk => vk == Win32.VK_MENU,
            RootWindowAtPointForTest = _ => new IntPtr(0x1234),
            CanQuickDragForTest = _ => false
        };

        IntPtr negResult = wm.InvokeLowLevelMouseForTest(-1, Win32.WM_LBUTTONDOWN, new Win32.POINT { X = 10, Y = 10 });
        Assert.Equal(IntPtr.Zero, negResult);

        IntPtr ineligibleResult = wm.InvokeLowLevelMouseForTest(0, Win32.WM_LBUTTONDOWN, new Win32.POINT { X = 10, Y = 10 });
        Assert.Equal(IntPtr.Zero, ineligibleResult);
    }

    [Fact]
    public void OnLowLevelMouse_AltLeftAndRightDrag_SwallowsStartAndMatchingUp()
    {
        bool altDown = true;
        var targetHwnd = new IntPtr(0x4321);

        using var wm = new WindowManagerService
        {
            OffScreenMovementEnabled = true,
            IsKeyDownForTest = vk => vk == Win32.VK_MENU && altDown,
            RootWindowAtPointForTest = _ => targetHwnd,
            CanQuickDragForTest = hwnd => hwnd == targetHwnd
        };

        // Move drag (Alt + LeftButtonDown -> MouseMove -> LeftButtonUp)
        IntPtr downLeft = wm.InvokeLowLevelMouseForTest(0, Win32.WM_LBUTTONDOWN, new Win32.POINT { X = 50, Y = 50 });
        Assert.Equal(new IntPtr(1), downLeft);

        IntPtr moveLeft = wm.InvokeLowLevelMouseForTest(0, Win32.WM_MOUSEMOVE, new Win32.POINT { X = 75, Y = 80 });
        Assert.Equal(IntPtr.Zero, moveLeft);

        altDown = false;
        IntPtr upLeft = wm.InvokeLowLevelMouseForTest(0, Win32.WM_LBUTTONUP, new Win32.POINT { X = 75, Y = 80 });
        Assert.Equal(new IntPtr(1), upLeft);

        // Unrelated LeftButtonUp after drag ended passes through
        IntPtr extraUpLeft = wm.InvokeLowLevelMouseForTest(0, Win32.WM_LBUTTONUP, new Win32.POINT { X = 75, Y = 80 });
        Assert.Equal(IntPtr.Zero, extraUpLeft);

        // Resize drag (Alt + RightButtonDown -> MouseMove -> RightButtonUp)
        altDown = true;
        IntPtr downRight = wm.InvokeLowLevelMouseForTest(0, Win32.WM_RBUTTONDOWN, new Win32.POINT { X = 90, Y = 90 });
        Assert.Equal(new IntPtr(1), downRight);

        IntPtr moveRight = wm.InvokeLowLevelMouseForTest(0, Win32.WM_MOUSEMOVE, new Win32.POINT { X = 120, Y = 110 });
        Assert.Equal(IntPtr.Zero, moveRight);

        altDown = false;
        IntPtr upRight = wm.InvokeLowLevelMouseForTest(0, Win32.WM_RBUTTONUP, new Win32.POINT { X = 120, Y = 110 });
        Assert.Equal(new IntPtr(1), upRight);
    }
}
