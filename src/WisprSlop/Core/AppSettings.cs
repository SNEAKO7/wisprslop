using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WisprSlop.Core;

public enum InsertMode
{
    /// <summary>Clipboard + Ctrl+V. Fast, works nearly everywhere including terminals.</summary>
    Paste,

    /// <summary>Synthetic Unicode keystrokes. Slower, for apps that block pasting.</summary>
    Type
}

public sealed class AppSettings
{
    /// <summary>Modifiers that must be held together to dictate. Default matches Wispr Flow's Ctrl+Win.</summary>
    public bool HotkeyCtrl { get; set; } = true;
    public bool HotkeyWin { get; set; } = true;
    public bool HotkeyAlt { get; set; }
    public bool HotkeyShift { get; set; }

    /// <summary>Whisper language code, or "auto" to detect.</summary>
    public string Language { get; set; } = "en";

    public string Model { get; set; } = "large-v3-turbo-q8_0";

    /// <summary>
    /// Names and jargon to bias recognition toward (Wispr Flow calls this the dictionary).
    /// Fed to Whisper as its initial prompt, so it costs nothing at runtime.
    /// </summary>
    public List<string> Vocabulary { get; set; } = ["Claude", "PowerShell", "GitHub", "Wispr Slop"];

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public InsertMode InsertMode { get; set; } = InsertMode.Paste;

    /// <summary>Strip "um"/"uh" and tidy spacing. Purely local string work, no model involved.</summary>
    public bool TidyText { get; set; } = true;

    /// <summary>Prefer the GPU build of whisper.cpp when the driver supports it.</summary>
    public bool UseGpu { get; set; } = true;

    /// <summary>Add a trailing space so consecutive dictations do not run together.</summary>
    public bool AppendSpace { get; set; } = true;

    /// <summary>Show the thin idle bar at the bottom of the screen (Wispr Flow's "Flow bar").</summary>
    public bool ShowIdleBar { get; set; } = true;

    /// <summary>Milliseconds to keep dictated text on the clipboard before restoring the old contents.</summary>
    public int ClipboardRestoreDelayMs { get; set; } = 3000;

    public static string Dir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WisprSlop");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts) ?? new AppSettings();
        }
        catch
        {
            // A corrupt settings file must never stop the app starting.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch
        {
            // Saving is best-effort; losing a preference is better than crashing.
        }
    }

    /// <summary>Human-readable form of the current hotkey, e.g. "Ctrl + Win".</summary>
    public string HotkeyLabel()
    {
        var parts = new List<string>(4);
        if (HotkeyCtrl) parts.Add("Ctrl");
        if (HotkeyWin) parts.Add("Win");
        if (HotkeyAlt) parts.Add("Alt");
        if (HotkeyShift) parts.Add("Shift");
        return parts.Count == 0 ? "(unset)" : string.Join(" + ", parts);
    }
}
