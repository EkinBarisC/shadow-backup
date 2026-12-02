using CsCheck;

using ShadowBackup.Storage;

namespace ShadowBackup.Tests;

/// <summary>The core promise, checked over random folder trees: what goes in comes out identical.</summary>
public sealed class RoundTripPropertyTests
{
    /// <summary>A file or folder to create; <see cref="DuplicateOf"/> reuses an earlier file's content.</summary>
    public sealed record Entry(string[] Segments, bool IsDir, int Length, int Seed, int? DuplicateOf);

    private static readonly Gen<string> Name = Gen.Char['a', 'd'].Array[1, 2].Select(chars => new string(chars));

    private static readonly Gen<Entry> AnEntry = Gen.Select(
        Name.Array[1, 3],
        Gen.Int[0, 9],
        Gen.Frequency((3, Gen.Int[0, 1_500]), (2, Gen.Int[4_000, 40_000]), (1, Gen.Const(0))),
        Gen.Int,
        Gen.Int[0, 5].Select(i => i < 2 ? (int?)i : null),
        (segments, kind, length, seed, duplicateOf) => new Entry(segments, kind == 0, length, seed, duplicateOf));

    private static readonly Gen<Entry[]> ATree = AnEntry.Array[0, 15];

    [Fact]
    public async Task Any_folder_tree_restores_byte_for_byte_and_a_second_backup_adds_nothing()
    {
        await ATree.SampleAsync(
            async entries =>
            {
                var ct = TestContext.Current.CancellationToken;
                using var temp = new TempDirectory();
                var source = temp.Combine("source");
                Directory.CreateDirectory(source);
                await MaterializeAsync(source, entries, ct);
                var repository = await TestRepository.InitSmallAsync(new InMemoryStorageBackend(), "pw", ct);

                var first = await repository.BackupAsync(new BackupRequest([source]), ct);
                var second = await repository.BackupAsync(new BackupRequest([source]), ct);
                await repository.RestoreAsync(new RestoreRequest(first.SnapshotId, temp.Combine("restored")), ct);

                TestData.AssertSameTree(source, temp.Combine("restored", "source"));
                Assert.Equal(RunOutcome.Succeeded, first.Outcome);
                Assert.Equal(0, second.Summary.BytesAdded);
            },
            iter: 40,
            threads: 4);
    }

    /// <summary>Creates the entries, skipping any that would clash with an earlier file or folder.</summary>
    private static async Task MaterializeAsync(string root, Entry[] entries, CancellationToken ct)
    {
        var contents = new List<byte[]>();
        foreach (var entry in entries)
        {
            var path = Path.Combine([root, .. entry.Segments]);
            var parent = Path.GetDirectoryName(path)!;
            if (Directory.Exists(path) || File.Exists(path) || ParentIsFile(root, parent))
            {
                continue;
            }

            Directory.CreateDirectory(parent);
            if (entry.IsDir)
            {
                Directory.CreateDirectory(path);
                continue;
            }

            var content = entry.DuplicateOf is { } i && i < contents.Count ? contents[i] : TestData.Random(entry.Length, entry.Seed);
            contents.Add(content);
            await File.WriteAllBytesAsync(path, content, ct);
        }
    }

    private static bool ParentIsFile(string root, string folder)
    {
        for (var current = folder; current.Length > root.Length; current = Path.GetDirectoryName(current)!)
        {
            if (File.Exists(current))
            {
                return true;
            }
        }

        return false;
    }
}
