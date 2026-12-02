using System.Text;

using ShadowBackup.Format;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>
/// The committed format-v1 fixture repository (<c>Fixtures/repository-v1</c>): what it was made from, its credentials,
/// and how to make it again. The fixture is frozen: it is regenerated only for a deliberate new format version, never
/// to make a failing test pass.
/// </summary>
internal static class FormatFixture
{
    public const string Password = "format-v1-fixture";

    /// <summary>The recovery key printed when the fixture was generated.</summary>
    public const string RecoveryKey = "6IXZFJ4-JR6OORC-L422WU6-SGXCH7I-PCX6CVK-IBOZO2X-5XRBSIQ-LGMWONI";

    public static readonly Guid RepositoryId = Guid.Parse("8f0c2b6e-41d5-4a8e-9b1f-5e0d3c7a2f10");

    /// <summary>The fixture's master secret (bytes 1..32), so tests can rebuild its keys and chunk boundaries.</summary>
    public static byte[] MasterSecret() => [.. Enumerable.Range(1, 32).Select(i => (byte)i)];

    /// <summary>Host and source path written into the fixture's snapshots instead of the generating machine's.</summary>
    public const string Host = "FIXTURE-HOST";

    public const string SourcePath = @"C:\Users\fixture\Documents";

    /// <summary>Where the committed fixture is copied next to the test assembly.</summary>
    public static string CommittedPath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "repository-v1");

    /// <summary>Environment variable naming an empty folder to write a new fixture into (see <see cref="FormatFixtureTests"/>).</summary>
    public const string WriteVariable = "SHADOW_BACKUP_WRITE_FIXTURE";

    private static readonly DateTime BaseTime = new(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Copies the committed fixture into <paramref name="folder"/> (operations that lock write into it) and returns that path.</summary>
    public static string CopyTo(string folder) => CopyTo(CommittedPath, folder);

    /// <summary>Copies a committed fixture repository at <paramref name="committed"/> into <paramref name="folder"/> and returns that path.</summary>
    public static string CopyTo(string committed, string folder)
    {
        foreach (var file in Directory.EnumerateFiles(committed, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(folder, Path.GetRelativePath(committed, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return folder;
    }

    public static Task<Repository> OpenCopyAsync(TempDirectory temp, CancellationToken ct) =>
        TestRepository.OpenAsync(new LocalFileSystemBackend(CopyTo(temp.Combine("repo"))), Password, ct);

    /// <summary>
    /// Creates the source folder as it was for one snapshot: 0 = the scratch snapshot that was forgotten and pruned,
    /// 1 = the first kept snapshot, 2 = the second. Returns <see langword="false"/> if the symlink could not be created.
    /// </summary>
    public static bool CreateSource(string root, int snapshotNumber)
    {
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "readme.txt"), string.Concat(Enumerable.Repeat("Shadow Backup format v1 fixture.\r\n", 200)), Encoding.UTF8);
        var report = TestData.Random(40_000, seed: 1);
        if (snapshotNumber == 2)
        {
            Array.Fill(report, (byte)0x5a, 20_000, 100);
        }

        File.WriteAllBytes(Path.Combine(root, "report.bin"), report);
        if (snapshotNumber < 2)
        {
            File.WriteAllBytes(Path.Combine(root, "empty.txt"), []);
        }

        if (snapshotNumber == 0)
        {
            File.WriteAllBytes(Path.Combine(root, "scratch.bin"), TestData.Random(30_000, seed: 3));
        }

        if (snapshotNumber == 2)
        {
            File.WriteAllText(Path.Combine(root, "sub", "added.txt"), "Added in the second snapshot.\r\n", Encoding.UTF8);
        }

        File.WriteAllText(Path.Combine(root, "sub", "notes.txt"), "notes\r\n", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(root, "sub", "photo.jpg"), TestData.Random(3_000, seed: 2));
        TestData.CreateJunction(Path.Combine(root, "Archive"), @"D:\Archive");
        var symlink = true;
        try
        {
            File.CreateSymbolicLink(Path.Combine(root, "latest"), @"sub\notes.txt");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            symlink = false;
        }

        // Fixed times on every entry (links themselves, never their targets), then attributes.
        var entries = TestData.Walk(root).OrderBy(entry => Path.GetRelativePath(root, entry.FullName), StringComparer.Ordinal).ToList();
        entries.Add(new DirectoryInfo(root));
        for (var i = 0; i < entries.Count; i++)
        {
            entries[i].CreationTimeUtc = BaseTime.AddHours(i);
            entries[i].LastWriteTimeUtc = BaseTime.AddHours(i).AddMinutes(30);
        }

        File.SetAttributes(Path.Combine(root, "sub", "notes.txt"), FileAttributes.Hidden | FileAttributes.Archive);
        File.SetAttributes(Path.Combine(root, "sub", "photo.jpg"), FileAttributes.ReadOnly | FileAttributes.Archive);
        return symlink;
    }

    /// <summary>
    /// Writes a new fixture into the empty folder <paramref name="output"/>: three backups of <see cref="CreateSource"/>
    /// (snapshots 0, 1 and 2), host and paths replaced by <see cref="Host"/> and <see cref="SourcePath"/>, then forget
    /// keep-last 2 (drops snapshot 0) and prune with threshold 0. Returns the recovery key.
    /// </summary>
    public static async Task<string> GenerateAsync(string output, TempDirectory temp, CancellationToken ct)
    {
        var backend = new LocalFileSystemBackend(output);
        var repository = await Repository.InitAsync(
            backend, Credential.FromPassword(Password), TestRepository.FastKdf, TestRepository.SmallConfig, RepositoryId, MasterSecret(), ct);

        var source = temp.Combine("Documents");
        string[] tags = ["scratch", "first", "second"];
        for (var snapshotNumber = 0; snapshotNumber <= 2; snapshotNumber++)
        {
            if (Directory.Exists(source))
            {
                foreach (var entry in TestData.Walk(source))
                {
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                    if (entry.LinkTarget is not null)
                    {
                        entry.Delete();
                    }
                }

                Directory.Delete(source, recursive: true);
            }

            Assert.True(CreateSource(source, snapshotNumber), "The fixture needs a symlink; enable Developer Mode.");
            var result = await repository.BackupAsync(new BackupRequest([source]) { Tags = [tags[snapshotNumber]] }, ct);
            Assert.Equal(RunOutcome.Succeeded, result.Outcome);
        }

        // Rewrite the snapshots without this machine's name and paths, keeping parents pointing at the rewritten IDs.
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, snapshot) in (await store.ReadAllAsync(ct)).OrderBy(entry => entry.Snapshot.Time))
        {
            var rewritten = snapshot with
            {
                Host = Host,
                Paths = [SourcePath],
                Parent = snapshot.Parent is { } parent ? renamed[parent] : null,
            };
            renamed[id] = await store.WriteAsync(rewritten, ct);
            await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(id), ct);
        }

        await repository.ForgetAsync(
            new ForgetRequest(new RetentionPolicy { KeepLast = 2, KeepHourly = 0, KeepDaily = 0, KeepWeekly = 0, KeepMonthly = 0, KeepYearly = 0 }), ct);
        await repository.PruneAsync(new PruneRequest { WasteThreshold = 0 }, ct);
        return repository.InitialRecoveryKey!.ToDisplayString();
    }
}
