using PS5PKGTool.Core.Services;

namespace PS5PKGTool.Core.Backends;

/// <summary>
/// Checks a package built by LibProsperoPkg by unpacking it with the same library and comparing every
/// file with the folder it was built from. Unpacking alone proves nothing: it succeeds, and the
/// package signature still verifies, when the packed data is damaged.
/// </summary>
public static class LppPackageComparison
{
    /// <summary>Throws <see cref="InvalidDataException"/> when the package does not match its source.</summary>
    public static void Verify(string packagePath, string passcode, string source, string workspace,
        Action<string>? log, CancellationToken cancellationToken)
    {
        long needed = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        if (Ps5MountInfo.AvailableFreeSpace(workspace) is { } free && free < needed)
        {
            log?.Invoke($"Warning: the package was NOT compared with the source: that needs {needed:N0} bytes in {workspace}, " +
                $"and {free:N0} are free.");
            return;
        }

        string unpacked = Path.Combine(workspace, ".ps5pkgtool-verify-" + Guid.NewGuid().ToString("N"));
        TemporaryFolders.Register(unpacked);
        try
        {
            Directory.CreateDirectory(unpacked);
            LibProsperoPkg12.Extract(packagePath, unpacked, passcode);
            Compare(source, unpacked, log, cancellationToken);
        }
        finally
        {
            TemporaryFolders.Delete(unpacked);
        }
    }

    internal static void Compare(string source, string unpacked, Action<string>? log, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(unpacked, "eboot.bin")))
            throw new InvalidDataException("The built package has no eboot.bin.");

        var missing = new System.Collections.Concurrent.ConcurrentBag<string>();
        var different = new System.Collections.Concurrent.ConcurrentBag<string>();
        int same = 0, signed = 0;
        Parallel.ForEach(Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories),
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) },
            file =>
            {
                string relative = Path.GetRelativePath(source, file);
                // Builders move or regenerate system files, so these legitimately differ.
                if (relative.StartsWith("sce_sys" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
                string packed = Path.Combine(unpacked, relative);
                if (!File.Exists(packed)) missing.Add(relative);
                else if (SameContent(file, packed, cancellationToken)) Interlocked.Increment(ref same);
                else if (IsElf(file)) Interlocked.Increment(ref signed); // fake-signed by the builder
                else different.Add(relative);
            });

        if (!different.IsEmpty)
            throw new InvalidDataException($"The built package does not match the source: {different.Count:N0} file(s) differ, " +
                "for example " + different.Order(StringComparer.Ordinal).First() + ".");
        if (!missing.IsEmpty)
            log?.Invoke($"Warning: {missing.Count:N0} source file(s) are not in the package: " +
                string.Join(", ", missing.Order(StringComparer.Ordinal).Take(20)));
        log?.Invoke($"Compared the package with the source: {same:N0} file(s) identical, {signed:N0} executable(s) fake-signed.");
    }

    private static bool SameContent(string left, string right, CancellationToken cancellationToken)
    {
        using var a = new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var b = new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        if (a.Length != b.Length) return false;
        byte[] first = new byte[128 * 1024], second = new byte[128 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = a.ReadAtLeast(first, first.Length, throwOnEndOfStream: false);
            if (b.ReadAtLeast(second, second.Length, throwOnEndOfStream: false) != count) return false;
            if (!first.AsSpan(0, count).SequenceEqual(second.AsSpan(0, count))) return false;
            if (count < first.Length) return true;
        }
    }

    private static bool IsElf(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using FileStream stream = File.OpenRead(path);
        return stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic.SequenceEqual("\u007FELF"u8);
    }
}
