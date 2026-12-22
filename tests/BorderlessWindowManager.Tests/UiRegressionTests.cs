using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.UI;

namespace BorderlessWindowManager.Tests;

internal static class UiRegressionTests
{
    public static void TestSettingsFormEscClearsHotkeyAndSupportsWinModifier()
    {
        bool winPressed = false;
        var settings = new AppSettings();

        // 1. Pressing Esc while a hotkey TextBox has focus must clear the binding and NOT cancel the form
        using (var form = new SettingsForm(settings, () => winPressed))
        {
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-10000, -10000);
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();

            var tb = FindControls<TextBox>(form).First();
            tb.Focus();
            Application.DoEvents();

            if (form.ActiveControl != tb)
                throw new Exception("Hotkey TextBox failed to receive focus.");

            const int WM_KEYDOWN = 0x0100;
            var escMsg = Message.Create(tb.Handle, WM_KEYDOWN, (IntPtr)Keys.Escape, IntPtr.Zero);
            bool handled = tb.PreProcessMessage(ref escMsg);
            Application.DoEvents();

            if (!handled)
                throw new Exception("Escape key message was not handled when hotkey TextBox was focused.");
            if (form.IsDisposed || !form.Visible || form.DialogResult != DialogResult.None)
                throw new Exception($"Escape on focused hotkey TextBox canceled/closed the dialog (DialogResult={form.DialogResult}, Visible={form.Visible}, IsDisposed={form.IsDisposed}).");
            if (tb.Text != "Unassigned")
                throw new Exception($"Expected hotkey TextBox to clear to 'Unassigned', got '{tb.Text}'.");

            // 2. Holding Win key while pressing F must capture Win modifier instead of forcing Win=false
            winPressed = true;
            var onKeyDown = typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
            onKeyDown.Invoke(tb, [new KeyEventArgs(Keys.Control | Keys.F)]);
            if (tb.Text != "Ctrl + Win + F")
                throw new Exception($"Expected 'Ctrl + Win + F' when Win modifier is held, got '{tb.Text}'.");

            // Releasing Win key must clear Win modifier on subsequent key press
            winPressed = false;
            onKeyDown.Invoke(tb, [new KeyEventArgs(Keys.Alt | Keys.G)]);
            if (tb.Text != "Alt + G")
                throw new Exception($"Expected 'Alt + G' when Win modifier is released, got '{tb.Text}'.");

            form.Close();
        }

        // 3. Pressing Esc when a non-hotkey control has focus must still cancel the dialog
        using (var form2 = new SettingsForm(settings, () => false))
        {
            form2.StartPosition = FormStartPosition.Manual;
            form2.Location = new Point(-10000, -10000);
            form2.ShowInTaskbar = false;
            form2.Show();
            Application.DoEvents();

            var chk = FindControls<CheckBox>(form2).First();
            chk.Focus();
            Application.DoEvents();

            const int WM_KEYDOWN = 0x0100;
            var escMsg = Message.Create(chk.Handle, WM_KEYDOWN, (IntPtr)Keys.Escape, IntPtr.Zero);
            chk.PreProcessMessage(ref escMsg);
            Application.DoEvents();

            if (form2.DialogResult != DialogResult.Cancel)
                throw new Exception($"Expected Escape on non-hotkey control to cancel dialog, got DialogResult={form2.DialogResult}.");
        }
    }

    private static IEnumerable<T> FindControls<T>(Control root) where T : Control
    {
        foreach (Control c in root.Controls)
        {
            if (c is T match)
                yield return match;
            foreach (var child in FindControls<T>(c))
                yield return child;
        }
    }
}
