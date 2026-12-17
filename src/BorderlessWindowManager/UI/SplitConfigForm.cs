using System.Drawing;
using System.Windows.Forms;
using BorderlessWindowManager.Core;

namespace BorderlessWindowManager.UI;

public sealed class SplitConfigForm : Form
{
    private readonly WindowCoordinator _coordinator;
    private readonly ComboBox _cmbLeft;
    private readonly ComboBox _cmbRight;
    private readonly NumericUpDown _numRatio;
    private readonly CheckBox _chkVertical;
    private readonly CheckBox _chkLeftFullscreen;
    private IReadOnlyList<WindowStateSnapshot> _windows = Array.Empty<WindowStateSnapshot>();

    public SplitConfigForm(WindowCoordinator coordinator, double defaultRatio)
    {
        _coordinator = coordinator;

        Text = "Split Screen Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(490, 270);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 2,
            RowCount = 6
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64));

        _cmbLeft = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        _cmbRight = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        _numRatio = new NumericUpDown
        {
            Minimum = 20,
            Maximum = 80,
            Value = (decimal)Math.Clamp(Math.Round(defaultRatio * 100), 20, 80),
            Width = 90
        };
        _chkVertical = new CheckBox { Text = "Stack vertically (Top / Bottom) instead of Left / Right", AutoSize = true };
        _chkLeftFullscreen = new CheckBox { Text = "Apply borderless windowed fullscreen to Left/Top window", AutoSize = true, Checked = true };

        root.Controls.Add(new Label { Text = "Left / Top Window:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        root.Controls.Add(_cmbLeft, 1, 0);

        root.Controls.Add(new Label { Text = "Right / Bottom Window:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        root.Controls.Add(_cmbRight, 1, 1);

        var ratioPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var btn50 = new Button { Text = "50/50", Width = 60 };
        var btn70 = new Button { Text = "70/30", Width = 60 };
        var btn30 = new Button { Text = "30/70", Width = 60 };
        btn50.Click += (_, _) => _numRatio.Value = 50;
        btn70.Click += (_, _) => _numRatio.Value = 70;
        btn30.Click += (_, _) => _numRatio.Value = 30;
        ratioPanel.Controls.AddRange([_numRatio, btn50, btn70, btn30]);

        root.Controls.Add(new Label { Text = "Primary Split (%):", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 2);
        root.Controls.Add(ratioPanel, 1, 2);

        root.Controls.Add(_chkVertical, 0, 3);
        root.SetColumnSpan(_chkVertical, 2);

        root.Controls.Add(_chkLeftFullscreen, 0, 4);
        root.SetColumnSpan(_chkLeftFullscreen, 2);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var btnApply = new Button { Text = "Arrange Split", Width = 110 };
        var btnCancel = new Button { Text = "Close", Width = 85, DialogResult = DialogResult.Cancel };
        btnApply.Click += async (_, _) => await ApplySplitAsync();

        actions.Controls.Add(btnCancel);
        actions.Controls.Add(btnApply);
        root.Controls.Add(actions, 0, 5);
        root.SetColumnSpan(actions, 2);

        Controls.Add(root);
        AcceptButton = btnApply;
        CancelButton = btnCancel;

        PopulateWindows();
    }

    private void PopulateWindows()
    {
        _windows = _coordinator.WindowManager.GetOpenManageableWindows();
        _cmbLeft.Items.Clear();
        _cmbRight.Items.Clear();

        foreach (var w in _windows)
        {
            string label = $"{w.ProcessName} — {w.Title}";
            if (label.Length > 55) label = label[..52] + "...";
            _cmbLeft.Items.Add(label);
            _cmbRight.Items.Add(label);
        }

        if (_windows.Count > 0) _cmbLeft.SelectedIndex = 0;
        if (_windows.Count > 1) _cmbRight.SelectedIndex = 1;
    }

    private async Task ApplySplitAsync()
    {
        if (_cmbLeft.SelectedIndex < 0 || _cmbLeft.SelectedIndex >= _windows.Count)
            return;

        IntPtr leftHwnd = _windows[_cmbLeft.SelectedIndex].Hwnd;
        IntPtr rightHwnd = _cmbRight.SelectedIndex >= 0 && _cmbRight.SelectedIndex < _windows.Count
            ? _windows[_cmbRight.SelectedIndex].Hwnd
            : IntPtr.Zero;

        double ratio = (double)_numRatio.Value / 100.0;

        if (_chkLeftFullscreen.Checked && !_coordinator.WindowManager.IsWindowModified(leftHwnd))
        {
            await _coordinator.ToggleWindowedFullscreenAsync(leftHwnd);
        }

        _coordinator.SplitService.ArrangeSplit(leftHwnd, rightHwnd, ratio, _chkVertical.Checked);
        Close();
    }
}
