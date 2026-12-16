namespace WisprBack.Core;

/// <summary>
/// The short name Wispr Back says for a session: its title when Claude gives one (first six words),
/// otherwise the git repository's name, otherwise the folder name.
/// </summary>
public static class SessionLabel
{
    public static string For(string cwd, string title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            var words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(' ', words.Take(6));
        }

        var repo = RepoName(cwd);
        if (repo.Length > 0) return repo;

        try
        {
            var name = Path.GetFileName(cwd.TrimEnd('\\', '/'));
            return name.Length > 0 ? name : "Claude";
        }
        catch (ArgumentException)
        {
            return "Claude";
        }
    }

    /// <summary>Repository name from the origin remote in .git/config, or the repository folder's name.</summary>
    public static string RepoName(string cwd)
    {
        try
        {
            var dir = new DirectoryInfo(cwd);
            for (var depth = 0; dir is not null && depth < 12; depth++, dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                string? gitDir = null;
                if (Directory.Exists(dotGit)) gitDir = dotGit;
                else if (File.Exists(dotGit)) gitDir = ResolveGitFile(dotGit, dir.FullName);
                if (gitDir is null) continue;

                var config = Path.Combine(CommonDir(gitDir), "config");
                var remote = File.Exists(config) ? OriginName(File.ReadAllLines(config)) : "";
                return remote.Length > 0 ? remote : dir.Name;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unreadable folders just fall back to the folder name.
        }
        return "";
    }

    // A worktree or submodule has a .git file: "gitdir: <path>".
    private static string? ResolveGitFile(string file, string baseDir)
    {
        var line = File.ReadLines(file).FirstOrDefault() ?? "";
        if (!line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) return null;
        var path = line[7..].Trim();
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));
    }

    // Worktrees keep config in the main repository's .git, named by the "commondir" file.
    private static string CommonDir(string gitDir)
    {
        var common = Path.Combine(gitDir, "commondir");
        if (!File.Exists(common)) return gitDir;
        var rel = File.ReadAllText(common).Trim();
        return Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(gitDir, rel));
    }

    internal static string OriginName(IEnumerable<string> configLines)
    {
        var inOrigin = false;
        foreach (var raw in configLines)
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { inOrigin = line.Replace(" ", "").Equals("[remote\"origin\"]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inOrigin || !line.StartsWith("url", StringComparison.OrdinalIgnoreCase)) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            var url = line[(eq + 1)..].Trim().TrimEnd('/');
            var name = url[(url.LastIndexOfAny(['/', ':', '\\']) + 1)..];
            return name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }
        return "";
    }
}
