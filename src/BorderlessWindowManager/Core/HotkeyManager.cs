using System.Windows.Forms;
using BorderlessWindowManager.Config;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Core;

public enum HotkeyAction
{
    ToggleWindowedFullscreen = 1,
    RestoreSelectedWindow = 2,
    ToggleOffScreenMovement = 3,
    SplitFiftyFifty = 4,
    EmergencyRestoreAll = 5,
    SplitSeventyThirty = 6
}

public sealed class HotkeyManager : NativeWindow, IDisposable
{
    private readonly Dictionary<int, HotkeyAction> _registeredIds = new();
    public event Action<HotkeyAction>? HotkeyPressed;

    public HotkeyManager()
    {
        CreateHandle(new CreateParams());
    }

    public List<string> ApplySettings(AppSettings settings)
    {
        UnregisterAll();
        var failures = new List<string>();

        TryRegister(HotkeyAction.ToggleWindowedFullscreen, settings.ToggleWindowedFullscreen, "Toggle Windowed Fullscreen", failures);
        TryRegister(HotkeyAction.RestoreSelectedWindow, settings.RestoreSelectedWindow, "Restore Selected Window", failures);
        TryRegister(HotkeyAction.ToggleOffScreenMovement, settings.ToggleOffScreenMovement, "Toggle Off-Screen Movement", failures);
        TryRegister(HotkeyAction.SplitFiftyFifty, settings.SplitFiftyFifty, "50/50 Split Screen", failures);
        TryRegister(HotkeyAction.EmergencyRestoreAll, settings.EmergencyRestoreAll, "Emergency Restore All", failures);
        TryRegister(HotkeyAction.SplitSeventyThirty, settings.SplitSeventyThirty, "70/30 Split Screen", failures);

        return failures;
    }

    private void TryRegister(HotkeyAction action, HotkeyBinding? binding, string label, List<string> failures)
    {
        if (binding == null || binding.Key == Keys.None)
            return;

        int id = (int)action;
        uint mods = binding.GetModifierFlags();
        uint vk = (uint)binding.Key;

        if (Win32.RegisterHotKey(Handle, id, mods, vk))
        {
            _registeredIds[id] = action;
        }
        else
        {
            failures.Add($"{label} ({binding})");
        }
    }

    public void UnregisterAll()
    {
        foreach (int id in _registeredIds.Keys.ToArray())
        {
            Win32.UnregisterHotKey(Handle, id);
        }
        _registeredIds.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (_registeredIds.TryGetValue(id, out var action))
            {
                HotkeyPressed?.Invoke(action);
            }
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        UnregisterAll();
        DestroyHandle();
    }
}
