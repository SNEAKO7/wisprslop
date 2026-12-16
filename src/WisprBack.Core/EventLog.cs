namespace WisprBack.Core;

/// <summary>
/// Every hook event, one JSON line each, in ~/.wispr-back/events/YYYY-MM-DD.jsonl (local date).
/// Written by the short-lived hook processes, read by catch-up and the tray app. Kept 14 days.
/// </summary>
public static class EventLog
{
    private const string MutexName = "Local\\WisprBack.EventLog";
    private const int KeepDays = 14;

    public static string FileFor(DateTime localDate) => Path.Combine(Paths.EventsDir, $"{localDate:yyyy-MM-dd}.jsonl");

    public static void Append(HookEvent e)
    {
        var line = e.ToLogLine() + "\n";
        Directory.CreateDirectory(Paths.EventsDir);
        var file = FileFor(e.Ts.LocalDateTime.Date);
        var isNew = !File.Exists(file);

        // Several hook processes can fire at once (parallel subagents); serialize the appends.
        using var mutex = new Mutex(false, MutexName);
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(TimeSpan.FromMilliseconds(800)); }
            catch (AbandonedMutexException) { owned = true; }
            File.AppendAllText(file, line);
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }

        if (isNew) Prune();
    }

    public static IEnumerable<HookEvent> ReadSince(DateTimeOffset since)
    {
        if (!Directory.Exists(Paths.EventsDir)) yield break;
        var today = DateTime.Now.Date;
        for (var day = since.LocalDateTime.Date; day <= today; day = day.AddDays(1))
        {
            var file = FileFor(day);
            if (!File.Exists(file)) continue;
            string[] lines;
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                lines = sr.ReadToEnd().Split('\n');
            }
            catch (IOException) { continue; }

            foreach (var line in lines)
            {
                if (line.Length < 2) continue;
                var e = HookEvent.FromLogLine(line);
                if (e is not null && e.Ts >= since) yield return e;
            }
        }
    }

    private static void Prune()
    {
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-KeepDays);
            foreach (var f in Directory.EnumerateFiles(Paths.EventsDir, "*.jsonl"))
                if (DateTime.TryParse(Path.GetFileNameWithoutExtension(f), out var d) && d < cutoff) File.Delete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
