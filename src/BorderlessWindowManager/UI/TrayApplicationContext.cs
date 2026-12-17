using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.Sockets;
using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Core;

namespace BorderlessWindowManager.UI;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly AppSettings _settings;
    private readonly WindowManagerService _windowManager;
    private readonly BrowserBridgeServer _bridge;
    private readonly SplitScreenService _splitService;
    private readonly WindowCoordinator _coordinator;
    private readonly HotkeyManager _hotkeyManager;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly ToolStripMenuItem _mnuOffScreen;
    private readonly ToolStripMenuItem _mnuStatus;
    private readonly bool _bridgePortConflict;

    internal bool IsBridgeListening => _bridge.IsListening;
    internal string? StartupWarning { get; }
    internal string StatusMenuText => _mnuStatus.Text ?? string.Empty;

    public TrayApplicationContext()
        : this(AppSettings.Load())
    {
    }

    internal TrayApplicationContext(AppSettings settings, Action<WindowManagerService>? onWindowManagerCreated = null)
    {
        WindowManagerService? windowManager = null;
        BrowserBridgeServer? bridge = null;
        WindowCoordinator? coordinator = null;
        HotkeyManager? hotkeyManager = null;
        Icon? trayIcon = null;
        ContextMenuStrip? menu = null;
        NotifyIcon? notifyIcon = null;

        try
        {
            _settings = settings;
            windowManager = new WindowManagerService
            {
                OffScreenMovementEnabled = _settings.OffScreenMovementDefault
            };
            _windowManager = windowManager;
            onWindowManagerCreated?.Invoke(windowManager);

            bridge = new BrowserBridgeServer(_settings.BridgePort);
            _bridge = bridge;
            string? bridgeWarning = null;
            try
            {
                bridge.Start();
            }
            catch (SocketException ex)
            {
                _bridgePortConflict = true;
                bridgeWarning = $"Browser bridge port {_settings.BridgePort} is already in use ({ex.SocketErrorCode}); extension sync is disabled.";
            }

            _splitService = new SplitScreenService(windowManager);
            coordinator = new WindowCoordinator(windowManager, bridge, _splitService);
            _coordinator = coordinator;
            hotkeyManager = new HotkeyManager();
            _hotkeyManager = hotkeyManager;

            trayIcon = CreateAppIcon();
            _trayIcon = trayIcon;
            _mnuOffScreen = new ToolStripMenuItem("Enable Off-Screen Positioning")
            {
                Checked = _windowManager.OffScreenMovementEnabled,
                CheckOnClick = false
            };
            _mnuStatus = new ToolStripMenuItem("Modified Windows: 0  |  Bridge: Waiting")
            {
                Enabled = false
            };

            menu = BuildContextMenu();
            notifyIcon = new NotifyIcon
            {
                Icon = _trayIcon,
                Text = "Borderless Window Manager",
                ContextMenuStrip = menu,
                Visible = true
            };
            _notifyIcon = notifyIcon;
            _notifyIcon.DoubleClick += async (_, _) => await _coordinator.ToggleWindowedFullscreenAsync();

            _coordinator.NotifyUser += ShowBalloon;
            _windowManager.WindowStateChanged += (_, _) => UpdateStatusText();
            _bridge.ClientCountChanged += _ => MarshalUi(UpdateStatusText);
            _hotkeyManager.HotkeyPressed += async action => await HandleHotkeyAsync(action);

            var failures = _hotkeyManager.ApplySettings(_settings);
            UpdateStatusText();

            var warnings = new List<string>();
            if (bridgeWarning != null)
                warnings.Add(bridgeWarning);
            if (failures.Count > 0)
                warnings.Add($"Some shortcuts could not register (already in use):\n{string.Join(", ", failures)}");

            if (warnings.Count > 0)
            {
                StartupWarning = string.Join("\n", warnings);
                ShowBalloon(StartupWarning, ToolTipIcon.Warning);
            }
            else if (_settings.ShowNotifications)
            {
                ShowBalloon($"Running in tray.\nFullscreen: {_settings.ToggleWindowedFullscreen} | Split: {_settings.SplitFiftyFifty}");
            }
        }
        catch
        {
            if (notifyIcon != null)
            {
                notifyIcon.Visible = false;
                notifyIcon.Dispose();
            }
            menu?.Dispose();
            trayIcon?.Dispose();
            hotkeyManager?.Dispose();
            coordinator?.Dispose();
            bridge?.Dispose();
            windowManager?.Dispose();
            throw;
        }
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();

        var mnuWindowedFs = new ToolStripMenuItem($"Toggle Windowed Fullscreen ({_settings.ToggleWindowedFullscreen})");
        mnuWindowedFs.Click += async (_, _) => await _coordinator.ToggleWindowedFullscreenAsync();

        var mnuBorderless = new ToolStripMenuItem("Toggle Borderless Mode (Window Only)");
        mnuBorderless.Click += async (_, _) => await _coordinator.ToggleBorderlessOnlyAsync();

        var mnuSplit = new ToolStripMenuItem("Split Screen");
        var mnuSplit50 = new ToolStripMenuItem($"50/50 Split ({_settings.SplitFiftyFifty})");
        mnuSplit50.Click += (_, _) => _coordinator.ArrangeSplit(0.50);
        var mnuSplit70 = new ToolStripMenuItem($"70/30 Split ({_settings.SplitSeventyThirty})");
        mnuSplit70.Click += (_, _) => _coordinator.ArrangeSplit(0.70);
        var mnuSplit30 = new ToolStripMenuItem("30/70 Split");
        mnuSplit30.Click += (_, _) => _coordinator.ArrangeSplit(0.30);
        var mnuSnapLeft = new ToolStripMenuItem("Snap Active Window Left (50%)");
        mnuSnapLeft.Click += (_, _) => _splitService.SnapSingleWindowToHalf(_coordinator.ResolveTargetWindow(), leftSide: true);
        var mnuSnapRight = new ToolStripMenuItem("Snap Active Window Right (50%)");
        mnuSnapRight.Click += (_, _) => _splitService.SnapSingleWindowToHalf(_coordinator.ResolveTargetWindow(), leftSide: false);
        var mnuSplitCustom = new ToolStripMenuItem("Custom Split / Pick Windows...");
        mnuSplitCustom.Click += (_, _) =>
        {
            using var dlg = new SplitConfigForm(_coordinator, _settings.CustomSplitRatio);
            dlg.ShowDialog();
        };
        mnuSplit.DropDownItems.AddRange([mnuSplit50, mnuSplit70, mnuSplit30, new ToolStripSeparator(), mnuSnapLeft, mnuSnapRight, new ToolStripSeparator(), mnuSplitCustom]);

        _mnuOffScreen.ShortcutKeyDisplayString = _settings.ToggleOffScreenMovement.ToString();
        _mnuOffScreen.Click += (_, _) => ToggleOffScreenMode();

        var mnuPosition = new ToolStripMenuItem("Move / Resize Window (Custom Coordinates)...");
        mnuPosition.Click += (_, _) =>
        {
            using var dlg = new WindowPositionForm(_windowManager, _coordinator.ResolveTargetWindow());
            dlg.ShowDialog();
        };

        var mnuRestoreOne = new ToolStripMenuItem($"Restore Selected Window ({_settings.RestoreSelectedWindow})");
        mnuRestoreOne.Click += async (_, _) => await _coordinator.RestoreSelectedWindowAsync();

        var mnuRestoreAll = new ToolStripMenuItem($"Restore All Modified Windows ({_settings.EmergencyRestoreAll})");
        mnuRestoreAll.Click += async (_, _) => await _coordinator.EmergencyRestoreAllAsync();

        var mnuExt = new ToolStripMenuItem("Companion Browser Extension Setup...");
        mnuExt.Click += (_, _) =>
        {
            string extPath = ResolveExtensionFolderPath();
            using var dlg = new ExtensionSetupForm(_bridge, extPath);
            dlg.ShowDialog();
        };

        var mnuSettings = new ToolStripMenuItem("Configure Hotkeys & Settings...");
        mnuSettings.Click += (_, _) => OpenSettings();

        var mnuExit = new ToolStripMenuItem("Exit (Restores All Windows)");
        mnuExit.Click += (_, _) => ExitThread();

        menu.Items.AddRange([
            _mnuStatus,
            new ToolStripSeparator(),
            mnuWindowedFs,
            mnuBorderless,
            mnuSplit,
            new ToolStripSeparator(),
            _mnuOffScreen,
            mnuPosition,
            new ToolStripSeparator(),
            mnuRestoreOne,
            mnuRestoreAll,
            new ToolStripSeparator(),
            mnuExt,
            mnuSettings,
            new ToolStripSeparator(),
            mnuExit
        ]);

        return menu;
    }

    private async Task HandleHotkeyAsync(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleWindowedFullscreen:
                await _coordinator.ToggleWindowedFullscreenAsync();
                break;
            case HotkeyAction.RestoreSelectedWindow:
                await _coordinator.RestoreSelectedWindowAsync();
                break;
            case HotkeyAction.ToggleOffScreenMovement:
                ToggleOffScreenMode();
                break;
            case HotkeyAction.SplitFiftyFifty:
                _coordinator.ArrangeSplit(0.50);
                break;
            case HotkeyAction.SplitSeventyThirty:
                _coordinator.ArrangeSplit(0.70);
                break;
            case HotkeyAction.EmergencyRestoreAll:
                await _coordinator.EmergencyRestoreAllAsync();
                break;
        }
    }

    private void ToggleOffScreenMode()
    {
        bool next = !_windowManager.OffScreenMovementEnabled;
        _windowManager.OffScreenMovementEnabled = next;
        _mnuOffScreen.Checked = next;
        ShowBalloon(next
            ? "Off-screen positioning ON (Alt+LeftDrag to move beyond edges, Alt+RightDrag to resize)."
            : "Off-screen positioning OFF.");
    }

    private void OpenSettings()
    {
        using var dlg = new SettingsForm(_settings);
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            var failures = _hotkeyManager.ApplySettings(_settings);
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.ContextMenuStrip = BuildContextMenu();
            UpdateStatusText();

            if (failures.Count > 0)
                ShowBalloon($"Saved, but could not register: {string.Join(", ", failures)}", ToolTipIcon.Warning);
            else
                ShowBalloon("Settings and hotkeys updated.");
        }
    }

    private void UpdateStatusText()
    {
        int modified = _windowManager.ManagedWindows.Count;
        int bridgeCount = _bridge.ConnectedClientCount;
        string bridgeLabel = _bridgePortConflict
            ? "Unavailable (Port Conflict)"
            : bridgeCount > 0 ? $"Connected ({bridgeCount})" : "Standby";
        _mnuStatus.Text = $"Tracked Windows: {modified}  |  Extension: {bridgeLabel}";
        string notifyBridge = _bridgePortConflict ? "Port Conflict" : bridgeLabel;
        _notifyIcon.Text = $"Borderless Window Manager ({modified} tracked, Ext: {notifyBridge})";
    }

    private void ShowBalloon(string text) => ShowBalloon(text, ToolTipIcon.Info);

    private void ShowBalloon(string text, ToolTipIcon icon)
    {
        if (!_settings.ShowNotifications && icon == ToolTipIcon.Info)
            return;
        _notifyIcon.ShowBalloonTip(2500, "Borderless Window Manager", text, icon);
    }

    private void MarshalUi(Action action)
    {
        var menu = _notifyIcon.ContextMenuStrip;
        if (menu != null && menu.InvokeRequired && !menu.IsDisposed)
        {
            try { menu.BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }

    private static string ResolveExtensionFolderPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string besideExe = Path.Combine(baseDir, "extension");
        if (Directory.Exists(besideExe))
            return besideExe;

        // Walk up from bin/Debug/net9.0-windows during development
        DirectoryInfo? dir = new(baseDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "extension");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return besideExe;
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(24, 34, 56));
            using var accentBrush = new SolidBrush(Color.FromArgb(0, 168, 255));
            using var pen = new Pen(Color.White, 2f);

            g.FillRectangle(bgBrush, 2, 4, 28, 24);
            g.FillRectangle(accentBrush, 4, 6, 12, 20);
            g.DrawRectangle(pen, 2, 4, 28, 24);
            g.DrawLine(pen, 16, 4, 16, 28);
        }
        IntPtr hIcon = bmp.GetHicon();
        return (Icon)Icon.FromHandle(hIcon).Clone();
    }

    protected override void ExitThreadCore()
    {
        _notifyIcon.Visible = false;
        _hotkeyManager.Dispose();
        _coordinator.Dispose();
        _windowManager.Dispose();
        _bridge.Dispose();
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
        base.ExitThreadCore();
    }
}
