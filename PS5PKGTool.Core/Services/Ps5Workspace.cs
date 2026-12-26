namespace PS5PKGTool.Core.Services;

/// <summary>Chooses where a package build keeps its multi-gigabyte temporary files.</summary>
public static class Ps5Workspace
{
    /// <summary>
    /// The user's folder when one was chosen. Otherwise null (the system temp folder), unless that is
    /// a RAM disk, as /tmp is on many Linux distributions: a large build would fill the memory there,
    /// so <paramref name="outputDirectory"/> is used instead.
    /// </summary>
    public static string? Resolve(string? chosen, string outputDirectory, string? systemTemp = null) =>
        !string.IsNullOrWhiteSpace(chosen) ? chosen
        : IsMemoryBacked(systemTemp ?? Path.GetTempPath()) ? outputDirectory
        : null;

    public static bool IsMemoryBacked(string path)
    {
        try
        {
            return new DriveInfo(Ps5MountInfo.VolumeOf(path)).DriveFormat is "tmpfs" or "ramfs";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
