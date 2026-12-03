using System.Collections.ObjectModel;
using System.IO.Compression;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Grpc.Core;

using Microsoft.Extensions.Logging;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>
/// Settings' "Create diagnostics bundle" (ADR 0018): the service's bundle (<c>Diagnostics.CreateBundle</c>) plus the
/// app's own logs, listed file by file for the user to see before they save it where they choose.
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    /// <summary>The folder the app's logs go under in the bundle.</summary>
    private const string AppLogsFolder = "app-logs/";

    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly ISaveFilePicker _picker;
    private readonly AppLogs _appLogs;
    private readonly TimeProvider _time;
    private readonly ILogger<DiagnosticsViewModel> _logger;
    private byte[]? _bundle;

    public DiagnosticsViewModel(
        ServiceSession session, IStrings strings, ISaveFilePicker picker, AppLogs appLogs, TimeProvider time, ILogger<DiagnosticsViewModel> logger)
    {
        _session = session;
        _strings = strings;
        _picker = picker;
        _appLogs = appLogs;
        _time = time;
        _logger = logger;
    }

    /// <summary>The files of the bundle made last, in the order they are stored; empty before one is made.</summary>
    public ObservableCollection<string> Files { get; } = [];

    /// <summary>What the bundle holds, where it was saved, or why it could not be made or saved.</summary>
    [ObservableProperty]
    public partial string Status { get; private set; } = string.Empty;

    /// <summary>Asks the service for its bundle, adds the app's logs and lists the files; nothing is saved yet.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task CreateAsync()
    {
        _bundle = null;
        Files.Clear();
        SaveCommand.NotifyCanExecuteChanged();
        if (_session.State != ServiceConnectionState.Connected)
        {
            Status = _strings.Format("Diagnostics_NeedsService", ConnectionText.Title(_strings, _session.State));
            return;
        }

        Status = _strings.Text("Diagnostics_Creating");
        try
        {
            var bundle = await Task.Run(BuildAsync).ConfigureAwait(true);
            _bundle = bundle.Zip;
            foreach (var file in bundle.Files)
            {
                Files.Add(file);
            }

            Status = _strings.Text("Diagnostics_Ready");
        }
        catch (RpcException ex)
        {
            LogCreateFailed(_logger, ex.Status.Detail);
            Status = _strings.Format("Diagnostics_CreateFailed", ServiceText.Of(_strings, ex));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LogCreateFailed(_logger, ex.Message);
            Status = _strings.Format("Diagnostics_CreateFailed", ex.Message);
        }

        SaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Saves the bundle the user has seen where they choose.</summary>
    [RelayCommand(CanExecute = nameof(CanSave), AllowConcurrentExecutions = false)]
    private async Task SaveAsync()
    {
        var bundle = _bundle!;
        var path = await _picker.PickSaveFileAsync($"shadow-backup-diagnostics-{_time.GetLocalNow():yyyyMMdd-HHmmss}.zip").ConfigureAwait(true);
        if (path is null)
        {
            return;
        }

        try
        {
            await File.WriteAllBytesAsync(path, bundle).ConfigureAwait(true);
            Status = _strings.Format("Diagnostics_Saved", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(_logger, path, ex.Message);
            Status = _strings.Format("Diagnostics_SaveFailed", path, ex.Message);
        }
    }

    private bool CanSave() => _bundle is not null;

    /// <summary>The service's zip with the app's log files added under <see cref="AppLogsFolder"/>.</summary>
    private async Task<(byte[] Zip, List<string> Files)> BuildAsync()
    {
        using var zip = new MemoryStream();
        var client = new Contracts.Diagnostics.DiagnosticsClient(_session.Channel);
        using (var call = client.CreateBundle(new CreateBundleRequest()))
        {
            while (await call.ResponseStream.MoveNext(CancellationToken.None).ConfigureAwait(false))
            {
                call.ResponseStream.Current.Data.WriteTo(zip);
            }
        }

        List<string> files;
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Update, leaveOpen: true))
        {
            if (Directory.Exists(_appLogs.Directory))
            {
                foreach (var path in Directory.EnumerateFiles(_appLogs.Directory, "*.log").Order(StringComparer.OrdinalIgnoreCase))
                {
                    // The app's own logger still writes the newest file.
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var target = archive.CreateEntry(AppLogsFolder + Path.GetFileName(path), CompressionLevel.Optimal).Open();
                    await source.CopyToAsync(target).ConfigureAwait(false);
                }
            }

            files = [.. archive.Entries.Select(e => e.FullName)];
        }

        return (zip.ToArray(), files);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not create a diagnostics bundle: {Reason}")]
    private static partial void LogCreateFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save the diagnostics bundle to {Path}: {Reason}")]
    private static partial void LogSaveFailed(ILogger logger, string path, string reason);
}
