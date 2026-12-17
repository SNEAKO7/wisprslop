using System.Text.Json;
using System.Text.Json.Serialization;

namespace WisprBack.Core;

/// <summary>User settings, stored as ~/.wispr-back/settings.json. Missing keys keep their defaults.</summary>
public sealed class Settings
{
    /// <summary>Say nothing at all (events are still logged for catch-up).</summary>
    public bool Muted { get; set; }

    /// <summary>Supertonic voice 0-9: 0-4 female, 5-9 male. 4 (the tray's "Female 5") is a calm, low female voice.</summary>
    public int Voice { get; set; } = 4;

    public float Speed { get; set; } = 1.05f;
    public float Volume { get; set; } = 1.0f;

    /// <summary>CPU threads for speech synthesis. 2 measured fastest on this PC.</summary>
    public int Threads { get; set; } = 2;

    /// <summary>Supertonic denoising steps: more is smoother and slower (10 starts speaking about 0.5 s later than 5).</summary>
    public int Steps { get; set; } = 10;

    /// <summary>Longest reply read in full; longer ones stop at a sentence and say the rest is on screen.</summary>
    public int MaxWords { get; set; } = 500;

    /// <summary>Read the replies of the session you last wrote to (as set by <see cref="ReplyMode"/>).</summary>
    public bool ReadActiveReplies { get; set; } = true;

    /// <summary>
    /// "summary" (default): say a short reply whole, a long one as Claude's own recap or its opening sentences;
    /// the full text is one shortcut away (<see cref="HotkeyDetails"/>). "full": read the whole reply.
    /// </summary>
    public string ReplyMode { get; set; } = "summary";

    /// <summary>Replies up to this many spoken words are said whole in summary mode; the opening used for longer ones is capped here.</summary>
    public int SummaryMaxWords { get; set; } = 45;

    /// <summary>Rewrite spoken summaries into casual speech with a small local AI model (needs its download and a GPU).</summary>
    public bool NaturalSpeech { get; set; } = true;

    /// <summary>Ctrl + Win types the local AI model's developer-ready rewrite of what you dictate, so it costs no Claude tokens.</summary>
    public bool TranslatePrompts { get; set; } = true;

    /// <summary>Ctrl + Shift + Space: say a command and the local AI model does it on the PC (open, click, type, read the screen...).</summary>
    public bool VoiceControl { get; set; } = true;

    /// <summary>One line when another session finishes.</summary>
    public bool AnnounceOtherSessions { get; set; } = true;

    /// <summary>Permission prompts, questions and other "needs you" notifications.</summary>
    public bool AnnounceNeedsYou { get; set; } = true;

    /// <summary>One line for turns started by automation (task notifications, scheduled runs).</summary>
    public bool AnnounceAutomatedTurns { get; set; } = true;

    public bool AnnounceSubagents { get; set; }

    /// <summary>Hold speech while any other app uses a microphone; stop at once when one opens.</summary>
    public bool HoldWhileMicInUse { get; set; } = true;

    /// <summary>Process names (without .exe) whose microphone use is ignored.</summary>
    public List<string> IgnoreMicApps { get; set; } = [];

    /// <summary>When you write Hindi or Hinglish, ask Claude to answer in the same language.</summary>
    public bool MirrorLanguage { get; set; } = true;

    public int UnloadAfterMinutes { get; set; } = 5;
    public bool ShowCapsule { get; set; } = true;

    public string HotkeyStop { get; set; } = "Ctrl+Alt+Escape";
    public string HotkeyRepeat { get; set; } = "Ctrl+Alt+R";
    public string HotkeyStatus { get; set; } = "Ctrl+Alt+J";
    public string HotkeyMute { get; set; } = "Ctrl+Alt+M";
    public string HotkeyReadSelection { get; set; } = "Ctrl+Alt+S";
    public string HotkeyDetails { get; set; } = "Ctrl+Alt+D";

    public static Settings Load()
    {
        try
        {
            if (File.Exists(Paths.SettingsFile))
                return JsonSerializer.Deserialize(File.ReadAllText(Paths.SettingsFile), SettingsJson.Default.Settings) ?? new Settings();
        }
        catch (Exception ex)
        {
            Log.Error("Settings unreadable, using defaults", ex);
        }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Paths.Dir);
            File.WriteAllText(Paths.SettingsFile, JsonSerializer.Serialize(this, SettingsJson.Default.Settings));
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings", ex);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)]
[JsonSerializable(typeof(Settings))]
internal sealed partial class SettingsJson : JsonSerializerContext;
