using System.Diagnostics;
using System.IO;
using System.Security;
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
    public const int DefaultBridgePort = 47832;
    private const double DefaultSplitRatio = 0.70;

    private int _bridgePort = DefaultBridgePort;
    private double _customSplitRatio = DefaultSplitRatio;
    private HotkeyBinding _toggleWindowedFullscreen = DefaultBinding(Keys.F);
    private HotkeyBinding _restoreSelectedWindow = DefaultBinding(Keys.R);
    private HotkeyBinding _toggleOffScreenMovement = DefaultBinding(Keys.M);
    private HotkeyBinding _splitFiftyFifty = DefaultBinding(Keys.S);
    private HotkeyBinding _emergencyRestoreAll = DefaultBinding(Keys.E);
    private HotkeyBinding _splitSeventyThirty = DefaultBinding(Keys.D7);

    public bool OffScreenMovementDefault { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;

    /// <summary>
    /// Loopback WebSocket port for the companion browser extension (valid range 1-65535, default 47832).
    /// Note: the companion extension connects to 47832 by default unless its configuration is updated to match.
    /// </summary>
    public int BridgePort
    {
        get => _bridgePort;
        set => _bridgePort = value is >= 1 and <= 65535 ? value : DefaultBridgePort;
    }

    public double CustomSplitRatio
    {
        get => _customSplitRatio;
        set => _customSplitRatio = double.IsNaN(value) || double.IsInfinity(value)
            ? DefaultSplitRatio
            : Math.Clamp(value, 0.20, 0.80);
    }

    public HotkeyBinding ToggleWindowedFullscreen
    {
        get => _toggleWindowedFullscreen;
        set => _toggleWindowedFullscreen = value ?? DefaultBinding(Keys.F);
    }

    public HotkeyBinding RestoreSelectedWindow
    {
        get => _restoreSelectedWindow;
        set => _restoreSelectedWindow = value ?? DefaultBinding(Keys.R);
    }

    public HotkeyBinding ToggleOffScreenMovement
    {
        get => _toggleOffScreenMovement;
        set => _toggleOffScreenMovement = value ?? DefaultBinding(Keys.M);
    }

    public HotkeyBinding SplitFiftyFifty
    {
        get => _splitFiftyFifty;
        set => _splitFiftyFifty = value ?? DefaultBinding(Keys.S);
    }

    public HotkeyBinding EmergencyRestoreAll
    {
        get => _emergencyRestoreAll;
        set => _emergencyRestoreAll = value ?? DefaultBinding(Keys.E);
    }

    public HotkeyBinding SplitSeventyThirty
    {
        get => _splitSeventyThirty;
        set => _splitSeventyThirty = value ?? DefaultBinding(Keys.D7);
    }

    private static HotkeyBinding DefaultBinding(Keys key) => new() { Ctrl = true, Alt = true, Key = key };

    private void Normalize()
    {
        BridgePort = _bridgePort;
        CustomSplitRatio = _customSplitRatio;
        ToggleWindowedFullscreen = _toggleWindowedFullscreen;
        RestoreSelectedWindow = _restoreSelectedWindow;
        ToggleOffScreenMovement = _toggleOffScreenMovement;
        SplitFiftyFifty = _splitFiftyFifty;
        EmergencyRestoreAll = _emergencyRestoreAll;
        SplitSeventyThirty = _splitSeventyThirty;
    }

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BorderlessWindowManager",
        "settings.json");

    public static AppSettings Load() => LoadFrom(SettingsPath);

    internal static AppSettings LoadFrom(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or SecurityException)
        {
            Debug.WriteLine($"Failed to load settings from '{path}': {ex.Message}");
        }
        return new AppSettings();
    }

    public bool Save() => SaveTo(SettingsPath);

    internal bool SaveTo(string path)
    {
        try
        {
            Normalize();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            Debug.WriteLine($"Failed to save settings to '{path}': {ex.Message}");
            return false;
        }
    }
}
