using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;

using ShadowBackup.App.Services;
using ShadowBackup.App.Shell;
using ShadowBackup.Contracts;

namespace ShadowBackup.App.ViewModels;

/// <summary>Activity: the run history, newest first, filtered and loaded a page at a time, and a run's details.</summary>
public sealed partial class ActivityViewModel : ObservableObject
{
    private readonly ServiceSession _session;
    private readonly IStrings _strings;
    private readonly IClipboard _clipboard;
    private readonly IPickers _pickers;

    public ActivityViewModel(ServiceSession session, IStrings strings, IClipboard clipboard, IPickers pickers)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(strings);
        _session = session;
        _strings = strings;
        _clipboard = clipboard;
        _pickers = pickers;
    }

    /// <summary>The runs loaded so far, newest first.</summary>
    public ObservableCollection<RunRow> Runs { get; } = [];

    /// <summary>Loads the history again from its newest run.</summary>
    public async Task RefreshAsync()
    {
        var reply = await new Contracts.Runs.RunsClient(_session.Channel).ListAsync(new ListRunsRequest());
        Runs.Clear();
        var now = DateTimeOffset.UtcNow;
        foreach (var run in reply.Runs)
        {
            Runs.Add(new RunRow(run, _strings, now));
        }
    }
}
