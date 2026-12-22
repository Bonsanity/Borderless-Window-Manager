using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using BorderlessWindowManager.Native;
using Xunit;

namespace BorderlessWindowManager.Tests;

[CollectionDefinition("DesktopUI", DisableParallelization = true)]
public sealed class DesktopUiCollection
{
}

internal static class TestRuntimeInitializer
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        }
        catch
        {
            // Ignore if test host already initialized WinForms DPI mode
        }
    }
}

internal static class StaTestRunner
{
    public static void Run(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
    }

    public static T Run<T>(Func<T> func)
    {
        T result = default!;
        Run(() => result = func());
        return result;
    }

    public static Task RunAsync(Func<Task> func)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            var syncCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(syncCtx);
            try
            {
                using var done = new ManualResetEventSlim(false);
                var task = func();
                task.ContinueWith(_ => done.Set(), TaskScheduler.Default);
                while (!done.IsSet)
                {
                    Application.DoEvents();
                    done.Wait(15);
                }
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
        return Task.CompletedTask;
    }
}

internal static class BrowserLocator
{
    public static string? FindEdgePath()
    {
        string? envOverride = Environment.GetEnvironmentVariable("BWM_TEST_EDGE_PATH");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(envOverride))
            return envOverride;

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe")
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), "msedge.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public static string FindExtensionDirectory()
    {
        string besideTests = Path.Combine(AppContext.BaseDirectory, "extension");
        if (Directory.Exists(besideTests))
            return besideTests;

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string candidate = Path.Combine(dir.FullName, "extension");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate extension directory from {AppContext.BaseDirectory}");
    }

    public static IntPtr FindWindowByTitleContains(string titleSubstring, string requiredClass)
    {
        IntPtr found = IntPtr.Zero;
        Win32.EnumWindows((hwnd, _) =>
        {
            if (!Win32.IsWindowVisible(hwnd)) return true;
            if (Win32.GetWindowClassName(hwnd) != requiredClass) return true;
            string title = Win32.GetWindowTitle(hwnd);
            if (title.Contains(titleSubstring, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
