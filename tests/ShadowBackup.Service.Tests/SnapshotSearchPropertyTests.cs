using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

using Grpc.Core;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ShadowBackup.Contracts;
using ShadowBackup.Service.Index;
using ShadowBackup.Storage;

namespace ShadowBackup.Service.Tests;

/// <summary>
/// Over random backup histories (files and folders added, changed, deleted and renamed between snapshots, names with
/// Turkish letters in mixed case), <c>Snapshots.Search</c> with random patterns and filters gives exactly what walking
/// every snapshot in the repository and checking each name finds, both while some snapshots are not indexed yet and
/// once all are.
/// </summary>
public sealed partial class SnapshotSearchPropertyTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const int Snapshots = 6;
    private const int PatternsPerHistory = 40;

    private static readonly string[] Stems = ["rapor", "Rapor", "İŞ", "iş", "ışık", "IŞIK", "notes", "NOTES", "Bütçe", "budget", "a", "Kimlik", "x1"];
    private static readonly string[] Extensions = [".txt", ".docx", ".İNİ", ""];
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Search_agrees_with_walking_every_snapshot_of_the_repository(int seed)
    {
        var random = new Random(seed);
        var gate = new HoldableIndexingGate();
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            services.RemoveAll<IndexingGate>();
            services.AddSingleton<IndexingGate>(gate);
        });
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        var source = _temp.Combine("Source");
        Directory.CreateDirectory(source);
        for (var i = 0; i < Snapshots; i++)
        {
            Mutate(random, source, i == 0 ? 25 : 8);
            if (i == Snapshots / 2)
            {
                // The rest of the history is not indexed when the first round of searches runs.
                gate.Hold();
            }

            var backup = await service.Cli().RunAsync("backup", source, "--repo", "laptop");
            Assert.Equal(ExitCode.Success, backup.ExitCode);
        }

        var truth = await WalkRepositoryAsync();
        var requests = Enumerable.Range(0, PatternsPerHistory).Select(_ => RandomRequest(random, truth)).ToList();

        foreach (var request in requests)
        {
            var replies = await SearchAsync(service, request);
            Assert.True(replies.All(r => r.IndexBuilding), "Some snapshots are not indexed yet.");
            Agrees(Expected(truth, request), Shape(replies), request);
        }

        gate.Release();
        foreach (var request in requests)
        {
            Agrees(Expected(truth, request), Shape(await IndexedSearchAsync(service, request)), request);
        }
    }

    private static void Agrees(List<string> expected, List<string> actual, SearchSnapshotsRequest request)
    {
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
        {
            Assert.Fail(
                $"Search for pattern '{request.Pattern}', folder '{request.Folder}', type {request.Type} differs from the walk.{Environment.NewLine}" +
                $"Walk:{Environment.NewLine}{string.Join(Environment.NewLine, expected)}{Environment.NewLine}Search:{Environment.NewLine}{string.Join(Environment.NewLine, actual)}");
        }
    }

    /// <summary>Random changes to the source folder: files and folders added, rewritten, deleted and renamed.</summary>
    private static void Mutate(Random random, string source, int changes)
    {
        for (var i = 0; i < changes; i++)
        {
            var folders = Directory.GetDirectories(source, "*", SearchOption.AllDirectories).Prepend(source).ToList();
            var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories);
            var folder = folders[random.Next(folders.Count)];
            switch (random.Next(6))
            {
                case 0 or 1:
                    File.WriteAllText(Path.Combine(folder, RandomName(random)), random.Next().ToString(CultureInfo.InvariantCulture));
                    break;
                case 2 when files.Length > 0:
                    File.WriteAllText(files[random.Next(files.Length)], random.Next().ToString(CultureInfo.InvariantCulture));
                    break;
                case 3 when files.Length > 0:
                    File.Delete(files[random.Next(files.Length)]);
                    break;
                case 4:
                    Directory.CreateDirectory(Path.Combine(folder, Path.GetFileNameWithoutExtension(RandomName(random))));
                    break;
                case 5 when folder != source && random.Next(3) == 0:
                    Directory.Delete(folder, recursive: true);
                    break;
                case 5 when files.Length > 0:
                    var file = files[random.Next(files.Length)];
                    var renamed = Path.Combine(Path.GetDirectoryName(file)!, RandomName(random));
                    if (!File.Exists(renamed) && !Directory.Exists(renamed))
                    {
                        File.Move(file, renamed);
                    }

                    break;
            }
        }
    }

    private static string RandomName(Random random)
    {
        var name = new StringBuilder(Stems[random.Next(Stems.Length)]);
        if (random.Next(2) == 0)
        {
            name.Append(random.Next(2) == 0 ? ' ' : '-').Append(Stems[random.Next(Stems.Length)]);
        }

        return name.Append(random.Next(10)).Append(Extensions[random.Next(Extensions.Length)]).ToString();
    }

    /// <summary>A pattern made from a name in the history (or a fixed one), maybe with a folder and a type.</summary>
    private static SearchSnapshotsRequest RandomRequest(Random random, List<(SnapshotInfo Snapshot, TreeEntry Entry)> truth)
    {
        var names = truth.Select(t => Name(t.Entry.Path)).Distinct(StringComparer.Ordinal).ToList();
        var name = names[random.Next(names.Count)];
        var pattern = random.Next(8) switch
        {
            0 => new[] { "*", "?", "i", "ı", "İ", "*.txt", "*ş*", "??????" }[random.Next(8)],
            1 or 2 => name,
            3 or 4 => Substring(random, name),
            _ => Wildcard(random, name),
        };
        pattern = random.Next(3) switch
        {
            0 => pattern.ToUpper(Turkish),
            1 => pattern.ToUpperInvariant(),
            _ => pattern.ToLower(Turkish),
        };

        var request = new SearchSnapshotsRequest { Pattern = pattern };
        if (random.Next(4) == 0)
        {
            var folders = truth.Where(t => t.Entry.Type == TreeEntryType.Dir).Select(t => t.Entry.Path).Distinct().ToList();
            if (folders.Count > 0)
            {
                var folder = folders[random.Next(folders.Count)];
                request.Folder = random.Next(2) == 0 ? folder.ToUpper(Turkish) : folder.Replace('\\', '/');
            }
        }

        if (random.Next(4) == 0)
        {
            request.Type = random.Next(2) == 0 ? SnapshotEntryType.File : SnapshotEntryType.Dir;
        }

        return request;
    }

    private static string Substring(Random random, string name)
    {
        var start = random.Next(name.Length);
        return name.Substring(start, 1 + random.Next(name.Length - start));
    }

    private static string Wildcard(Random random, string name)
    {
        var pattern = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            switch (random.Next(8))
            {
                case 0:
                    pattern.Append('?');
                    break;
                case 1:
                    pattern.Append('*');
                    i += random.Next(3);
                    break;
                default:
                    pattern.Append(name[i]);
                    break;
            }
        }

        return pattern.ToString();
    }

    /// <summary>Every entry of every snapshot, read from the repository: the source of truth.</summary>
    private async Task<List<(SnapshotInfo Snapshot, TreeEntry Entry)>> WalkRepositoryAsync()
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        var entries = new List<(SnapshotInfo, TreeEntry)>();
        foreach (var snapshot in await repository.ListSnapshotsAsync(cancellationToken: Ct))
        {
            var listing = await repository.ListTreeAsync(new TreeListRequest(snapshot.Id) { Recursive = true }, Ct);
            entries.AddRange(listing.Entries.Select(entry => (snapshot, entry)));
        }

        return entries;
    }

    /// <summary>What the search must find, checking every entry of the walk against the rules of the contract.</summary>
    private static List<string> Expected(List<(SnapshotInfo Snapshot, TreeEntry Entry)> truth, SearchSnapshotsRequest request)
    {
        // The contract's folding: case ignored, the four Turkish i's one letter.
        static string Fold(string text) => text.Replace('İ', 'i').Replace('ı', 'i').Replace('I', 'i').ToLowerInvariant();

        var pattern = Fold(request.Pattern);
        Func<string, bool> matches = pattern.Contains('*') || pattern.Contains('?')
            ? name => Regex.IsMatch(Fold(name), "^" + string.Concat(pattern.Select(c => c == '*' ? ".*" : c == '?' ? "." : Regex.Escape(c.ToString()))) + "$", RegexOptions.Singleline)
            : name => Fold(name).Contains(pattern, StringComparison.Ordinal);
        var folder = request.Folder.Length > 0 ? Fold(request.Folder.Replace('/', '\\')).TrimEnd('\\') + "\\" : null;
        return
        [
            .. truth
                .Where(t => matches(Name(t.Entry.Path))
                    && (folder is null || Fold(t.Entry.Path).StartsWith(folder, StringComparison.Ordinal))
                    && (request.Type == SnapshotEntryType.Unspecified || ContractType(t.Entry.Type) == request.Type))
                .GroupBy(t => t.Entry.Path, StringComparer.Ordinal)
                .Select(g => Line(
                    g.Key,
                    g.OrderBy(t => t.Snapshot.Time).ThenBy(t => t.Snapshot.Id, StringComparer.Ordinal)
                        .Select(t => (t.Snapshot.Id, ContractType(t.Entry.Type), t.Entry.Size, t.Entry.Mtime?.UtcTicks))))
                .Order(StringComparer.Ordinal),
        ];
    }

    private static List<string> Shape(IEnumerable<SearchSnapshotsReply> replies) => Shape(replies.SelectMany(r => r.Hits));

    private static List<string> Shape(IEnumerable<SearchHit> hits)
    {
        var lines = hits
            .Select(h => Line(h.Path, h.Occurrences.Select(o => (o.SnapshotId, o.Type, o.HasSize ? o.Size : (long?)null, o.Mtime?.ToDateTimeOffset().UtcTicks))))
            .ToList();
        Assert.Equal(lines.Count, hits.Select(h => h.Path).Distinct(StringComparer.Ordinal).Count());
        return [.. lines.Order(StringComparer.Ordinal)];
    }

    private static string Line(string path, IEnumerable<(string Id, SnapshotEntryType Type, long? Size, long? Mtime)> occurrences) =>
        $"{path}: {string.Join(", ", occurrences.Select(o => $"{o.Id[..8]} {o.Type} {o.Size} {o.Mtime}"))}";

    private static string Name(string path) => path[(path.LastIndexOf('\\') + 1)..];

    private static SnapshotEntryType ContractType(TreeEntryType type) => type switch
    {
        TreeEntryType.Dir => SnapshotEntryType.Dir,
        TreeEntryType.Symlink => SnapshotEntryType.Symlink,
        TreeEntryType.Junction => SnapshotEntryType.Junction,
        _ => SnapshotEntryType.File,
    };

    private static async Task<List<SearchSnapshotsReply>> SearchAsync(ServiceTestHost service, SearchSnapshotsRequest request)
    {
        using var call = service.SnapshotsClient().Search(request, cancellationToken: Ct);
        var replies = new List<SearchSnapshotsReply>();
        await foreach (var reply in call.ResponseStream.ReadAllAsync(Ct))
        {
            replies.Add(reply);
        }

        return replies;
    }

    private static async Task<List<SearchHit>> IndexedSearchAsync(ServiceTestHost service, SearchSnapshotsRequest request)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var replies = await SearchAsync(service, request);
            if (!replies.Any(r => r.IndexBuilding))
            {
                return [.. replies.SelectMany(r => r.Hits)];
            }

            Assert.True(DateTime.UtcNow < deadline, "The snapshots were not indexed in time.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>Lets indexing run until <see cref="Hold"/>, then holds it back until <see cref="Release"/>.</summary>
    private sealed class HoldableIndexingGate : IndexingGate
    {
        private volatile TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HoldableIndexingGate() => _open.SetResult();

        public void Hold() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _open.TrySetResult();

        public override Task WaitAsync(CancellationToken cancellationToken) => _open.Task.WaitAsync(cancellationToken);
    }
}
