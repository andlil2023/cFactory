using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class RecordingNotifierTests
{
    private static Run At(RunState state, string? reason = null) =>
        new(1, "text", "t", PbiSnapshot.Create("p"), state, reason, DateTimeOffset.UnixEpoch, null, null);

    [Fact]
    public async Task A_wait_fails_at_once_when_the_run_settles_in_another_state()
    {
        var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromMinutes(5) };
        var wait = notifier.WaitForRunStateAsync(1, RunState.Failed);
        await notifier.RunChangedAsync(At(RunState.Running));
        Assert.False(wait.IsCompleted);

        await notifier.RunChangedAsync(At(RunState.Succeeded));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Run 1 ended Succeeded, expected Failed.", error.Message);
    }

    [Fact]
    public async Task A_wait_started_after_the_run_settled_names_the_failure_reason()
    {
        var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromMinutes(5) };
        await notifier.RunChangedAsync(At(RunState.Failed, "Task 1 failed"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => notifier.WaitForRunStateAsync(1, RunState.Succeeded));
        Assert.Equal("Run 1 ended Failed, expected Succeeded. Failure reason: Task 1 failed", error.Message);
    }

    [Fact]
    public async Task A_run_that_is_paused_or_retried_keeps_the_wait_open()
    {
        var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromMinutes(5) };
        await notifier.RunChangedAsync(At(RunState.Failed, "first try"));
        await notifier.RunChangedAsync(At(RunState.Queued));
        var wait = notifier.WaitForRunStateAsync(1, RunState.Succeeded);
        await notifier.RunChangedAsync(At(RunState.Running));
        await notifier.RunChangedAsync(At(RunState.Paused));
        Assert.False(wait.IsCompleted);

        await notifier.RunChangedAsync(At(RunState.Succeeded));
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
