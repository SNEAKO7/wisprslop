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
    /// <summary>Modifiers that must be held together to dictate. Default: Ctrl + Space.</summary>
    public bool HotkeyCtrl { get; set; } = true;
    public bool HotkeyWin { get; set; }
    public bool HotkeyAlt { get; set; }
    public bool HotkeyShift { get; set; }

    /// <summary>Key held with the modifiers ("Space"), or "" for a modifiers-only combo such as Ctrl + Win.</summary>
    public string HotkeyKey { get; set; } = "Space";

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

    /// <summary>
    /// Select text you typed and tap Ctrl + Alt: the local model rewrites it as a clear prompt, under the glass.
    /// Off: Ctrl + Alt does nothing.
    /// </summary>
    public bool RewriteSelection { get; set; } = true;

    /// <summary>
    /// Hold Ctrl + Alt and talk: the local model writes what you asked for (a reply, an email, a message) and types it
    /// into the box you are in. Never presses Send. Off: holding Ctrl + Alt does nothing.
    /// </summary>
    public bool WriteForMe { get; set; } = true;

    /// <summary>
    /// Hold Ctrl + Alt and talk ("write for me"): may the local model read the text in the window in front, to use names
    /// and what was said? "always" (the default, Ash's choice: no question), "ask" (each new app asks once) or "never".
    /// Nothing leaves the PC either way.
    /// </summary>
    public string ReadWindow { get; set; } = "always";

    /// <summary>Apps you said yes to (by their name, like "Slack"); delete one here to be asked again.</summary>
    public List<string> ReadWindowApps { get; set; } = [];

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
            {
                var json = File.ReadAllText(FilePath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();

                // Files saved before HotkeyKey existed hold the old Ctrl + Win default: move them to Ctrl + Space once.
                if (!json.Contains("\"HotkeyKey\"", StringComparison.OrdinalIgnoreCase))
                {
                    var defaults = new AppSettings();
                    settings.HotkeyCtrl = defaults.HotkeyCtrl;
                    settings.HotkeyWin = defaults.HotkeyWin;
                    settings.HotkeyAlt = defaults.HotkeyAlt;
                    settings.HotkeyShift = defaults.HotkeyShift;
                    settings.HotkeyKey = defaults.HotkeyKey;
                    settings.Save();
                }
                return settings;
            }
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

    /// <summary>Human-readable form of the current hotkey, e.g. "Ctrl + Space".</summary>
    public string HotkeyLabel()
    {
        var parts = new List<string>(4);
        if (HotkeyCtrl) parts.Add("Ctrl");
        if (HotkeyWin) parts.Add("Win");
        if (HotkeyAlt) parts.Add("Alt");
        if (HotkeyShift) parts.Add("Shift");
        if (!string.IsNullOrEmpty(HotkeyKey)) parts.Add(HotkeyKey);
        return parts.Count == 0 ? "(unset)" : string.Join(" + ", parts);
    }
}
