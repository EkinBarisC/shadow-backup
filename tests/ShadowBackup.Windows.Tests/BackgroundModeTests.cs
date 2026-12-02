using ShadowBackup.Windows;

namespace ShadowBackup.Windows.Tests;

/// <summary>Background priority follows a flow of async work across threads, and only that flow.</summary>
public sealed class BackgroundModeTests
{
    [Fact]
    public async Task A_background_flow_runs_in_background_mode_on_every_thread_it_continues_on_and_the_rest_does_not()
    {
        var (atStart, afterYield, inStage, afterDelay) = await BackgroundWorkAsync();
        var afterwards = await Task.Run(() => BackgroundMode.IsCurrentThreadInBackground, TestContext.Current.CancellationToken);

        Assert.True(atStart);
        Assert.True(afterYield);
        Assert.True(inStage);
        Assert.True(afterDelay);
        Assert.False(BackgroundMode.IsCurrentThreadInBackground);
        Assert.False(BackgroundMode.IsRequested);
        Assert.False(afterwards);
    }

    [Fact]
    public async Task Work_running_beside_a_background_flow_keeps_normal_priority()
    {
        using var hold = new SemaphoreSlim(0);
        var background = Task.Run(async () =>
        {
            BackgroundMode.EnterForCurrentFlow();
            await hold.WaitAsync(TestContext.Current.CancellationToken);
            return BackgroundMode.IsCurrentThreadInBackground;
        });

        var beside = await Task.Run(() => BackgroundMode.IsCurrentThreadInBackground, TestContext.Current.CancellationToken);
        hold.Release();

        Assert.False(beside);
        Assert.True(await background);
    }

    private static async Task<(bool AtStart, bool AfterYield, bool InStage, bool AfterDelay)> BackgroundWorkAsync()
    {
        BackgroundMode.EnterForCurrentFlow();
        var atStart = BackgroundMode.IsCurrentThreadInBackground;
        await Task.Yield();
        var afterYield = BackgroundMode.IsCurrentThreadInBackground;
        var inStage = await Task.Run(() => BackgroundMode.IsCurrentThreadInBackground);
        await Task.Delay(10).ConfigureAwait(false);
        var afterDelay = BackgroundMode.IsCurrentThreadInBackground;
        return (atStart, afterYield, inStage, afterDelay);
    }
}
