using CFactory.Core;

namespace CFactory.Core.Tests;

public class PiQuickCheckTests
{
    [Theory]
    [InlineData("../elsewhere.csproj", "build", null)]
    [InlineData("C:/elsewhere.csproj", "build", null)]
    [InlineData("A.csproj", "run", null)]
    [InlineData("A.csproj", "test", "")]
    [InlineData("A.csproj", "build", "anything")]
    public void Rejects_invalid_definitions(string project, string operation, string? filter) =>
        Assert.False(PiQuickChecks.Valid("check", new(project, operation, filter)));

    [Fact]
    public async Task Refused_start_restores_only_slot_but_nonzero_exit_spends_it()
    {
        var commands = new FakeCommandRunner().On(
            "dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter FullyQualifiedName~Case",
            new FakeCommand(Throws: new CommandStartException("No direct executable on PATH.")),
            FakeCommand.Fail(1));
        var workspace = new Workspace("repo", "work", "branch", "git", "gitfile");
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("tests/Unit.csproj", "test", "FullyQualifiedName~Case") }, new FakeWorkspaceProvider(), commands, maxCalls: 1);
        var run = checks.Bind(workspace);

        Assert.Equal("unit: could not start dotnet.", await run("unit", null, default));
        Assert.Single(commands.Requests);
        Assert.StartsWith("unit: failed (exit 1)", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        Assert.StartsWith("Denied: no more quick checks", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
    }

    [Fact]
    public async Task Check_runs_only_fixed_arguments_and_budget_resets_per_attempt()
    {
        var commands = new FakeCommandRunner();
        var workspace = new Workspace("repo", "work", "branch", "git", "gitfile");
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("tests/Unit.csproj", "test", "FullyQualifiedName~Case") }, new FakeWorkspaceProvider(), commands, maxCalls: 2);
        var run = checks.Bind(workspace);
        Assert.Equal("Denied: unknown quick check.", await run("unit --extra", null, default));
        Assert.Empty(commands.Requests);
        Assert.Contains("passed", await run("unit", null, default));
        Assert.Single(commands.Requests);
        Assert.Contains("passed", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        Assert.Equal("Denied: no more quick checks are available this attempt. Continue any needed implementation and test edits with the available file tools. Configured authoritative factory verification and review still follow under the normal attempt rules.", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        var fresh = checks.Bind(workspace);
        Assert.Contains("passed", await fresh("unit", null, default));
        Assert.Contains("passed", await fresh("unit", null, default));
        Assert.Equal(4, commands.Requests.Count);
        Assert.StartsWith("Denied: no more quick checks", await fresh("unit", null, default));
        Assert.Equal(4, commands.Requests.Count);
        Assert.All(commands.Requests, r => {
            Assert.Equal("dotnet", r.FileName);
            Assert.Equal("work", r.WorkingDirectory);
            Assert.True(r.RequireDirectExecutable);
            Assert.Equal(TimeSpan.FromSeconds(90), r.Timeout);
            Assert.Equal(["test", "./tests/Unit.csproj", "--nologo", "--disable-build-servers", "--filter", "FullyQualifiedName~Case"], r.Args);
        });
    }

    [Fact]
    public async Task Workspace_verification_precedes_launch_and_rejection_prevents_it()
    {
        var workspaces = new FakeWorkspaceProvider();
        workspaces.Delays["verify"] = Timeout.InfiniteTimeSpan;
        var commands = new FakeCommandRunner();
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("Unit.csproj") }, workspaces, commands);
        using var cts = new CancellationTokenSource();
        var run = checks.Bind(new Workspace("repo", "work", "branch", "git", "gitfile"));
        var pending = run("unit", null, cts.Token);
        await workspaces.WaitForCallAsync("verify");
        Assert.Empty(commands.Requests);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(commands.Requests);

        workspaces.Delays.Remove("verify");
        workspaces.Throws["verify"] = new InvalidOperationException("rejected workspace");
        await Assert.ThrowsAsync<InvalidOperationException>(() => run("unit", null, default));
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Cancellation_during_command_propagates()
    {
        var workspaces = new FakeWorkspaceProvider();
        var commands = new FakeCommandRunner().On("dotnet build ./Unit.csproj --nologo --disable-build-servers", FakeCommand.Hold());
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("Unit.csproj") }, workspaces, commands);
        using var cts = new CancellationTokenSource();
        var pending = checks.Bind(new Workspace("repo", "work", "branch", "git", "gitfile"))("unit", null, cts.Token);
        await commands.WaitForCallAsync(0);
        Assert.Equal(["verify"], workspaces.Calls);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(commands.SawCancellation);
    }
}
