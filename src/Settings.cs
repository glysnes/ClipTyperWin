using System.Text.Json;
using Microsoft.Win32;

namespace ClipTyper;

/// Innstillinger i %APPDATA%\ClipTyper\settings.json. Bare valg – aldri innhold fra utklippstavlen.
sealed class Settings
{
    public Target Target { get; set; } = Target.Norwegian;
    public int DelayMs { get; set; } = 12;
    public int CountdownSeconds { get; set; } = 2;
    public bool AltGrAsCtrlAlt { get; set; }
    public bool ClearAfter { get; set; }
    public bool PersistHistory { get; set; } = true;   // historikken huskes etter omstart (kryptert)
    public bool AutostartInitialized { get; set; }

    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipTyper");
    static string FilePath => Path.Combine(Folder, "settings.json");
    static readonly JsonSerializerOptions json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), json) ?? new();
        }
        catch { /* ødelagt fil: start med standardvalg */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, json));
        }
        catch { /* ikke kritisk – valgene gjelder resten av økten uansett */ }
    }
}

/// Start ved innlogging: en oppføring under HKCU\...\Run som peker på exe-filen
static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "ClipTyper";

    static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) is string s && s == Command;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(Name, Command);
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }
}
