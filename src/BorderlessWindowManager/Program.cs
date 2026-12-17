using System.Windows.Forms;
using BorderlessWindowManager.UI;

namespace BorderlessWindowManager;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(true, "BorderlessWindowManager_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "Borderless Window Manager is already running in the system tray.",
                "Borderless Window Manager",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        using var context = new TrayApplicationContext();
        Application.Run(context);
    }
}
