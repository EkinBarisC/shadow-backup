using System.Security.Cryptography;
using System.Text;

namespace ShadowBackup.Benchmarks;

/// <summary>
/// A generated backup history for the index cache, without a repository: content-addressed trees in memory (a tree's ID
/// is a hash of its entries, as in a repository), one root per snapshot. The first snapshot holds
/// <c>folders x folders x files</c> files in two levels of folders plus one flat folder <c>big</c> of
/// <see cref="BigFolderSize"/> files; each later snapshot changes <c>changes</c> random files.
/// </summary>
internal sealed class SyntheticHistory
{
    public const int BigFolderSize = 100_000;

    private readonly Dictionary<string, IReadOnlyList<TreeItem>> _trees = new(StringComparer.Ordinal);

    public SyntheticHistory(int folders, int filesPerFolder, int snapshots, int changes, int seed = 1)
    {
        var random = new Random(seed);
        var mtime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // leaves[a][b] = the files of folder a\b, as (name, fingerprint).
        var leaves = new TreeItem[folders][][];
        for (var a = 0; a < folders; a++)
        {
            leaves[a] = new TreeItem[folders][];
            for (var b = 0; b < folders; b++)
            {
                leaves[a][b] = [.. Enumerable.Range(0, filesPerFolder).Select(f => File($"file{f:D5}.dat", random, mtime))];
            }
        }

        var big = Add([.. Enumerable.Range(0, BigFolderSize).Select(f => File($"item{f:D6}.bin", random, mtime))]);
        var middles = new string[folders];
        for (var a = 0; a < folders; a++)
        {
            middles[a] = Middle(leaves[a]);
        }

        for (var s = 0; s < snapshots; s++)
        {
            if (s > 0)
            {
                var touched = new HashSet<int>();
                for (var c = 0; c < changes; c++)
                {
                    var (a, b, f) = (random.Next(folders), random.Next(folders), random.Next(filesPerFolder));
                    leaves[a][b][f] = File(leaves[a][b][f].Name, random, mtime.AddDays(s));
                    touched.Add(a);
                }

                foreach (var a in touched)
                {
                    middles[a] = Middle(leaves[a]);
                }
            }

            Roots.Add(Add([Dir("big", big), Dir("data", Add([.. middles.Select((id, a) => Dir($"dir{a:D4}", id))]))]));
        }

        string Middle(TreeItem[][] files) => Add([.. files.Select((leaf, b) => Dir($"sub{b:D4}", Add([.. leaf])))]);
    }

    /// <summary>Each snapshot's root tree ID, oldest first.</summary>
    public List<string> Roots { get; } = [];

    /// <summary>How many distinct trees the history has.</summary>
    public int TreeCount => _trees.Count;

    /// <summary>How many entries the distinct trees hold together.</summary>
    public long EntryCount => _trees.Values.Sum(tree => (long)tree.Count);

    /// <summary>The <c>read</c> function of <c>IndexWriter.IndexTreeAsync</c>.</summary>
    public Task<IReadOnlyList<TreeItem>> ReadAsync(string treeId, CancellationToken cancellationToken) => Task.FromResult(_trees[treeId]);

    private string Add(IReadOnlyList<TreeItem> items)
    {
        var text = new StringBuilder();
        foreach (var item in items)
        {
            text.Append(item.Name).Append('|').Append(item.Subtree).Append('|').Append(item.ContentFingerprint).Append('\n');
        }

        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        _trees.TryAdd(id, items);
        return id;
    }

    private static TreeItem Dir(string name, string subtree) => new(name, TreeEntryType.Dir, null, null) { Subtree = subtree };

    private static TreeItem File(string name, Random random, DateTimeOffset mtime)
    {
        var fingerprint = new byte[16];
        random.NextBytes(fingerprint);
        return new TreeItem(name, TreeEntryType.File, random.Next(1, 1 << 20), mtime) { ContentFingerprint = Convert.ToHexStringLower(fingerprint) };
    }
}
