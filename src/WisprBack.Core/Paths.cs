namespace WisprBack.Core;

/// <summary>
/// Where Wispr Back keeps its data: %USERPROFILE%\.wispr-back.
/// Not %LOCALAPPDATA%: the Claude desktop app is a packaged (MSIX) app, so hooks it runs see a
/// private, redirected copy of AppData, while the tray app and terminal sessions see the real one.
/// Folders directly under the user profile are not redirected (Claude's own ~/.claude works the same way).
/// </summary>
public static class Paths
{
    public const string PipeName = "wispr-back";

    /// <summary>Held by the tray app while it runs; hooks check it so they never wait on a pipe nobody serves.</summary>
    public const string AppMutexName = "Local\\WisprBack.App";

    public static string Dir { get; } =
        Environment.GetEnvironmentVariable("WISPRBACK_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wispr-back");

    public static string EventsDir => Path.Combine(Dir, "events");
    public static string SettingsFile => Path.Combine(Dir, "settings.json");
    public static string LogFile => Path.Combine(Dir, "log.txt");
    public static string ModelsDir => Path.Combine(Dir, "models");
}
