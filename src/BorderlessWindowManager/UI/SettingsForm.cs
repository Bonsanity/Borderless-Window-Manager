using System.Drawing;
using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.UI;

public sealed class SettingsForm : Form
{
    private readonly AppSettings _settings;
    private readonly CheckBox _chkOffScreenDefault;
    private readonly CheckBox _chkNotifications;
    private readonly NumericUpDown _numCustomSplit;

    private readonly HotkeyBinding _hkFullscreen;
    private readonly HotkeyBinding _hkRestore;
    private readonly HotkeyBinding _hkOffScreen;
    private readonly HotkeyBinding _hkSplit50;
    private readonly HotkeyBinding _hkSplit70;
    private readonly HotkeyBinding _hkEmergency;

    private readonly Func<bool> _isWinKeyPressed;
    private readonly Dictionary<TextBox, HotkeyBinding> _hotkeyBindings = new();

    private readonly TextBox _txtFullscreen;
    private readonly TextBox _txtRestore;
    private readonly TextBox _txtOffScreen;
    private readonly TextBox _txtSplit50;
    private readonly TextBox _txtSplit70;
    private readonly TextBox _txtEmergency;

    public SettingsForm(AppSettings settings)
        : this(settings, IsWinKeyPressed)
    {
    }

    internal SettingsForm(AppSettings settings, Func<bool> isWinKeyPressed)
    {
        _isWinKeyPressed = isWinKeyPressed;
        _settings = settings;
        _hkFullscreen = settings.ToggleWindowedFullscreen.Clone();
        _hkRestore = settings.RestoreSelectedWindow.Clone();
        _hkOffScreen = settings.ToggleOffScreenMovement.Clone();
        _hkSplit50 = settings.SplitFiftyFifty.Clone();
        _hkSplit70 = settings.SplitSeventyThirty.Clone();
        _hkEmergency = settings.EmergencyRestoreAll.Clone();

        Text = "Borderless Window Manager - Settings & Hotkeys";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(490, 410);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 2,
            RowCount = 11
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 52));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 48));

        _txtFullscreen = CreateHotkeyBox(_hkFullscreen);
        _txtRestore = CreateHotkeyBox(_hkRestore);
        _txtOffScreen = CreateHotkeyBox(_hkOffScreen);
        _txtSplit50 = CreateHotkeyBox(_hkSplit50);
        _txtSplit70 = CreateHotkeyBox(_hkSplit70);
        _txtEmergency = CreateHotkeyBox(_hkEmergency);

        AddRow(layout, 0, "Toggle Windowed Fullscreen:", _txtFullscreen);
        AddRow(layout, 1, "Restore Selected Window:", _txtRestore);
        AddRow(layout, 2, "Toggle Off-Screen Movement:", _txtOffScreen);
        AddRow(layout, 3, "50/50 Split Screen:", _txtSplit50);
        AddRow(layout, 4, "70/30 Split Screen:", _txtSplit70);
        AddRow(layout, 5, "Emergency Restore All:", _txtEmergency);

        var hint = new Label
        {
            Text = "Click any shortcut box and press your desired key combination (Esc clears).",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 4, 0, 10)
        };
        layout.Controls.Add(hint, 0, 6);
        layout.SetColumnSpan(hint, 2);

        _chkOffScreenDefault = new CheckBox
        {
            Text = "Enable off-screen movement (Alt+Drag) on startup",
            Checked = settings.OffScreenMovementDefault,
            AutoSize = true
        };
        layout.Controls.Add(_chkOffScreenDefault, 0, 7);
        layout.SetColumnSpan(_chkOffScreenDefault, 2);

        _chkNotifications = new CheckBox
        {
            Text = "Show tray balloon notifications",
            Checked = settings.ShowNotifications,
            AutoSize = true
        };
        layout.Controls.Add(_chkNotifications, 0, 8);
        layout.SetColumnSpan(_chkNotifications, 2);

        _numCustomSplit = new NumericUpDown
        {
            Minimum = 20,
            Maximum = 80,
            Value = (decimal)Math.Clamp(Math.Round(settings.CustomSplitRatio * 100), 20, 80),
            Dock = DockStyle.Left,
            Width = 80
        };
        AddRow(layout, 9, "Default Custom Split (% Left):", _numCustomSplit);

        var btnPanel = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill,
            Height = 38
        };

        var btnSave = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 88 };
        var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 88 };
        var btnDefaults = new Button { Text = "Reset Defaults", Width = 110 };

        btnSave.Click += (_, _) => ApplyToSettings();
        btnDefaults.Click += (_, _) => ResetDefaults();

        btnPanel.Controls.Add(btnCancel);
        btnPanel.Controls.Add(btnSave);
        btnPanel.Controls.Add(btnDefaults);
        layout.Controls.Add(btnPanel, 0, 10);
        layout.SetColumnSpan(btnPanel, 2);

        Controls.Add(layout);
        AcceptButton = btnSave;
        CancelButton = btnCancel;
    }

    private static void AddRow(TableLayoutPanel panel, int row, string labelText, Control control)
    {
        var lbl = new Label
        {
            Text = labelText,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 6, 6)
        };
        control.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        control.Margin = new Padding(0, 3, 0, 3);
        panel.Controls.Add(lbl, 0, row);
        panel.Controls.Add(control, 1, row);
    }

    private TextBox CreateHotkeyBox(HotkeyBinding binding)
    {
        var tb = new TextBox
        {
            ReadOnly = true,
            Text = binding.ToString(),
            BackColor = SystemColors.Window
        };
        _hotkeyBindings[tb] = binding;

        tb.KeyDown += (_, e) =>
        {
            e.SuppressKeyPress = true;
            e.Handled = true;

            if (e.KeyCode == Keys.Escape)
            {
                ClearHotkeyBinding(tb, binding);
                return;
            }

            if (e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin)
                return;

            binding.Ctrl = e.Control;
            binding.Alt = e.Alt;
            binding.Shift = e.Shift;
            binding.Win = _isWinKeyPressed();
            binding.Key = e.KeyCode;
            tb.Text = binding.ToString();
        };

        return tb;
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape && ActiveControl is TextBox tb && _hotkeyBindings.TryGetValue(tb, out var binding))
        {
            ClearHotkeyBinding(tb, binding);
            return true;
        }

        return base.ProcessDialogKey(keyData);
    }

    private static void ClearHotkeyBinding(TextBox tb, HotkeyBinding binding)
    {
        binding.Ctrl = binding.Alt = binding.Shift = binding.Win = false;
        binding.Key = Keys.None;
        tb.Text = binding.ToString();
    }

    private static bool IsWinKeyPressed() =>
        (Win32.GetAsyncKeyState((int)Keys.LWin) & 0x8000) != 0 ||
        (Win32.GetAsyncKeyState((int)Keys.RWin) & 0x8000) != 0;

    private void ResetDefaults()
    {
        var def = new AppSettings();
        CopyInto(_hkFullscreen, def.ToggleWindowedFullscreen, _txtFullscreen);
        CopyInto(_hkRestore, def.RestoreSelectedWindow, _txtRestore);
        CopyInto(_hkOffScreen, def.ToggleOffScreenMovement, _txtOffScreen);
        CopyInto(_hkSplit50, def.SplitFiftyFifty, _txtSplit50);
        CopyInto(_hkSplit70, def.SplitSeventyThirty, _txtSplit70);
        CopyInto(_hkEmergency, def.EmergencyRestoreAll, _txtEmergency);
        _chkOffScreenDefault.Checked = def.OffScreenMovementDefault;
        _chkNotifications.Checked = def.ShowNotifications;
        _numCustomSplit.Value = (decimal)Math.Round(def.CustomSplitRatio * 100);
    }

    private static void CopyInto(HotkeyBinding target, HotkeyBinding source, TextBox box)
    {
        target.Ctrl = source.Ctrl;
        target.Alt = source.Alt;
        target.Shift = source.Shift;
        target.Win = source.Win;
        target.Key = source.Key;
        box.Text = target.ToString();
    }

    private void ApplyToSettings()
    {
        _settings.ToggleWindowedFullscreen = _hkFullscreen.Clone();
        _settings.RestoreSelectedWindow = _hkRestore.Clone();
        _settings.ToggleOffScreenMovement = _hkOffScreen.Clone();
        _settings.SplitFiftyFifty = _hkSplit50.Clone();
        _settings.SplitSeventyThirty = _hkSplit70.Clone();
        _settings.EmergencyRestoreAll = _hkEmergency.Clone();
        _settings.OffScreenMovementDefault = _chkOffScreenDefault.Checked;
        _settings.ShowNotifications = _chkNotifications.Checked;
        _settings.CustomSplitRatio = (double)_numCustomSplit.Value / 100.0;
        _settings.Save();
    }
}
