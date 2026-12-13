using Grpc.Core;

using ShadowBackup.App.Tests.Harness;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Format;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.App.Tests;

/// <summary>
/// The Restore screen over the real service: the timeline of snapshots grouped by local day, the flattened tree that
/// loads folders through paged Browse, and multi-select restore with each conflict policy, checked by the bytes on disk.
/// </summary>
public sealed class RestoreTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string OtherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private readonly TempDirectory _temp = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string RepositoryPath => _temp.Combine("repo");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_timeline_groups_snapshots_by_local_day_newest_first_and_filters_by_plan()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await service.PlansClient().CreateAsync(
            new CreatePlanRequest { Definition = new PlanDefinition { Name = "Docs", Repository = "laptop", Sources = { source } } }, cancellationToken: Ct);
        var planned = await RedateAsync(
            await RunPlanAsync(service, "Docs"),
            new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 1, 20, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 1, 22, 30, 0, TimeSpan.Zero));
        var manual = await RedateAsync(await BackUpAsync(service, source), new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero));

        await using var app = await StartAppAsync(service);

        // In Istanbul (UTC+3) 22:30 UTC on November 1 is already November 2.
        Assert.Equal(
            [
                "2026-11-03: " + manual[0][..8] + " 13:00",
                "2026-11-02: " + planned[2][..8] + " 01:30",
                "2026-11-01: " + planned[1][..8] + " 23:00, " + planned[0][..8] + " 12:00",
            ],
            await app.OnUi(() => Timeline(app.Restore)));
        // The size is what the backup added: the manual backup found nothing new after the plan's.
        var newest = await app.OnUi(() => app.Restore.Timeline[0].Snapshots[0]);
        var oldest = await app.OnUi(() => app.Restore.Timeline[^1].Snapshots[^1]);
        Assert.Equal("Succeeded", newest.OutcomeText);
        Assert.Equal("0 bytes new", newest.SizeText);
        Assert.Equal("Docs", oldest.PlanName);
        Assert.True(oldest.Size > 0);
        Assert.Matches(@"^\d+(\.\d)? KB new$", oldest.SizeText);
        Assert.Equal(manual[0], (await app.OnUi(() => app.Restore.SelectedSnapshot))?.Id);

        await app.OnUi(() => app.Restore.SelectedPlan = app.Restore.Plans.Single(p => p.Name == "Docs"));
        await app.UntilAsync(() => app.Restore.Timeline.Count == 2, "the timeline shows only the plan's snapshots");
        Assert.Equal(
            [
                "2026-11-02: " + planned[2][..8] + " 01:30",
                "2026-11-01: " + planned[1][..8] + " 23:00, " + planned[0][..8] + " 12:00",
            ],
            await app.OnUi(() => Timeline(app.Restore)));
    }

    [Fact]
    public async Task A_standard_user_sees_only_their_own_snapshots_and_an_administrator_sees_every_one()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        var mine = await BackUpAsync(service, source);
        var theirs = await PlantSnapshotAsync(source, OtherSid);
        var unowned = await PlantSnapshotAsync(source, ownerSid: null);

        await using var app = await StartAppAsync(service);

        var shown = await app.OnUi(() => app.Restore.Timeline.SelectMany(d => d.Snapshots).Select(s => s.Id).Order(StringComparer.Ordinal).ToList());
        Assert.Equal(
            Elevation.IsElevated ? new[] { mine, theirs, unowned }.Order(StringComparer.Ordinal) : [mine],
            shown);
    }

    [Fact]
    public async Task Expanding_a_large_folder_inserts_its_children_a_page_at_a_time_below_it()
    {
        await using var service = await StartServiceAsync();
        var big = _temp.Combine("Big");
        Directory.CreateDirectory(Path.Combine(big, "sub"));
        for (var i = 0; i < 1234; i++)
        {
            File.WriteAllText(Path.Combine(big, $"f{i:0000}.txt"), new string('x', i % 7));
        }

        await BackUpAsync(service, big);
        var expected = Directory.EnumerateFileSystemEntries(big).Select(e => Path.GetFileName(e)!).Order(StringComparer.Ordinal).ToList();
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.OnUi(() => tree.PageSize = 500);
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot's top level is shown");

        var root = await app.OnUi(() => tree.Rows[0]);
        Assert.Equal(("Big", true, 0), (root.Name, root.IsFolder, root.Depth));
        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(root));

        // The first page sits below the folder, one level deeper, followed by a row that loads the next page.
        var rows = await app.OnUi(() => tree.Rows.ToList());
        Assert.Equal(1 + 500 + 1, rows.Count);
        Assert.True(root.IsExpanded);
        Assert.Equal(expected.Take(500), rows.Skip(1).Take(500).Select(r => r.Name));
        Assert.All(rows.Skip(1), r => Assert.Equal(1, r.Depth));
        Assert.True(rows[^1].IsMore);
        var f0006 = rows.Single(r => r.Name == "f0006.txt");
        Assert.Equal((6L, "6 bytes", @"Big\f0006.txt", false), (f0006.Size, f0006.SizeText, f0006.Path, f0006.IsFolder));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(big, "f0006.txt")), f0006.Modified!.Value.UtcDateTime);
        Assert.True(f0006.IsChanged);

        while (await app.OnUi(() => tree.Rows[^1].IsMore))
        {
            await app.OnUi(() => tree.LoadMoreCommand.ExecuteAsync(tree.Rows[^1]));
        }

        Assert.Equal(expected, await app.OnUi(() => tree.Rows.Skip(1).Select(r => r.Name).ToList()));

        // Collapsing takes the children out again.
        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(root));
        Assert.Equal([root], await app.OnUi(() => tree.Rows.ToList()));
        Assert.False(root.IsExpanded);
    }

    [Fact]
    public async Task Switching_snapshots_keeps_the_open_folders_and_the_focused_entry()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "sub", "c.txt"), "gamma");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta, edited");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the newest snapshot is shown");

        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(tree.Rows[0]));
        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(tree.Rows.Single(r => r.Name == "sub")));
        await app.OnUi(() => tree.FocusedRow = tree.Rows.Single(r => r.Name == "c.txt"));
        Assert.Equal(
            [@"Documents", @"Documents\a.txt", @"Documents\sub", @"Documents\sub\b.txt *", @"Documents\sub\c.txt *"],
            await app.OnUi(() => Shape(tree)));

        // The older snapshot has no c.txt: the same folders open and the focus goes to its folder.
        await app.OnUi(() => app.Restore.SelectedSnapshot = app.Restore.Timeline.SelectMany(d => d.Snapshots).Last());
        await app.UntilAsync(() => !tree.IsLoading && tree.Rows.Count == 4, "the older snapshot is shown");
        Assert.Equal(
            [@"Documents", @"Documents\a.txt *", @"Documents\sub", @"Documents\sub\b.txt *"],
            await app.OnUi(() => Shape(tree)));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal(@"Documents", await app.OnUi(() => tree.CurrentFolder));

        await app.OnUi(() => tree.FocusedRow = tree.Rows.Single(r => r.Name == "b.txt"));
        await app.OnUi(() => app.Restore.SelectedSnapshot = app.Restore.Timeline.SelectMany(d => d.Snapshots).First());
        await app.UntilAsync(() => !tree.IsLoading && tree.Rows.Count == 5, "the newer snapshot is shown again");
        Assert.Equal(@"Documents\sub\b.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal(@"Documents\sub", await app.OnUi(() => tree.CurrentFolder));
    }

    [Fact]
    public async Task The_footer_says_how_many_items_are_selected()
    {
        await using var service = await StartServiceAsync();
        await BackUpAsync(service, CreateSource("Documents"));
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot is shown");
        Assert.Equal("No items selected", await app.OnUi(() => tree.SelectionText));

        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(tree.Rows.Single(r => r.Name == "a.txt")));
        Assert.Equal("1 item selected", await app.OnUi(() => tree.SelectionText));

        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(tree.Rows[0]));
        Assert.Equal("3 items selected", await app.OnUi(() => tree.SelectionText));
    }

    [Fact]
    public async Task The_tree_answers_the_keyboard_like_a_tree()
    {
        await using var service = await StartServiceAsync();
        await BackUpAsync(service, CreateSource("Documents"));
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot is shown");
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);

        // Right opens a closed folder, then moves into it; Down and Up move; End and Home jump.
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        Assert.Equal(3, await app.OnUi(() => tree.Rows.Count));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        Assert.Equal(@"Documents\a.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.MoveDownCommand.Execute(null));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        await app.OnUi(() => tree.MoveToLastCommand.Execute(null));
        Assert.Equal(@"Documents\sub\b.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.MoveDownCommand.Execute(null));
        Assert.Equal(@"Documents\sub\b.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);

        // Space checks; Left moves to the folder, then closes it.
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        Assert.Equal([@"Documents\sub\b.txt"], await app.OnUi(() => tree.CheckedPaths));
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal([@"Documents", @"Documents\a.txt", @"Documents\sub"], await app.OnUi(() => tree.Rows.Select(r => r.Path).ToList()));

        // A checked folder stands for all of it.
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        await app.OnUi(() => tree.MoveToFirstCommand.Execute(null));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);
        await app.OnUi(() => tree.MoveUpCommand.Execute(null));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal([@"Documents\sub"], await app.OnUi(() => tree.CheckedPaths));
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        Assert.Equal(["Documents"], await app.OnUi(() => tree.CheckedPaths));
        Assert.Equal(3, await app.OnUi(() => tree.CheckedCount));
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal(["Documents"], await app.OnUi(() => tree.Rows.Select(r => r.Path).ToList()));
    }

    [Fact]
    public async Task The_tree_keyboard_leaves_files_and_the_top_level_alone_and_loads_more_rows_it_moves_onto()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        File.WriteAllText(Path.Combine(source, "c.txt"), "gamma");
        File.WriteAllText(Path.Combine(source, "d.txt"), "delta");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.OnUi(() => tree.PageSize = 2);
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot is shown");

        // Left on a closed top-level folder has nowhere to go.
        await app.OnUi(() => tree.CollapseCommand.Execute(null));
        Assert.Equal(["Documents"], await app.OnUi(() => tree.Rows.Select(r => r.Path).ToList()));
        Assert.Equal("Documents", (await app.OnUi(() => tree.FocusedRow))?.Path);

        // Right opens one page; Right again moves onto the first entry; Right on a file does nothing.
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        Assert.Equal(["Documents", @"Documents\a.txt", @"Documents\c.txt", "+"], await app.OnUi(() => Paged(tree)));
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        Assert.Equal(@"Documents\a.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);
        Assert.Equal(4, await app.OnUi(() => tree.Rows.Count));

        // Space on the "more" row checks nothing.
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(tree.Rows[^1]));
        Assert.Equal(0, await app.OnUi(() => tree.CheckedCount));

        // Moving onto the "more" row loads the next page in its place and the focus lands on the first new entry.
        await app.OnUi(() => tree.MoveToLastCommand.Execute(null));
        await app.UntilAsync(() => tree.Rows.All(r => !r.IsMore), "the next page is loaded");
        Assert.Equal(["Documents", @"Documents\a.txt", @"Documents\c.txt", @"Documents\d.txt", @"Documents\sub"], await app.OnUi(() => Paged(tree)));
        Assert.Equal(@"Documents\d.txt", (await app.OnUi(() => tree.FocusedRow))?.Path);

        // Enter opens and closes a folder and keeps the focus on it.
        await app.OnUi(() => tree.MoveDownCommand.Execute(null));
        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(null));
        Assert.Equal(@"Documents\sub\b.txt", await app.OnUi(() => tree.Rows[^1].Path));
        await app.OnUi(() => tree.ToggleExpandedCommand.ExecuteAsync(null));
        Assert.Equal(@"Documents\sub", await app.OnUi(() => tree.Rows[^1].Path));
        Assert.Equal(@"Documents\sub", (await app.OnUi(() => tree.FocusedRow))?.Path);
    }

    [Fact]
    public async Task Each_tree_row_tells_Narrator_its_name_kind_state_size_and_date_and_says_when_its_state_changes()
    {
        await using var service = await StartServiceAsync();
        await BackUpAsync(service, CreateSource("Documents"));
        await using var app = await StartAppAsync(service);
        var tree = app.Restore.Tree;
        await app.UntilAsync(() => tree.Rows.Count == 1 && !tree.IsLoading, "the snapshot is shown");
        var folder = await app.OnUi(() => tree.Rows[0]);
        var announced = new List<string?>();
        folder.PropertyChanged += (_, e) => announced.Add(e.PropertyName);

        Assert.Equal($"Documents, Folder, Collapsed, {folder.ModifiedText}", await app.OnUi(() => folder.AccessibleName));
        await app.OnUi(() => tree.ExpandCommand.ExecuteAsync(null));
        await app.OnUi(() => tree.ToggleCheckedCommand.Execute(null));
        Assert.Equal($"Documents, Folder, Expanded, Checked, {folder.ModifiedText}", await app.OnUi(() => folder.AccessibleName));
        Assert.Contains(nameof(TreeRow.AccessibleName), announced);

        // A file: no expand state; changed (new in the first snapshot), its size and its date as the row shows them.
        var file = await app.OnUi(() => tree.Rows.Single(r => r.Name == "a.txt"));
        Assert.Equal($"a.txt, File, Checked, Changed, 5 bytes, {file.ModifiedText}", await app.OnUi(() => file.AccessibleName));
        Assert.NotEmpty(file.ModifiedText);
        Assert.NotEmpty(folder.ModifiedText);
    }

    [Theory]
    [InlineData(RestoreConflictPolicy.KeepBoth)]
    [InlineData(RestoreConflictPolicy.Skip)]
    [InlineData(RestoreConflictPolicy.Overwrite)]
    public async Task Restoring_several_items_to_another_folder_applies_the_conflict_policy(RestoreConflictPolicy policy)
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        File.WriteAllText(Path.Combine(source, "c.txt"), "gamma");
        await BackUpAsync(service, source);
        var target = _temp.Combine("restored");
        Directory.CreateDirectory(Path.Combine(target, "Documents"));
        File.WriteAllText(Path.Combine(target, "Documents", "a.txt"), "local");
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        Assert.Equal(RestoreConflictPolicy.KeepBoth, await app.OnUi(() => restore.SelectedConflict.Policy));
        Assert.False(await app.OnUi(() => restore.RestoreCommand.CanExecute(null)));

        // a.txt and the sub folder, not c.txt; into a folder the user picks.
        await app.OnUi(() => restore.Tree.ToggleExpandedCommand.ExecuteAsync(restore.Tree.Rows[0]));
        await app.OnUi(() =>
        {
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows.Single(r => r.Name == "a.txt"));
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows.Single(r => r.Name == "sub"));
            restore.SelectedConflict = restore.ConflictChoices.Single(c => c.Policy == policy);
            restore.RestoreToOriginalLocation = false;
        });
        Assert.False(await app.OnUi(() => restore.RestoreCommand.CanExecute(null)));
        app.Pickers.NextFolders.Enqueue(target);
        await app.OnUi(() => restore.PickTargetFolderCommand.ExecuteAsync(null));
        Assert.Equal(target, await app.OnUi(() => restore.TargetFolder));
        await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));

        Assert.False(await app.OnUi(() => restore.IsRestoring));
        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal(1.0, await app.OnUi(() => restore.Progress));
        Assert.Equal(
            policy switch
            {
                RestoreConflictPolicy.KeepBoth => ["a (1).txt=alpha", "a.txt=local", @"sub\b.txt=beta"],
                RestoreConflictPolicy.Skip => ["a.txt=local", @"sub\b.txt=beta"],
                _ => ["a.txt=alpha", @"sub\b.txt=beta"],
            },
            Files(Path.Combine(target, "Documents")));
        Assert.Equal(
            policy == RestoreConflictPolicy.Skip
                ? $"Restored 1 file (4 bytes) to {target}. 1 file already there was skipped."
                : $"Restored 2 files (9 bytes) to {target}.",
            await app.OnUi(() => restore.Summary));
        Assert.Equal(
            policy == RestoreConflictPolicy.KeepBoth ? (1L, 0L) : policy == RestoreConflictPolicy.Skip ? (0L, 1L) : (0L, 0L),
            await app.OnUi(() => (restore.KeptBothCount, restore.SkippedCount)));

        await app.OnUi(() => restore.OpenRestoredFolderCommand.Execute(null));
        Assert.Equal([target], app.Launcher.Opened);
    }

    [Fact]
    public async Task Restoring_to_the_original_location_keeps_both_by_default()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta, edited");
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        Assert.True(await app.OnUi(() => restore.RestoreToOriginalLocation));

        await app.OnUi(() => restore.Tree.ToggleExpandedCommand.ExecuteAsync(restore.Tree.Rows[0]));
        await app.OnUi(() => restore.Tree.ToggleExpandedCommand.ExecuteAsync(restore.Tree.Rows.Single(r => r.Name == "sub")));
        await app.OnUi(() => restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows.Single(r => r.Name == "b.txt")));
        await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal(["a.txt=alpha", @"sub\b (1).txt=beta", @"sub\b.txt=beta, edited"], Files(source));
        Assert.Equal("1 file restored", await app.OnUi(() => restore.ResultHeadline));
        Assert.Equal((1L, 0L, true), await app.OnUi(() => (restore.KeptBothCount, restore.SkippedCount, restore.HasKeptBoth)));
        Assert.Equal(
            "1 file was already there, so the restored copy was written alongside it under a new name, such as name (1).ext.",
            await app.OnUi(() => restore.KeptBothText));
        await app.OnUi(() => restore.OpenRestoredFolderCommand.Execute(null));
        Assert.Equal([Path.Combine(source, "sub")], app.Launcher.Opened);
    }

    [Fact]
    public async Task Each_item_ends_done_and_Show_in_folder_opens_Explorer_at_it()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        await app.OnUi(() => restore.Tree.ToggleExpandedCommand.ExecuteAsync(restore.Tree.Rows[0]));
        await app.OnUi(() =>
        {
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows.Single(r => r.Name == "a.txt"));
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows.Single(r => r.Name == "sub"));
        });
        Assert.True(await app.OnUi(() => restore.IsBrowsing));

        await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal("Restoring 2 items", await app.OnUi(() => restore.RestoringTitle));
        Assert.True(await app.OnUi(() => restore.IsKeepingBoth));
        Assert.Equal(
            [@"Documents\a.txt: Done", @"Documents\sub: Done"],
            await app.OnUi(() => restore.Items.Select(i => $"{i.Path}: {i.StateText}").ToList()));
        Assert.Equal("2 done · 0 in progress · 0 queued", await app.OnUi(() => restore.ItemsSummary));
        Assert.Equal("2 files restored", await app.OnUi(() => restore.ResultHeadline));
        Assert.False(await app.OnUi(() => restore.IsBrowsing));

        await app.OnUi(() => restore.Items[1].ShowInFolderCommand.Execute(null));
        Assert.Equal([Path.Combine(source, "sub")], app.Launcher.Shown);

        // "Restore other files" goes back to the snapshots.
        await app.OnUi(() => restore.CloseResultCommand.Execute(null));
        Assert.True(await app.OnUi(() => restore.IsBrowsing));
    }

    [Fact]
    public async Task A_file_held_open_is_skipped_with_its_reason_and_Try_again_restores_it_once_it_is_released()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "local a");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "local b");
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        await app.OnUi(() =>
        {
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]);
            restore.SelectedConflict = restore.ConflictChoices.Single(c => c.Policy == RestoreConflictPolicy.Overwrite);
        });

        // Another app holds b.txt open: the rest is restored, b.txt is listed with why.
        var held = new FileStream(Path.Combine(source, "sub", "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));
        }
        finally
        {
            await held.DisposeAsync();
        }

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.True(await app.OnUi(() => restore.HasResult));
        // In use is its own count: the headline does not call it skipped.
        Assert.Equal("1 file restored, 1 in use", await app.OnUi(() => restore.ResultHeadline));
        Assert.Equal((1L, 0L, 1L), await app.OnUi(() => (restore.RestoredCount, restore.SkippedCount, restore.InUseCount)));
        Assert.True(await app.OnUi(() => restore.HasInUse));

        // In use is not the conflict policy's skip: the summary does not call it a file already there that was skipped.
        Assert.DoesNotContain("skipped", await app.OnUi(() => restore.Summary), StringComparison.Ordinal);
        var skipped = Assert.Single(await app.OnUi(() => restore.SkippedFiles.ToList()));
        Assert.Equal(Path.Combine(source, "sub", "b.txt"), skipped.FullPath);
        Assert.Equal("The file is in use and couldn't be written.", skipped.Reason);
        Assert.Equal(["a.txt=alpha", @"sub\b.txt=local b"], Files(source));

        await app.OnUi(() => skipped.TryAgainCommand.ExecuteAsync(null));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Empty(await app.OnUi(() => restore.SkippedFiles.ToList()));
        Assert.Equal("2 files restored", await app.OnUi(() => restore.ResultHeadline));
        Assert.Equal((0L, 0L), await app.OnUi(() => (restore.SkippedCount, restore.InUseCount)));
        Assert.False(await app.OnUi(() => restore.HasInUse));
        Assert.Equal(["a.txt=alpha", @"sub\b.txt=beta"], Files(source));
    }

    [Fact]
    public async Task Try_again_restores_with_the_options_of_the_original_restore_even_after_they_changed()
    {
        var asked = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        await using var service = await ServiceTestHost.StartAsync(services =>
        {
            ServiceTestHost.ReadLive(services);
            RestoreOptionsRecorder.Install(services, asked);
        });
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading && restore.CanRestoreSecurityDescriptors, "the snapshot is shown");
        await app.OnUi(() =>
        {
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]);
            restore.SelectedConflict = restore.ConflictChoices.Single(c => c.Policy == RestoreConflictPolicy.Overwrite);
            restore.RestoreSecurityDescriptors = true;
        });
        var held = new FileStream(Path.Combine(source, "sub", "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));
        }
        finally
        {
            await held.DisposeAsync();
        }

        var skipped = Assert.Single(await app.OnUi(() => restore.SkippedFiles.ToList()));

        // The user turns the option off before Try again: the retry is still the restore they started.
        await app.OnUi(() => restore.RestoreSecurityDescriptors = false);
        await app.OnUi(() => skipped.TryAgainCommand.ExecuteAsync(null));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal([true, true], asked.ToList());
        Assert.Equal(["a.txt=alpha", @"sub\b.txt=beta"], Files(source));
    }

    [Fact]
    public async Task Only_an_administrator_has_the_option_to_restore_permissions()
    {
        await using var service = await StartServiceAsync();
        var source = CreateSource("Documents");
        await BackUpAsync(service, source);
        var target = _temp.Combine("restored");
        await using var app = await StartAppAsync(service);
        var restore = app.Restore;
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");

        Assert.Equal(Elevation.IsElevated, await app.OnUi(() => restore.CanRestoreSecurityDescriptors));
        await app.OnUi(() =>
        {
            restore.RestoreSecurityDescriptors = true;
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]);
            restore.RestoreToOriginalLocation = false;
            restore.TargetFolder = target;
        });
        Assert.Equal(Elevation.IsElevated, await app.OnUi(() => restore.RestoreSecurityDescriptors));

        // A standard user's restore never asks for what the service would refuse.
        await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));
        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal(["a.txt=alpha", @"sub\b.txt=beta"], Files(Path.Combine(target, "Documents")));
    }

    [Fact]
    public async Task A_repository_attached_while_the_app_runs_can_be_browsed_and_restored_from()
    {
        var source = CreateSource("Documents");
        await using (var old = await StartServiceAsync())
        {
            await BackUpAsync(old, source);
        }

        // Another PC: a new service that has never seen the repository, with the app already running.
        await using var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await using var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        var restore = app.Restore;
        await app.UntilAsync(() => !restore.IsLoadingTimeline, "the app has read that there is no repository");
        Assert.Empty(await app.OnUi(() => restore.Repositories.ToList()));
        await service.RepositoriesClient().AddAsync(new AddRepositoryRequest { Path = RepositoryPath, Name = "old disk", Password = Password }, cancellationToken: Ct);

        await app.OnUi(() => restore.RefreshCommand.ExecuteAsync(null));
        Assert.Equal("old disk", (await app.OnUi(() => restore.SelectedRepository))?.Title);
        await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
        await app.OnUi(() => restore.Tree.ToggleExpandedCommand.ExecuteAsync(restore.Tree.Rows[0]));
        Assert.Equal([@"Documents", @"Documents\a.txt", @"Documents\sub"], await app.OnUi(() => restore.Tree.Rows.Select(r => r.Path).ToList()));

        var target = _temp.Combine("recovered");
        await app.OnUi(() =>
        {
            restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]);
            restore.RestoreToOriginalLocation = false;
            restore.TargetFolder = target;
        });
        await app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));

        Assert.Equal(string.Empty, await app.OnUi(() => restore.Error));
        Assert.Equal(["a.txt=alpha", @"sub\b.txt=beta"], Files(Path.Combine(target, "Documents")));
    }

    [Fact]
    public async Task A_slow_restore_says_about_how_long_is_left_once_it_can_tell_and_nothing_after_it_ends()
    {
        await using var held = await HeldRestore.StartAsync(_temp);
        var (app, restore) = (held.App, held.App.Restore);

        // Held at marked.txt with no time passed: progress, but no estimate yet.
        Assert.NotEqual(string.Empty, await app.OnUi(() => restore.ProgressDetail));
        Assert.Equal(string.Empty, await app.OnUi(() => restore.TimeLeftText));

        // 100 KB in 20 s, with 1 MB to go.
        held.Clock.Advance(TimeSpan.FromSeconds(20));
        await app.UntilAsync(() => restore.TimeLeftText.Length > 0, "the restore says how long is left");
        Assert.Equal("about 3 minutes left", await app.OnUi(() => restore.TimeLeftText));

        await held.FinishAsync();
        Assert.True(await app.OnUi(() => restore.HasResult));
        Assert.Equal(string.Empty, await app.OnUi(() => restore.TimeLeftText));
    }

    /// <summary>Every file under <paramref name="folder"/> as "relative path=content", sorted.</summary>
    private static List<string> Files(string folder) =>
        [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => $"{Path.GetRelativePath(folder, f)}={File.ReadAllText(f)}")
            .Order(StringComparer.Ordinal)];

    private static List<string> Shape(SnapshotTree tree) => [.. tree.Rows.Select(r => r.Path + (r.IsChanged ? " *" : string.Empty))];

    /// <summary>The rows' paths, with "+" for a row that loads more.</summary>
    private static List<string> Paged(SnapshotTree tree) => [.. tree.Rows.Select(r => r.IsMore ? "+" : r.Path)];

    private static List<string> Timeline(RestoreViewModel restore) =>
        [.. restore.Timeline.Select(day => $"{day.Date:yyyy-MM-dd}: " + string.Join(", ", day.Snapshots.Select(s => $"{s.Id[..8]} {s.Time:HH:mm}")))];

    private static async Task<TestApp> StartAppAsync(ServiceTestHost service)
    {
        var app = await TestApp.StartAsync(service);
        await app.UntilStateAsync(ServiceConnectionState.Connected);
        await app.UntilAsync(() => app.Restore.SelectedRepository is not null && !app.Restore.IsLoadingTimeline, "the timeline is loaded");
        return app;
    }

    private async Task<ServiceTestHost> StartServiceAsync()
    {
        var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLive);
        await service.RegisterRepositoryAsync(RepositoryPath, "laptop", Password);
        return service;
    }

    private static async Task<string> BackUpAsync(ServiceTestHost service, string source)
    {
        using var call = service.RunsClient().Backup(new StartBackupRequest { Repository = "laptop", Sources = { source } }, cancellationToken: Ct);
        return await EndedSnapshotAsync(call.ResponseStream);
    }

    private static async Task<string> RunPlanAsync(ServiceTestHost service, string plan)
    {
        using var call = service.PlansClient().Run(new RunPlanRequest { Plan = plan }, cancellationToken: Ct);
        return await EndedSnapshotAsync(call.ResponseStream);
    }

    private static async Task<string> EndedSnapshotAsync(IAsyncStreamReader<RunEvent> events)
    {
        RunInfo? ended = null;
        await foreach (var e in events.ReadAllAsync(Ct))
        {
            if (e.EventCase == RunEvent.EventOneofCase.Ended)
            {
                ended = e.Ended;
            }
        }

        Assert.True(ended is { SnapshotId.Length: > 0 }, $"The backup ended {ended?.Status}: {ended?.Error}");
        return ended!.SnapshotId;
    }

    /// <summary>Replaces snapshot <paramref name="id"/> with copies taken at <paramref name="times"/>; their IDs, in that order.</summary>
    private async Task<string[]> RedateAsync(string id, params DateTimeOffset[] times)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        var store = new SnapshotStore(repository.Backend, repository.Keys);
        var template = await store.ReadAsync(id, Ct);
        var ids = new string[times.Length];
        for (var i = 0; i < times.Length; i++)
        {
            ids[i] = await store.WriteAsync(template with { Time = times[i] }, Ct);
        }

        await repository.Backend.DeleteAsync(RepositoryLayout.SnapshotName(id), Ct);
        return ids;
    }

    /// <summary>A snapshot of <paramref name="source"/> owned by <paramref name="ownerSid"/> (or unowned), written directly into the repository.</summary>
    private async Task<string> PlantSnapshotAsync(string source, string? ownerSid)
    {
        using var repository = await Repository.OpenAsync(new LocalFileSystemBackend(RepositoryPath), Credential.FromPassword(Password), Ct);
        repository.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
        var result = await repository.BackupAsync(new BackupRequest([source]) { OwnerSid = ownerSid, ForceReread = true }, Ct);
        return result.SnapshotId ?? throw new InvalidOperationException($"The planted backup ended {result.Outcome}: {result.Error}");
    }

    private string CreateSource(string name)
    {
        var source = _temp.Combine(name);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(source, "sub", "b.txt"), "beta");
        return source;
    }
}
