using CFactory.Core;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryRefusalTests : TaskRecoveryTestBase
{
    [Fact]
    public async Task Dispatch_revalidates_queued_checkpoint_before_calling_agent()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        await h.Scheduler.RetryAsync(failed.Id, null, request);
        File.AppendAllText(Path.Combine(failed.WorktreePath!, "seed.txt"), "after queue");
        var calls = h.Runner.Calls.Count;
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Contains("changed", (await h.Store.GetRunAsync(failed.Id))!.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("after queue", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
    }
}
