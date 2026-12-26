using PS5PKGTool.Bridge.Tasks;
using PS5PKGTool.Bridge.Tools;
using PS5PKGTool.Core.Backends;
using PS5PKGTool.Core.Builders;
using PS5PKGTool.Core.Services;
using PS5PKGTool.Core.Tasks;

namespace PS5PKGTool.Bridge.Tests;

/// <summary>Progress, cancellation, workspace and cleanup of package builds.</summary>
public class BuildReliabilityTests
{
    private const string ContentId = "UP9999-PPSA99999_00-SYNTHETICTEST000";

    [Fact]
    public void Planning_passes_do_not_count_as_progress()
    {
        List<PackageTaskProgress> reports = Translate(
            "[+00:00:00.075] Source tree scan: complete. 20,773 files, 5,550,822,454 bytes.",
            "[+00:00:00.214] [stage 1/5] Building and compressing the inner pfs_image.dat...",
            "[+00:00:00.255]  [inner]   read 20,753/20,753 (100%): /audio/fall_03.ogg (922,226 bytes)",
            "[+00:00:00.286]  [inner] Inner size planning: 100% (20,753/20,753 files).",
            "[+00:00:00.347]  [inner] Inode and AFID planning: complete.");

        Assert.Equal("Preparing inner image", reports[^1].Stage);
        Assert.Equal(0d, reports[^1].OperationPercent);
        Assert.True(reports[^1].TaskPercent < 0.05, $"overall was {reports[^1].TaskPercent}");
    }

    [Fact]
    public void Compression_reports_percent_file_and_counts_and_never_goes_back()
    {
        List<PackageTaskProgress> reports = Translate(
            "[+00:00:00.214] [stage 1/5] Building and compressing the inner pfs_image.dat...",
            "[+00:01:22.939]  [inner]   data   5% (2,469/20,752): /audio/a b (1).wav -> 119,355 bytes (Kraken, ratio 89.0%)",
            "[+00:03:00.491]  [inner]   data  50% (5,093/20,752): /audio/b.wav -> 222,448 bytes (stored, ratio 100.0%)",
            "[+00:03:01.000]  [inner] Inner layout planning: 20% (calculating coalescing and alignment candidates).",
            "[+00:03:02.000] [stage 1/5] Inner image complete: 103,612,416 bytes in 00:00:06.520.",
            "[+00:03:03.000] [stage 2/5] Generating NAPS file, block and integrity tables...",
            "[+00:03:04.000] [stage 3/5] Writing, hashing and AES-XTS encrypting outer-PFS data (16 worker(s)): 40% (1 MiB / 2 MiB; 4 MiB/s).",
            "[+00:03:05.000] [stage 5/5] Finalization inputs ready: 865 content records.",
            "[+00:03:06.000] [finalize] NAPS plaintext integrity tables (SHA3/ihsh/rhsh): 70% (662 / 945 blocks).");

        PackageTaskProgress first = reports.First(report => report.Stage == "Inner image");
        Assert.Equal(0.05, first.OperationPercent, 3);
        Assert.Equal("audio/a b (1).wav", first.CurrentFile);
        Assert.Equal((2469, 20752), (first.CurrentItem, first.TotalItems));
        Assert.Equal(0, first.TotalBytes); // was shown as "5 B / 100 B"
        Assert.Contains(reports, report => report.Stage == "Outer PFS" && Math.Abs(report.OperationPercent - 0.4) < 0.001);
        Assert.Equal("Finalize", reports[^1].Stage);
        double[] overall = reports.Select(report => report.TaskPercent).ToArray();
        Assert.Equal(overall.Order(), overall);
    }

    [Theory]
    [InlineData(BackendRegistry.LppId)]
    [InlineData(BackendRegistry.PptId)]
    public async Task Cancelling_a_build_stops_it_and_leaves_nothing_behind(string backendId)
    {
        if (backendId == BackendRegistry.LppId) Assert.True(LppBackend.IsAvailable, LppBackend.UnavailableReason);
        string work = TestEnvironment.NewDirectory("cancel-" + backendId);
        string dump = SyntheticDump.Create(work, dataFiles: 60);
        byte[] param = File.ReadAllBytes(Path.Combine(dump, "sce_sys", "param.json"));
        using var cancel = new CancellationTokenSource();
        var progress = new Library.InlineProgress<PackageTaskProgress>(value =>
        {
            if (value.Stage.Contains("inner image", StringComparison.OrdinalIgnoreCase)) cancel.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Build(dump, work, backendId, progress, cancel.Token));

        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal([dump], Directory.EnumerateFileSystemEntries(work)); // no package, job folder or overlay
        Assert.Equal(param, File.ReadAllBytes(Path.Combine(dump, "sce_sys", "param.json")));
    }

    /// <summary>
    /// The canonical reader cannot decode this package although it is good. The app used to discard
    /// such builds after the whole compression had run.
    /// </summary>
    [Fact]
    public async Task A_dump_with_many_small_text_files_builds_and_extracts_with_the_default_builder()
    {
        Assert.True(LppBackend.IsAvailable, LppBackend.UnavailableReason);
        string work = TestEnvironment.NewDirectory("many-files");
        string dump = SyntheticDump.Create(work);
        var random = new Random(42);
        for (int index = 0; index < 200; index++)
        {
            string file = Path.Combine(dump, "levels", $"d{index % 20}", $"level{index:D4}.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file, Enumerable.Range(0, random.Next(20, 400)).Select(_ =>
                $"entity {random.Next(500)} pos {random.Next(4096)} {random.Next(4096)} type spawn_{random.Next(30)}"));
        }

        await Build(dump, work, BackendRegistry.LppId, new Library.InlineProgress<PackageTaskProgress>(_ => { }), CancellationToken.None);

        string package = Path.Combine(work, "out.pkg");
        Assert.True(File.Exists(package));
        Assert.ThrowsAny<Exception>(() => PackageReaderVerification.Inspect(package, SonyDebugPackageCredentials.DefaultPasscode));
        Assert.Empty(Directory.EnumerateDirectories(work, ".ps5pkgtool-*"));

        string extracted = Path.Combine(work, "extracted");
        await SonyPackageExtraction.ExtractAsync(package, extracted);
        LppPackageComparison.Compare(dump, extracted, null, CancellationToken.None);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(dump, "levels"), "*", SearchOption.AllDirectories))
            Assert.True(File.Exists(Path.Combine(extracted, Path.GetRelativePath(dump, file))));

        // Damage in the packed data has to be found, even though the package still unpacks.
        using (FileStream stream = File.Open(package, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length / 2;
            byte[] bytes = new byte[64];
            stream.ReadExactly(bytes);
            for (int i = 0; i < bytes.Length; i++) bytes[i] ^= 0x5A;
            stream.Position = stream.Length / 2;
            stream.Write(bytes);
        }
        Assert.ThrowsAny<Exception>(() => LppPackageComparison.Verify(package, SonyDebugPackageCredentials.DefaultPasscode, dump,
            work, null, CancellationToken.None));
    }

    [Fact]
    public async Task The_saved_queue_comes_back_after_a_restart()
    {
        string source = SyntheticDump.Create(TestEnvironment.NewDirectory("queue"));
        var state = new BridgeState(new Protocol.RpcServer(Stream.Null));
        string id;
        await using (var first = new TaskService(state, _ => null))
        {
            first.Restore();
            first.AutoStart = false;
            id = first.Enqueue(PackageTaskTypes.ImageConvert, new TaskPayload().With("source", source)
                .With("output", source + ".exfat").With("target", "Exfat")).Id;
        }
        await using var second = new TaskService(state, _ => null) { AutoStart = false };
        second.Restore();
        Assert.Equal(PackageTaskStatus.Queued, second.Require(id).Status);
        second.Remove(id);
    }

    [Fact]
    public void Leftover_folders_are_removed_only_when_recorded_and_abandoned()
    {
        string work = TestEnvironment.NewDirectory("leftovers");
        string Folder(string name)
        {
            string path = Path.Combine(work, name);
            Directory.CreateDirectory(Path.Combine(path, "nested"));
            return path;
        }
        string abandoned = Folder(".ps5pkgtool-abandoned"), unrecorded = Folder(".ps5pkgtool-unrecorded");
        string foreign = Folder("my games"), live = Folder(".ps5pkgtool-live");
        TemporaryFolders.JournalPath = Path.Combine(work, "journal.txt");
        try
        {
            const int nobody = int.MaxValue;
            File.WriteAllLines(TemporaryFolders.JournalPath, [$"{nobody}\t{abandoned}", $"{nobody}\t{foreign}"]);
            TemporaryFolders.Register(live);

            Assert.Equal([abandoned], TemporaryFolders.RemoveLeftovers());
            Assert.False(Directory.Exists(abandoned));
            Assert.True(Directory.Exists(unrecorded) && Directory.Exists(foreign) && Directory.Exists(live));

            Assert.True(TemporaryFolders.Delete(live));
            Assert.False(Directory.Exists(live));
            Assert.DoesNotContain(live, File.Exists(TemporaryFolders.JournalPath) ? File.ReadAllText(TemporaryFolders.JournalPath) : "");
        }
        finally
        {
            TemporaryFolders.JournalPath = null;
        }
    }

    [Fact]
    public void Automatic_workspace_avoids_ram_disks()
    {
        Assert.Equal("/chosen", Ps5Workspace.Resolve("/chosen", "/out", "/dev/shm"));
        Assert.Null(Ps5Workspace.Resolve("", "/out", "/usr"));
        if (Ps5MountInfo.VolumeOf("/dev/shm") == "/dev/shm")
            Assert.Equal("/out", Ps5Workspace.Resolve(null, "/out", "/dev/shm"));
    }

    [Theory]
    [InlineData(false, PackageTaskStatus.Interrupted)]
    [InlineData(true, PackageTaskStatus.Cancelled)]
    public async Task Closing_interrupts_a_running_task_but_a_user_cancel_stays_cancelled(bool userCancels, PackageTaskStatus expected)
    {
        var started = new TaskCompletionSource();
        var queue = new PackageTaskQueue();
        string saved = Path.Combine(TestEnvironment.NewDirectory("running"), "tasks.json");
        queue.EnablePersistence(saved);
        QueuedPackageTask task = queue.Enqueue("Test", "Test", async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("\"Running\"", File.ReadAllText(saved)); // what a killed app would find at the next start
        if (userCancels) queue.Cancel(task.Id);
        await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expected, task.Status);
    }

    [Fact]
    public async Task A_task_killed_while_cancelling_is_restored_with_an_interrupted_message()
    {
        string path = Path.Combine(TestEnvironment.NewDirectory("restore"), "tasks.json");
        File.WriteAllText(path, """
            [{"Id":"a","Type":"Build package","DisplayName":"Build","SourcePath":"","OutputPath":"","Payload":null,
              "Status":"Cancelling","Message":"Cancelling…","Stage":"Inner image","Attempts":1}]
            """);
        await using var queue = new PackageTaskQueue();
        queue.SetPersistencePath(path);
        Assert.Equal(1, queue.RestoreFromDisk(entry => new QueuedPackageTask
            { Id = entry.Id, Type = entry.Type, DisplayName = entry.DisplayName }));

        QueuedPackageTask task = Assert.Single(queue.Tasks);
        Assert.Equal(PackageTaskStatus.Interrupted, task.Status);
        Assert.StartsWith("Interrupted", task.Message);
    }

    private static List<PackageTaskProgress> Translate(params string[] log)
    {
        var reports = new List<PackageTaskProgress>();
        var tracker = new PackageTaskProgressTracker(new Library.InlineProgress<PackageTaskProgress>(reports.Add),
            PackageTaskPlans.BuildPackageDump);
        var translator = new LppProgressTranslator(ProgressAdapters.SonyPkg(tracker));
        foreach (string line in log) translator.OnLog(line);
        return reports;
    }

    private static Task Build(string dump, string work, string backendId, IProgress<PackageTaskProgress> progress, CancellationToken token) =>
        Operations.BuildPackageAsync(dump, Path.Combine(work, "out.pkg"), ContentId, SonyDebugPackageCredentials.DefaultPasscode,
            overwrite: false, null, null, new PackageBuildSettings(Ps5InnerCompression.Auto, 4, 0, 1, "upgradable", true, true, true),
            BackendRegistry.Get(backendId), progress, token);
}
