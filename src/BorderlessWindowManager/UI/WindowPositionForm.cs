using System.Drawing;
using System.Windows.Forms;
using BorderlessWindowManager.Core;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.UI;

public sealed class WindowPositionForm : Form
{
    private readonly WindowManagerService _windowManager;
    private readonly ComboBox _cmbWindows;
    private readonly NumericUpDown _numX;
    private readonly NumericUpDown _numY;
    private readonly NumericUpDown _numW;
    private readonly NumericUpDown _numH;
    private readonly Label _lblInfo;
    private IReadOnlyList<WindowStateSnapshot> _windows = Array.Empty<WindowStateSnapshot>();

    public WindowPositionForm(WindowManagerService windowManager, IntPtr initialHwnd)
    {
        _windowManager = windowManager;

        Text = "Move & Resize Window (Supports Negative X/Y)";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(480, 290);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 4,
            RowCount = 6
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 80));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

        _cmbWindows = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        _cmbWindows.SelectedIndexChanged += (_, _) => LoadSelectedWindowRect();

        root.Controls.Add(new Label { Text = "Window:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        root.Controls.Add(_cmbWindows, 1, 0);
        root.SetColumnSpan(_cmbWindows, 3);

        _numX = CreateCoordInput(-10000, 10000);
        _numY = CreateCoordInput(-10000, 10000);
        _numW = CreateCoordInput(100, 10000);
        _numH = CreateCoordInput(100, 10000);

        root.Controls.Add(new Label { Text = "X:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        root.Controls.Add(_numX, 1, 1);
        root.Controls.Add(new Label { Text = "Y:", AutoSize = true, Anchor = AnchorStyles.Left }, 2, 1);
        root.Controls.Add(_numY, 3, 1);

        root.Controls.Add(new Label { Text = "Width:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        root.Controls.Add(_numW, 1, 2);
        root.Controls.Add(new Label { Text = "Height:", AutoSize = true, Anchor = AnchorStyles.Left }, 2, 2);
        root.Controls.Add(_numH, 3, 2);

        _lblInfo = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        root.Controls.Add(_lblInfo, 0, 3);
        root.SetColumnSpan(_lblInfo, 4);

        var presets = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var btnTopOff = new Button { Text = "Push Top -80px", AutoSize = true };
        var btnRecover = new Button { Text = "Recover On-Screen", AutoSize = true };
        var btnRestoreOrig = new Button { Text = "Restore Original", AutoSize = true };

        btnTopOff.Click += (_, _) =>
        {
            _numY.Value = -80;
            ApplyPosition();
        };
        btnRecover.Click += (_, _) =>
        {
            var hwnd = SelectedHwnd();
            if (hwnd != IntPtr.Zero && _windowManager.RecoverWindowToScreen(hwnd))
                LoadSelectedWindowRect();
        };
        btnRestoreOrig.Click += (_, _) =>
        {
            var hwnd = SelectedHwnd();
            if (hwnd != IntPtr.Zero && _windowManager.RestoreWindow(hwnd))
                LoadSelectedWindowRect();
        };

        presets.Controls.AddRange([btnTopOff, btnRecover, btnRestoreOrig]);
        root.Controls.Add(presets, 0, 4);
        root.SetColumnSpan(presets, 4);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var btnApply = new Button { Text = "Apply", Width = 90 };
        var btnClose = new Button { Text = "Close", Width = 90, DialogResult = DialogResult.Cancel };
        btnApply.Click += (_, _) => ApplyPosition();

        actions.Controls.Add(btnClose);
        actions.Controls.Add(btnApply);
        root.Controls.Add(actions, 0, 5);
        root.SetColumnSpan(actions, 4);

        Controls.Add(root);
        AcceptButton = btnApply;
        CancelButton = btnClose;

        PopulateWindows(initialHwnd);
    }

    private static NumericUpDown CreateCoordInput(int min, int max) =>
        new() { Minimum = min, Maximum = max, Dock = DockStyle.Fill };

    private void PopulateWindows(IntPtr initialHwnd)
    {
        _windows = _windowManager.GetOpenManageableWindows();
        _cmbWindows.Items.Clear();
        int selectIdx = 0;

        for (int i = 0; i < _windows.Count; i++)
        {
            var w = _windows[i];
            string label = $"{w.ProcessName} — {w.Title}";
            if (label.Length > 60) label = label[..57] + "...";
            _cmbWindows.Items.Add(label);
            if (w.Hwnd == initialHwnd) selectIdx = i;
        }

        if (_cmbWindows.Items.Count > 0)
            _cmbWindows.SelectedIndex = selectIdx;
    }

    private IntPtr SelectedHwnd()
    {
        int idx = _cmbWindows.SelectedIndex;
        if (idx < 0 || idx >= _windows.Count) return IntPtr.Zero;
        return _windows[idx].Hwnd;
    }

    private void LoadSelectedWindowRect()
    {
        IntPtr hwnd = SelectedHwnd();
        if (hwnd == IntPtr.Zero || !Win32.GetWindowRect(hwnd, out var rect))
            return;

        _numX.Value = Math.Clamp(rect.Left, _numX.Minimum, _numX.Maximum);
        _numY.Value = Math.Clamp(rect.Top, _numY.Minimum, _numY.Maximum);
        _numW.Value = Math.Clamp(rect.Width, _numW.Minimum, _numW.Maximum);
        _numH.Value = Math.Clamp(rect.Height, _numH.Minimum, _numH.Maximum);

        uint dpi = Win32.GetDpiForWindow(hwnd);
        var mon = Win32.GetMonitorInfoForWindow(hwnd);
        _lblInfo.Text = $"DPI: {dpi} ({Math.Round(dpi / 96.0 * 100)}%)  |  Monitor WorkArea: {mon.rcWork}";
    }

    private void ApplyPosition()
    {
        IntPtr hwnd = SelectedHwnd();
        if (hwnd == IntPtr.Zero) return;

        _windowManager.MoveAndResizeRaw(hwnd, (int)_numX.Value, (int)_numY.Value, (int)_numW.Value, (int)_numH.Value);
        LoadSelectedWindowRect();
    }
}
