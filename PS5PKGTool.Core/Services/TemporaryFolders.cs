namespace PS5PKGTool.Core.Services;

/// <summary>
/// Remembers the temporary folders a build creates, so folders left behind by a crash or a killed
/// process can be removed at the next start. Only folders recorded here are ever deleted, and only
/// while they still carry one of the names this app gives its temporary folders. Without a
/// <see cref="JournalPath"/> nothing is recorded.
/// </summary>
public static class TemporaryFolders
{
    private static readonly string[] Prefixes = [".ps5pkgtool-", "PS5PKGTool-image-"];
    private static readonly object Gate = new();

    /// <summary>The file that lists the live folders, one "process id, tab, path" entry per line.</summary>
    public static string? JournalPath { get; set; }

    /// <summary>Records a folder. Call this before creating it.</summary>
    public static void Register(string path) =>
        Update(lines => lines.Add($"{Environment.ProcessId}\t{Path.GetFullPath(path)}"));

    /// <summary>Deletes a recorded folder. It stays recorded when it could not be removed completely.</summary>
    public static bool Delete(string path)
    {
        string full = Path.GetFullPath(path);
        if (!TryDelete(full)) return false;
        Update(lines => lines.RemoveAll(line => PathOf(line) == full));
        return true;
    }

    /// <summary>Removes folders recorded by processes that are gone. Returns the folders removed.</summary>
    public static IReadOnlyList<string> RemoveLeftovers()
    {
        var removed = new List<string>();
        Update(lines => lines.RemoveAll(line =>
        {
            string path = PathOf(line);
            if (!IsOurs(path)) return true;
            if (IsOwnerRunning(line)) return false;
            if (!Directory.Exists(path)) return IsParentReachable(path);
            if (!TryDelete(path)) return false;
            removed.Add(path);
            return true;
        }));
        return removed;
    }

    private static bool IsOurs(string path) =>
        Path.IsPathRooted(path) &&
        Prefixes.Any(prefix => Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal));

    // A missing parent usually means an unplugged drive: keep the entry for the next start.
    private static bool IsParentReachable(string path) => Directory.Exists(Path.GetDirectoryName(path));

    private static string PathOf(string line) => line[(line.IndexOf('\t') + 1)..];

    private static bool IsOwnerRunning(string line)
    {
        int tab = line.IndexOf('\t');
        if (tab <= 0 || !int.TryParse(line.AsSpan(0, tab), out int id)) return false;
        if (id == Environment.ProcessId) return true;
        try
        {
            using var owner = System.Diagnostics.Process.GetProcessById(id);
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return owner.ProcessName == self.ProcessName; // otherwise the id was reused by another program
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Update(Action<List<string>> change)
    {
        if (JournalPath is not { } journal) return;
        lock (Gate)
        {
            try
            {
                List<string> lines = File.Exists(journal) ? [.. File.ReadAllLines(journal).Where(line => line.Length > 0)] : [];
                change(lines);
                if (lines.Count == 0) File.Delete(journal);
                else File.WriteAllLines(journal, lines);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: failing to record a folder must not stop a build.
            }
        }
    }
}
