using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using BorderlessWindowManager.Core;

namespace BorderlessWindowManager.UI;

public sealed class ExtensionSetupForm : Form
{
    private readonly BrowserBridgeServer _bridge;
    private readonly Label _lblStatus;
    private readonly System.Windows.Forms.Timer _statusTimer;

    public ExtensionSetupForm(BrowserBridgeServer bridge, string extensionFolderPath)
    {
        _bridge = bridge;

        Text = "Companion Browser Extension Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(540, 320);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14),
            ColumnCount = 1,
            RowCount = 5
        };

        _lblStatus = new Label { AutoSize = true, Font = new Font(Font, FontStyle.Bold) };
        UpdateStatusLabel();

        var txtInstructions = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical,
            Text =
                "Why load the lightweight Companion Extension?\r\n" +
                "• Keeps YouTube playback, 4K quality, audio, and player controls intact.\r\n" +
                "• Expands ONLY the YouTube video player to fill 100% of the browser viewport (removing YouTube's search header, sidebar, and comments) without triggering OS fullscreen.\r\n\r\n" +
                "One-Time Setup (Edge or Chrome — takes 10 seconds, never modifies browser files):\r\n" +
                "1. Open edge://extensions (or chrome://extensions).\r\n" +
                "2. Turn ON 'Developer mode'.\r\n" +
                "3. Click 'Load unpacked' and select the folder below:\r\n" +
                extensionFolderPath
        };

        var txtPath = new TextBox
        {
            ReadOnly = true,
            Dock = DockStyle.Fill,
            Text = extensionFolderPath
        };

        var btnBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var btnCopyPath = new Button { Text = "Copy Extension Path", AutoSize = true };
        var btnOpenFolder = new Button { Text = "Open Extension Folder", AutoSize = true };
        var btnLaunchEdgeExt = new Button { Text = "Copy 'edge://extensions'", AutoSize = true };
        var btnClose = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };

        btnCopyPath.Click += (_, _) =>
        {
            Clipboard.SetText(extensionFolderPath);
            MessageBox.Show(this, "Extension folder path copied to clipboard.", "Copied", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        btnOpenFolder.Click += (_, _) =>
        {
            if (Directory.Exists(extensionFolderPath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{extensionFolderPath}\"") { UseShellExecute = true });
        };
        btnLaunchEdgeExt.Click += (_, _) =>
        {
            Clipboard.SetText("edge://extensions");
            MessageBox.Show(this, "'edge://extensions' copied! Paste it in Microsoft Edge's address bar.", "Copied", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };

        btnBar.Controls.AddRange([btnCopyPath, btnOpenFolder, btnLaunchEdgeExt, btnClose]);

        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        layout.Controls.Add(_lblStatus, 0, 0);
        layout.Controls.Add(txtInstructions, 0, 1);
        layout.Controls.Add(txtPath, 0, 2);
        layout.Controls.Add(btnBar, 0, 3);

        Controls.Add(layout);
        CancelButton = btnClose;

        _statusTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _statusTimer.Tick += (_, _) => UpdateStatusLabel();
        _statusTimer.Start();
    }

    private void UpdateStatusLabel()
    {
        int count = _bridge.ConnectedClientCount;
        if (count > 0)
        {
            _lblStatus.Text = $"Bridge Status: CONNECTED ({count} browser instance{(count == 1 ? "" : "s")} active on ws://127.0.0.1:{_bridge.Port})";
            _lblStatus.ForeColor = Color.DarkGreen;
        }
        else
        {
            _lblStatus.Text = $"Bridge Status: Waiting for browser extension on ws://127.0.0.1:{_bridge.Port}";
            _lblStatus.ForeColor = Color.DarkGoldenrod;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _statusTimer.Dispose();
        base.Dispose(disposing);
    }
}
