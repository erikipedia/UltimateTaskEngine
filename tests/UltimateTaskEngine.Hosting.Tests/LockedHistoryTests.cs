namespace UltimateTaskEngine.Hosting.Tests;

/// <summary>What happens while another program keeps the history. Apart from the others, because they take long.</summary>
public sealed class LockedHistoryTests : HostingTestBase
{
    [Fact]
    public async Task A_job_waits_while_another_program_locks_the_history()
    {
        await using var host = await StartAsync(h => h.AddJob("job", Recording));
        await using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database}");
        await other.OpenAsync();
        Task<TaskRunResult?> run;
        await using (var blocking = other.BeginTransaction())
        {
            run = host.Host.RunNowAsync("job");

            // Longer than one try of the writer takes.
            await Task.Delay(TimeSpan.FromSeconds(7));
            Assert.False(run.IsCompleted);
            await blocking.RollbackAsync();
        }

        Assert.True((await run.WaitAsync(TimeSpan.FromSeconds(15)))!.Succeeded);
        await History(host).FlushAsync(default);
        Assert.Equal("Succeeded", Assert.Single(await History(host).GetRunsAsync("job", 10, default)).State);
    }

    [Fact]
    public async Task A_locked_history_doesnt_keep_the_application_from_stopping()
    {
        var host = await StartAsync(h => h.AddJob("job", Recording));
        await using var other = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database}");
        await other.OpenAsync();
        await using var blocking = other.BeginTransaction();
        var run = host.Host.RunNowAsync("job");

        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(35));
        await Assert.ThrowsAnyAsync<Exception>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(run.IsCompleted);

        // Closed, so it says no at once.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => History(host).FlushAsync(default));
    }
}
