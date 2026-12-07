using System.Collections.ObjectModel;
using System.Text;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>One warning of a run.</summary>
/// <param name="Path">The affected path; empty when the warning is about the run as a whole.</param>
/// <param name="Message">What went wrong, as the service recorded it.</param>
public sealed record RunWarningRow(string Path, string Message);

/// <summary>
/// One run's details: its summary, error and warnings (a page at a time, searchable), copy and export of the warnings,
/// and, for a run in progress, its live progress until it ends.
/// </summary>
public sealed partial class RunDetailsViewModel : ObservableObject, IDisposable
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IClipboard _clipboard;
    private readonly IPickers _saveFilePicker;
    private readonly string _runId;

    // Each load of the first page of warnings starts a new generation; replies of older ones are dropped.
    private int _generation;
    private string _nextWarningPageToken = string.Empty;
    private Task? _loadingMore;
    private readonly CancellationTokenSource _closing = new();

    internal RunDetailsViewModel(ServiceSession session, IStrings strings, IClipboard clipboard, IPickers saveFilePicker, string runId)
    {
        _session = session;
        _strings = strings;
        _clipboard = clipboard;
        _saveFilePicker = saveFilePicker;
        _runId = runId;
    }

    /// <summary>How many warnings one page holds.</summary>
    public int WarningPageSize { get; set; } = 200;

    /// <summary>The run, in words; <see langword="null"/> until it is loaded.</summary>
    [ObservableProperty]
    public partial RunRow Run { get; private set; } = null!;

    /// <summary>Why it Failed or was Interrupted (or why it was Skipped); empty otherwise.</summary>
    [ObservableProperty]
    public partial string Error { get; private set; } = string.Empty;

    /// <summary>How many warnings the run recorded, in words.</summary>
    [ObservableProperty]
    public partial string WarningCount { get; private set; } = string.Empty;

    /// <summary>The warnings loaded so far that match <see cref="WarningSearch"/>, in the order they were recorded.</summary>
    public ObservableCollection<RunWarningRow> Warnings { get; } = [];

    /// <summary>Only warnings whose path or message contains this text, ignoring case; empty for all.</summary>
    [ObservableProperty]
    public partial string WarningSearch { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMoreWarnings { get; private set; }

    [ObservableProperty]
    public partial bool IsLoadingWarnings { get; private set; }

    /// <summary>Why the run could not be read; empty when it could.</summary>
    [ObservableProperty]
    public partial string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>What the last export did, in words; empty before one, and after a cancelled one.</summary>
    [ObservableProperty]
    public partial string ExportResult { get; private set; } = string.Empty;

    /// <summary>
    /// Copies every warning that matches <see cref="WarningSearch"/> (not only those loaded) to the clipboard, one per
    /// line, path and message separated by a tab, so they paste into a spreadsheet as two columns.
    /// </summary>
    [RelayCommand]
    public async Task CopyWarningsAsync()
    {
        var warnings = await AllMatchingWarningsAsync().ConfigureAwait(true);
        if (warnings is null)
        {
            return;
        }

        var text = new StringBuilder();
        foreach (var warning in warnings)
        {
            text.Append(warning.Path.Length > 0 ? warning.Path + "\t" + warning.Message : warning.Message).Append("\r\n");
        }

        _clipboard.SetText(text.ToString());
    }

    /// <summary>Saves every warning that matches <see cref="WarningSearch"/> as a CSV file (path, message) where the user picks.</summary>
    [RelayCommand]
    public async Task ExportWarningsAsync()
    {
        ExportResult = string.Empty;
        var path = await _saveFilePicker.PickSaveFileAsync($"warnings-{_runId[..Math.Min(8, _runId.Length)]}.csv").ConfigureAwait(true);
        if (path is null)
        {
            return;
        }

        var warnings = await AllMatchingWarningsAsync().ConfigureAwait(true);
        if (warnings is null)
        {
            return;
        }

        var csv = new StringBuilder();
        csv.Append(Csv(_strings.Text("RunDetails_CsvPath"))).Append(',').Append(Csv(_strings.Text("RunDetails_CsvMessage"))).Append("\r\n");
        foreach (var warning in warnings)
        {
            csv.Append(Csv(warning.Path)).Append(',').Append(Csv(warning.Message)).Append("\r\n");
        }

        try
        {
            // UTF-8 with a byte order mark, so spreadsheet apps read non-ASCII paths right.
            await Task.Run(() => File.WriteAllTextAsync(path, csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))).ConfigureAwait(true);
            ExportResult = warnings.Count == 1
                ? _strings.Format("RunDetails_ExportedOne", path)
                : _strings.Format("RunDetails_Exported", warnings.Count, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExportResult = _strings.Format("RunDetails_ExportFailed", ex.Message);
        }
    }

    /// <summary>A CSV field: quoted when it holds a comma, a quote or a line break (RFC 4180).</summary>
    private static string Csv(string field) =>
        field.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : field;

    /// <summary>Every warning that matches the search, from the service; <see langword="null"/> (with <see cref="ErrorMessage"/>) when it cannot be read.</summary>
    private async Task<IReadOnlyList<Contracts.RunWarning>?> AllMatchingWarningsAsync()
    {
        try
        {
            var reply = await GetAsync(string.Empty, WarningSearch, limit: 0).ConfigureAwait(true);
            return reply.Warnings;
        }
        catch (RpcException ex)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
            return null;
        }
    }

    /// <summary>Whether the run is in progress: the details follow it live (<see cref="Progress"/>) until it ends.</summary>
    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    /// <summary>A run in progress's latest progress, in words; empty before the first report and once it ended.</summary>
    [ObservableProperty]
    public partial string Progress { get; private set; } = string.Empty;

    /// <summary>The file a run in progress is working on; empty when not known.</summary>
    [ObservableProperty]
    public partial string CurrentPath { get; private set; } = string.Empty;

    /// <summary>Raised on the UI thread when a run these details followed ends, with how it ended.</summary>
    public event EventHandler<RunRow>? Ended;

    /// <summary>Loads the run and the first page of its warnings; a run in progress is then followed until it ends.</summary>
    internal async Task LoadAsync()
    {
        await ReloadWarningsAsync().ConfigureAwait(true);
        if (Run is { IsRunning: true })
        {
            _ = FollowAsync(_closing.Token);
        }
    }

    /// <summary>Stops following the run (the run goes on in the service).</summary>
    public void Dispose()
    {
        _closing.Cancel();
        _closing.Dispose();
    }

    /// <summary>Follows the run in progress through <c>Runs.Attach</c>: its progress, then how it ended.</summary>
    private async Task FollowAsync(CancellationToken cancellationToken)
    {
        IsRunning = true;
        try
        {
            using var call = new Contracts.Runs.RunsClient(_session.Channel).Attach(new AttachRunRequest { RunId = Run.Id }, cancellationToken: cancellationToken);
            await foreach (var e in call.ResponseStream.ReadAllAsync(cancellationToken).ConfigureAwait(true))
            {
                switch (e.EventCase)
                {
                    case RunEvent.EventOneofCase.Progress:
                        Progress = _strings.Format("RunDetails_BackupProgress", e.Progress.Files, SizeText.Of(_strings, e.Progress.BytesRead));
                        CurrentPath = e.Progress.CurrentPath;
                        break;
                    case RunEvent.EventOneofCase.RestoreProgress:
                        var restore = e.RestoreProgress;
                        Progress = _strings.Format(
                            "RunDetails_RestoreProgress",
                            restore.FilesDone,
                            restore.FilesTotal,
                            SizeText.Of(_strings, restore.BytesDone),
                            SizeText.Of(_strings, restore.BytesTotal));
                        CurrentPath = restore.CurrentPath;
                        break;
                    case RunEvent.EventOneofCase.Ended:
                        Show(e.Ended);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (RpcException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (RpcException ex)
        {
            // The service went away mid-run; the details below show how history recorded it.
            ErrorMessage = ServiceText.Of(_strings, ex);
        }

        Progress = string.Empty;
        CurrentPath = string.Empty;

        // The warnings are recorded when the run ends: show them as history has them. IsRunning changes last, once
        // everything else shows how the run ended.
        await ReloadWarningsAsync().ConfigureAwait(true);
        Ended?.Invoke(this, Run);
        IsRunning = false;
    }

    /// <summary>Loads the next page of warnings, as the list scrolls to its end.</summary>
    public Task LoadMoreWarningsAsync()
    {
        if (_loadingMore is { IsCompleted: false } loading)
        {
            return loading;
        }

        if (!HasMoreWarnings || IsLoadingWarnings)
        {
            return Task.CompletedTask;
        }

        return _loadingMore = LoadWarningsAsync(_generation, _nextWarningPageToken);
    }

    partial void OnWarningSearchChanged(string value) => _ = ReloadWarningsAsync();

    private async Task ReloadWarningsAsync()
    {
        var generation = ++_generation;
        _loadingMore = null;
        await LoadWarningsAsync(generation, string.Empty).ConfigureAwait(true);
    }

    private async Task LoadWarningsAsync(int generation, string pageToken)
    {
        IsLoadingWarnings = true;
        try
        {
            var reply = await GetAsync(pageToken, WarningSearch, (uint)Math.Max(1, WarningPageSize)).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            if (pageToken.Length == 0)
            {
                Warnings.Clear();
            }

            Show(reply.Run);
            foreach (var warning in reply.Warnings)
            {
                Warnings.Add(new RunWarningRow(warning.Path, ServiceText.Of(_strings, warning)));
            }

            _nextWarningPageToken = reply.NextWarningPageToken;
            HasMoreWarnings = reply.NextWarningPageToken.Length > 0;
            ErrorMessage = string.Empty;
        }
        catch (RpcException ex) when (generation == _generation)
        {
            ErrorMessage = ServiceText.Of(_strings, ex);
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoadingWarnings = false;
            }
        }
    }

    private async Task<GetRunReply> GetAsync(string pageToken, string search, uint limit) =>
        await new Contracts.Runs.RunsClient(_session.Channel).GetAsync(new GetRunRequest
        {
            RunId = _runId,
            WarningLimit = limit,
            WarningPageToken = pageToken,
            WarningFilter = search,
        }).ResponseAsync.ConfigureAwait(true);

    private void Show(RunInfo run)
    {
        Run = new RunRow(run, _strings, DateTimeOffset.UtcNow);
        Error = ServiceText.ErrorOf(_strings, run);
        WarningCount = run.WarningCount switch
        {
            0 => _strings.Text("RunDetails_NoWarnings"),
            1 => _strings.Text("RunDetails_OneWarning"),
            var count => _strings.Format("RunDetails_Warnings", count),
        };
    }
}
