using CsCheck;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>The core promise, checked over random folder trees: what goes in comes out identical, metadata and links included.</summary>
public sealed class RoundTripPropertyTests
{
    public enum Kind
    {
        File,
        Dir,
        FileSymlink,
        DirSymlink,
        Junction,
    }

    /// <summary>
    /// A file, folder or link to create; <see cref="DuplicateOf"/> reuses an earlier file's content.
    /// <see cref="Target"/> is a link's target (relative for symlinks, below the root for junctions);
    /// <see cref="Attributes"/> and <see cref="TimeSeed"/> set the entry's metadata once the tree is built.
    /// </summary>
    public sealed record Entry(string[] Segments, Kind Kind, int Length, int Seed, int? DuplicateOf, string[] Target, FileAttributes Attributes, int TimeSeed);

    private static readonly Gen<string> Name = Gen.Char['a', 'd'].Array[1, 2].Select(chars => new string(chars));

    private static readonly Gen<Kind> AKind = Gen.Frequency(
        (12, Gen.Const(Kind.File)),
        (3, Gen.Const(Kind.Dir)),
        (1, Gen.Const(Kind.FileSymlink)),
        (1, Gen.Const(Kind.DirSymlink)),
        (1, Gen.Const(Kind.Junction)));

    private static readonly Gen<FileAttributes> SomeAttributes = Gen.Frequency(
        (4, Gen.Const((FileAttributes)0)),
        (2, Gen.Const(FileAttributes.Archive)),
        (1, Gen.Const(FileAttributes.ReadOnly)),
        (1, Gen.Const(FileAttributes.Hidden | FileAttributes.Archive)),
        (1, Gen.Const(FileAttributes.System | FileAttributes.NotContentIndexed)));

    private static readonly Gen<Entry> AnEntry = Gen.Select(
        Name.Array[1, 3],
        AKind,
        Gen.Frequency((3, Gen.Int[0, 1_500]), (2, Gen.Int[4_000, 40_000]), (1, Gen.Const(0))),
        Gen.Int,
        Gen.Int[0, 5].Select(i => i < 2 ? (int?)i : null),
        Gen.OneOf(Name, Gen.Const("..")).Array[1, 3],
        SomeAttributes,
        Gen.Int[0, 1_000_000_000],
        (segments, kind, length, seed, duplicateOf, target, attributes, timeSeed) =>
            new Entry(segments, kind, length, seed, duplicateOf, target, attributes, timeSeed));

    private static readonly Gen<Entry[]> ATree = AnEntry.Array[0, 15];

    [Fact]
    public async Task Any_folder_tree_restores_identically_with_metadata_and_links_and_a_second_backup_adds_nothing()
    {
        bool symlinks;
        using (var probe = new TempDirectory())
        {
            symlinks = CanCreateSymlinks(probe.Path);
        }

        await ATree.SampleAsync(
            async entries =>
            {
                var ct = TestContext.Current.CancellationToken;
                using var temp = new TempDirectory();
                var source = temp.Combine("source");
                Directory.CreateDirectory(source);
                await MaterializeAsync(source, entries, symlinks, ct);
                var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", ct);

                var first = await repository.BackupAsync(new BackupRequest([source]), ct);
                var second = await repository.BackupAsync(new BackupRequest([source]), ct);
                var restore = await repository.RestoreAsync(new RestoreRequest(first.SnapshotId!, temp.Combine("restored")), ct);

                TestData.AssertSameTree(source, temp.Combine("restored", "source"));
                TestData.AssertSameMetadata(source, temp.Combine("restored", "source"));
                Assert.Equal(RunOutcome.Succeeded, first.Outcome);
                Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
                Assert.Equal(0, second.Summary.BytesAdded);
            },
            iter: 40,
            threads: 4);
    }

    /// <summary>
    /// Creates the entries, skipping any that would clash with an earlier entry or sit below a file or link;
    /// then applies attributes and timestamps, deepest first, so later creations cannot disturb them.
    /// </summary>
    private static async Task MaterializeAsync(string root, Entry[] entries, bool symlinks, CancellationToken ct)
    {
        var contents = new List<byte[]>();
        var created = new List<(string Path, Entry Entry)>();
        foreach (var entry in entries)
        {
            var path = Path.Combine([root, .. entry.Segments]);
            var parent = Path.GetDirectoryName(path)!;
            if (Path.Exists(path) || new FileInfo(path).LinkTarget is not null || ParentIsFileOrLink(root, parent)
                || (!symlinks && entry.Kind is Kind.FileSymlink or Kind.DirSymlink))
            {
                continue;
            }

            Directory.CreateDirectory(parent);
            switch (entry.Kind)
            {
                case Kind.Dir:
                    Directory.CreateDirectory(path);
                    break;
                case Kind.FileSymlink:
                    File.CreateSymbolicLink(path, Path.Combine(entry.Target));
                    break;
                case Kind.DirSymlink:
                    Directory.CreateSymbolicLink(path, Path.Combine(entry.Target));
                    break;
                case Kind.Junction:
                    TestData.CreateJunction(path, Path.GetFullPath(Path.Combine([root, .. entry.Target])));
                    break;
                default:
                    var content = entry.DuplicateOf is { } i && i < contents.Count ? contents[i] : TestData.Random(entry.Length, entry.Seed);
                    contents.Add(content);
                    await File.WriteAllBytesAsync(path, content, ct);
                    break;
            }

            created.Add((path, entry));
        }

        foreach (var (path, entry) in created.OrderByDescending(item => item.Path.Length))
        {
            FileSystemInfo info = entry.Kind is Kind.File or Kind.FileSymlink ? new FileInfo(path) : new DirectoryInfo(path);
            var time = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(entry.TimeSeed * 3_000_000_001L % (TimeSpan.TicksPerDay * 9000));
            info.CreationTimeUtc = time;
            info.LastWriteTimeUtc = time.AddTicks(entry.Seed & 0xFFFFFFF);
            info.Attributes = entry.Attributes == 0 ? FileAttributes.Normal : entry.Attributes;
        }
    }

    private static bool ParentIsFileOrLink(string root, string folder)
    {
        for (var current = folder; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (File.Exists(current) || new FileInfo(current).LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool CanCreateSymlinks(string folder)
    {
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder, "probe"), "target");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
