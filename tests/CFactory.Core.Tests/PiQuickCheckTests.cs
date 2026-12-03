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
        Assert.StartsWith("Denied: quick-check budget exhausted.", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
    }

    [Fact]
    public async Task Check_runs_only_fixed_arguments_and_budget_resets_per_attempt()
    {
        var commands = new FakeCommandRunner();
        var workspace = new Workspace("repo", "work", "branch", "git", "gitfile");
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("tests/Unit.csproj", "test", "FullyQualifiedName~Case") }, new FakeWorkspaceProvider(), commands, maxCalls: 2);
        var run = checks.Bind(workspace);
        Assert.StartsWith("Denied", await run("unit --extra", null, default));
        Assert.Contains("passed", await run("unit", null, default));
        Assert.Contains("passed", await run("unit", null, default));
        Assert.StartsWith("Denied", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        Assert.Contains("passed", await checks.Bind(workspace)("unit", null, default));
        Assert.All(commands.Requests, r => {
            Assert.Equal("dotnet", r.FileName);
            Assert.Equal("work", r.WorkingDirectory);
            Assert.True(r.RequireDirectExecutable);
            Assert.Equal(TimeSpan.FromSeconds(90), r.Timeout);
            Assert.Equal(["test", "./tests/Unit.csproj", "--nologo", "--disable-build-servers", "--filter", "FullyQualifiedName~Case"], r.Args);
        });
    }
}
