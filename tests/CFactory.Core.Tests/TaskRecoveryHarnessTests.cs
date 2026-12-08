using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

public sealed class TaskRecoveryHarnessTests
{
    [Fact]
    public async Task Faulted_startup_is_preserved_when_root_is_already_removed()
    {
        var harness = new TaskRecoveryHarness();
        await harness.Store.InitializeAsync();
        harness.UseWorkspaces(harness.Workspaces);
        SqliteConnection.ClearAllPools();
        Directory.Delete(harness.Root, true);
        harness.Start();
        var startup = await Assert.ThrowsAnyAsync<Exception>(() => harness.Loop);
        var disposed = await Assert.ThrowsAnyAsync<Exception>(async () => await harness.DisposeAsync());
        Assert.Same(startup, disposed);
        Assert.False(Directory.Exists(harness.Root));
    }
}
