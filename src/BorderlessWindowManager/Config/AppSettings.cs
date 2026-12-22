using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using BorderlessWindowManager.Native;

namespace BorderlessWindowManager.Config;

public sealed class HotkeyBinding
{
    public bool Ctrl { get; set; } = true;
    public bool Alt { get; set; } = true;
    public bool Shift { get; set; }
    public bool Win { get; set; }
    public Keys Key { get; set; } = Keys.None;

    public uint GetModifierFlags()
    {
        uint mods = Win32.MOD_NOREPEAT;
        if (Alt) mods |= Win32.MOD_ALT;
        if (Ctrl) mods |= Win32.MOD_CONTROL;
        if (Shift) mods |= Win32.MOD_SHIFT;
        if (Win) mods |= Win32.MOD_WIN;
        return mods;
    }

    public override string ToString()
    {
        if (Key == Keys.None) return "Unassigned";
        var parts = new List<string>();
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(Key.ToString());
        return string.Join(" + ", parts);
    }

    public HotkeyBinding Clone() => new()
    {
        Ctrl = Ctrl,
        Alt = Alt,
        Shift = Shift,
        Win = Win,
        Key = Key
    };
}

public sealed class AppSettings
{
    public bool OffScreenMovementDefault { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public int BridgePort { get; set; } = 47832;
    public double CustomSplitRatio { get; set; } = 0.70;

    public HotkeyBinding ToggleWindowedFullscreen { get; set; } = new() { Ctrl = true, Alt = true, Key = Keys.F };
    public HotkeyBinding RestoreSelectedWindow { get; set; } = new() { Ctrl = true, Alt = true, Key = Keys.R };
    public HotkeyBinding ToggleOffScreenMovement { get; set; } = new() { Ctrl = true, Alt = true, Key = Keys.M };
    public HotkeyBinding SplitFiftyFifty { get; set; } = new() { Ctrl = true, Alt = true, Key = Keys.S };
    public HotkeyBinding EmergencyRestoreAll { get; set; } = new() { Ctrl = true, Alt = true, Key = Keys.E };
    public HotkeyBinding SplitSeventyThirty { get; set; } = new() { Ctrl = true, Alt = true, Key = Keys.D7 };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BorderlessWindowManager",
        "settings.json");

    public static AppSettings Load() => Load(SettingsPath);

    internal static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // Fallback to defaults if config file is corrupted
        }
        return new AppSettings();
    }

    public void Save() => Save(SettingsPath);

    internal void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }
}
