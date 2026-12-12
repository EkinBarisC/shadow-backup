using System.Collections.ObjectModel;
using System.ComponentModel;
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
/// app's own logs, listed file by file with its size for the user to see before they save it where they choose. The user
/// can untick any file, the service's included: the app rebuilds the zip without it, so no contract change is needed.
/// </summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    /// <summary>The folder the app's logs go under in the bundle.</summary>
    private const string AppLogsFolder = "app-logs/";

    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IPickers _picker;
    private readonly AppLogs _appLogs;
    private readonly TimeProvider _time;
    private readonly ILogger<DiagnosticsViewModel> _logger;
    private byte[]? _bundle;

    public DiagnosticsViewModel(
        ServiceSession session, IStrings strings, IPickers picker, AppLogs appLogs, TimeProvider time, ILogger<DiagnosticsViewModel> logger)
    {
        _session = session;
        _strings = strings;
        _picker = picker;
        _appLogs = appLogs;
        _time = time;
        _logger = logger;
    }

    /// <summary>The files of the bundle made last, in the order they are stored; empty before one is made.</summary>
    public ObservableCollection<DiagnosticsFile> Files { get; } = [];

    /// <summary>How many ticked files the saved zip will hold and their size ("2 files · about 4.0 KB").</summary>
    [ObservableProperty]
    public partial string TotalText { get; private set; } = string.Empty;

    /// <summary>Whether a bundle has been made and its files are listed.</summary>
    [ObservableProperty]
    public partial bool HasFiles { get; private set; }

    /// <summary>The file name the save picker suggests, set when the bundle is made.</summary>
    [ObservableProperty]
    public partial string FileName { get; private set; } = string.Empty;

    /// <summary>What the bundle holds, where it was saved, or why it could not be made or saved.</summary>
    [ObservableProperty]
    public partial string Status { get; private set; } = string.Empty;

    /// <summary>Asks the service for its bundle, adds the app's logs and lists the files; nothing is saved yet.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task CreateAsync()
    {
        _bundle = null;
        foreach (var file in Files)
        {
            file.PropertyChanged -= OnFileChanged;
        }

        Files.Clear();
        UpdateTotal();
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
            FileName = $"shadow-backup-diagnostics-{_time.GetLocalNow():yyyyMMdd-HHmmss}.zip";
            foreach (var (name, size) in bundle.Files)
            {
                var file = new DiagnosticsFile(name, size, SizeText.Of(_strings, size));
                file.PropertyChanged += OnFileChanged;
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

        UpdateTotal();
    }

    /// <summary>Saves the ticked files of the bundle the user has seen where they choose.</summary>
    [RelayCommand(CanExecute = nameof(CanSave), AllowConcurrentExecutions = false)]
    private async Task SaveAsync()
    {
        var bundle = _bundle!;
        var excluded = Files.Where(f => !f.IsIncluded).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var path = await _picker.PickSaveFileAsync(FileName).ConfigureAwait(true);
        if (path is null)
        {
            return;
        }

        try
        {
            var zip = excluded.Count == 0 ? bundle : await Task.Run(() => Without(bundle, excluded)).ConfigureAwait(true);
            await File.WriteAllBytesAsync(path, zip).ConfigureAwait(true);
            Status = _strings.Format("Diagnostics_Saved", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSaveFailed(_logger, path, ex.Message);
            Status = _strings.Format("Diagnostics_SaveFailed", path, ex.Message);
        }
    }

    private bool CanSave() => _bundle is not null && Files.Any(f => f.IsIncluded);

    private void OnFileChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiagnosticsFile.IsIncluded))
        {
            UpdateTotal();
        }
    }

    private void UpdateTotal()
    {
        HasFiles = Files.Count > 0;
        var included = Files.Where(f => f.IsIncluded).ToList();
        TotalText = HasFiles
            ? _strings.Format(
                included.Count == 1 ? "Diagnostics_Total_One" : "Diagnostics_Total",
                included.Count,
                SizeText.Of(_strings, included.Sum(f => f.Size)))
            : string.Empty;
        SaveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>A copy of <paramref name="bundle"/> without the entries the user unticked.</summary>
    private static byte[] Without(byte[] bundle, HashSet<string> excluded)
    {
        using var zip = new MemoryStream();
        zip.Write(bundle);
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var entry in archive.Entries.Where(e => excluded.Contains(e.FullName)).ToList())
            {
                entry.Delete();
            }
        }

        return zip.ToArray();
    }

    /// <summary>The service's zip with the app's log files added under <see cref="AppLogsFolder"/>.</summary>
    private async Task<(byte[] Zip, List<(string Name, long Size)> Files)> BuildAsync()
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

        List<(string Name, long Size)> files;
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

        }

        // Sizes are only known once the archive is written out.
        var bytes = zip.ToArray();
        using (var written = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        {
            files = [.. written.Entries.Select(e => (e.FullName, e.Length))];
        }

        return (bytes, files);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not create a diagnostics bundle: {Reason}")]
    private static partial void LogCreateFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not save the diagnostics bundle to {Path}: {Reason}")]
    private static partial void LogSaveFailed(ILogger logger, string path, string reason);
}

/// <summary>One file of a diagnostics bundle: its path in the zip, its size, and whether the saved zip holds it.</summary>
public sealed partial class DiagnosticsFile(string name, long size, string sizeText) : ObservableObject
{
    /// <summary>The file's path inside the zip ("app-logs/app-20261203.log").</summary>
    public string Name { get; } = name;

    /// <summary>The file's uncompressed size in bytes.</summary>
    public long Size { get; } = size;

    /// <summary>The size as every screen shows it.</summary>
    public string SizeText { get; } = sizeText;

    /// <summary>Whether the saved zip holds this file; every file is ticked at first.</summary>
    [ObservableProperty]
    public partial bool IsIncluded { get; set; } = true;
}
