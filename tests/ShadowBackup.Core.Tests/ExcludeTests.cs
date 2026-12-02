using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

public sealed class ExcludeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Paths_matching_an_exclude_pattern_are_never_backed_up()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Projects");
        await WriteAsync(source, "app", "src", "main.js");
        await WriteAsync(source, "app", "node_modules", "left-pad", "index.js");
        await WriteAsync(source, "app", "Node_Modules.txt");
        await WriteAsync(source, "lib", "node_modules", "x.js");
        await WriteAsync(source, "lib", "build.log");
        await WriteAsync(source, "lib", "logs", "keep.txt");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(
            new BackupRequest([source]) { Excludes = [@"**\node_modules", "*.log"] },
            Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, restored), Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(
            [@"app\Node_Modules.txt", @"app\src\main.js", @"lib\logs\keep.txt"],
            Directory.EnumerateFiles(Path.Combine(restored, "Projects"), "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(Path.Combine(restored, "Projects"), path))
                .Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(restored, "Projects", "app", "node_modules")));
        Assert.Equal(3, backup.Summary.Files);
    }

    [Fact]
    public async Task A_rooted_pattern_excludes_only_that_path_and_matching_ignores_case()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Data");
        await WriteAsync(source, "cache", "a.bin");
        await WriteAsync(source, "sub", "cache", "b.bin");
        await WriteAsync(source, "sub", "photo.JPG");
        await WriteAsync(source, "sub", "photo1.jpg");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(
            new BackupRequest([source]) { Excludes = [Path.Combine(source, "CACHE"), "photo?.jpg"] },
            Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, restored), Ct);

        Assert.Equal(
            [@"sub\cache\b.bin", @"sub\photo.JPG"],
            Directory.EnumerateFiles(Path.Combine(restored, "Data"), "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(Path.Combine(restored, "Data"), path))
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_path_excluded_after_an_earlier_backup_is_not_carried_over_from_the_parent()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Projects");
        await WriteAsync(source, "main.js");
        await WriteAsync(source, "node_modules", "dep.js");
        await WriteAsync(source, "debug.log");
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);

        var second = await repository.BackupAsync(new BackupRequest([source]) { Excludes = ["node_modules", "*.log"] }, Ct);
        var restored = temp.Combine("restored");
        await repository.RestoreAsync(new RestoreRequest(second.SnapshotId!, restored), Ct);

        Assert.Equal(["main.js"], Directory.EnumerateFileSystemEntries(Path.Combine(restored, "Projects")).Select(Path.GetFileName));
        Assert.Equal(1, second.Summary.Files);
    }

    private static async Task WriteAsync(string root, params string[] segments)
    {
        var path = Path.Combine([root, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, path, Ct);
    }
}
