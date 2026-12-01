using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>The implement agent is offered the verify commands; the factory still runs all of them.</summary>
public partial class RunSchedulerTests
{
    private static readonly VerifyCommand[] BuildAndLint =
    [
        new() { Name = "build", Command = "dotnet", Args = ["build", "--nologo"], TimeoutMinutes = 15 },
        new() { Name = "lint", Command = "lint", Args = ["--all"], Env = new() { ["X"] = "1" } },
    ];

    [Fact]
    public async Task The_implement_request_carries_the_offered_commands_and_the_factory_runs_every_command()
    {
        await using var h = new Harness(verify: BuildAndLint, investigate: false, maxAttempts: 2);
        h.Runner.Script(Ok);
        h.Commands.On("dotnet build --nologo", FakeCommand.Fail(1, "error"), FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(2, h.Runner.Requests.Count);
        Assert.All(h.Runner.Requests, r =>
        {
            Assert.Equal(ToolProfile.WorktreeEditVerify, r.Tools);
            Assert.Equal(["dotnet build --nologo"], r.AllowedCommands);
            Assert.Equal(15, r.CommandTimeoutMinutes);
        });
        // The agent "ran" nothing itself here; the factory ran the offered and the refused command after the attempt.
        Assert.Contains("dotnet build --nologo", h.Commands.CommandLines);
        Assert.Contains("lint --all", h.Commands.CommandLines);

        var implements = await Implements(h.Store, run.Id);
        Assert.Equal(2, implements.Count);
        foreach (var implement in implements)
        {
            var output = await OutputOf(h.Store, implement);
            Assert.Single(output, o => o.Kind == "system" && o.Text == "self-verify: lint not offered: has env");
            Assert.DoesNotContain(output, o => o.Text.StartsWith("self-verify: build", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Without_an_offered_command_the_request_is_the_plain_worktree_edit_one()
    {
        VerifyCommand[] onlyEnv = [BuildAndLint[1]];
        await using var h = new Harness(verify: onlyEnv, investigate: false);
        h.Runner.Script(Ok);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(ToolProfile.WorktreeEdit, h.Runner.Requests[0].Tools);
        Assert.Empty(h.Runner.Requests[0].AllowedCommands);
        Assert.Null(h.Runner.Requests[0].CommandTimeoutMinutes);
        Assert.Contains("lint --all", h.Commands.CommandLines);

        await using var off = new Harness(verify: BuildAndLint, investigate: false, selfVerify: false);
        off.Runner.Script(Ok);
        var run2 = await off.SubmitRepoRunAsync();
        await off.Notifier.WaitForRunStateAsync(run2.Id, RunState.Succeeded);

        Assert.Equal(ToolProfile.WorktreeEdit, off.Runner.Requests[0].Tools);
        Assert.Empty(off.Runner.Requests[0].AllowedCommands);
        Assert.Equal(["dotnet build --nologo", "lint --all"], off.Commands.CommandLines);
    }

    [Fact]
    public async Task Pi_named_preflight_is_offered_without_shell_and_factory_verify_still_runs()
    {
        await using var h = new Harness(verify: [BuildAndLint[0]], investigate: false, pi: new() { DefaultModel = "gpt" });
        h.Config.Repos["r"].PiQuickChecks.Add("focus", new("tests/Unit.csproj"));
        h.Runner.Script(Ok);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var request = Assert.Single(h.Runner.Requests);
        Assert.Equal(["focus"], request.QuickCheckNames);
        Assert.NotNull(request.RunQuickCheck);
        Assert.Contains("factory_check", request.Prompt);
        Assert.Empty(request.AllowedCommands);
        Assert.Equal(["dotnet build --nologo"], h.Commands.CommandLines);
    }

    [Fact]
    public async Task Pi_runs_repository_stages_with_role_models_and_factory_only_verification()
    {
        await using var h = new Harness(verify: [BuildAndLint[0]], review: true,
            pi: new() { DefaultModel = "gpt-default", Models = new() { ["implement"] = "gpt-implement" } },
            reviewers: [new ReviewerConfig { Name = "acceptance", Model = "opus", PiModel = "gpt-panel" }]);
        h.Commands.On("dotnet build --nologo", FakeCommand.Fail(1, "compile error"), FakeCommand.Pass());
        Answer(h, Investigation("Only task"), (call, _, _) => Task.FromResult(call.Request.Role != "review"
            ? Ok
            : IsFinalReview(call.Request) ? FinalApprove : Approve));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(AgentBackends.Pi, run.AgentBackend);
        var implements = h.Runner.Requests.Where(r => r.Role == "implement").ToList();
        Assert.Equal(2, implements.Count);
        Assert.All(implements, r =>
        {
            Assert.Equal("gpt-implement", r.Model);
            Assert.Equal(ToolProfile.WorktreeEdit, r.Tools);
            Assert.Empty(r.AllowedCommands);
            Assert.Contains("After you finish, the factory runs", r.Prompt);
            Assert.DoesNotContain("Bash", r.Prompt);
        });
        Assert.Contains("compile error", implements[1].Prompt);
        Assert.Contains(h.Runner.Requests, r => r.Role == "investigate" && r.Model == "gpt-default" && r.Tools == ToolProfile.WorktreeRead);
        Assert.Contains(h.Runner.Requests, r => r.Role == "review" && r.Model == "gpt-panel" && r.Tools == ToolProfile.WorktreeRead);
        Assert.Equal(2, h.Commands.CommandLines.Count(line => line == "dotnet build --nologo"));
        Assert.All(await Implements(h.Store, run.Id), e =>
        {
            Assert.Equal(AgentBackends.Pi, e.AgentBackend);
            Assert.Equal(AgentBackends.OpenAi, e.Provider);
        });
    }

    [Fact]
    public async Task Other_agents_keep_their_profiles_and_get_no_allowed_commands()
    {
        await using var h = new Harness(verify: BuildAndLint, review: true, reviewers: Panel(("acceptance", null), ("code-quality", null)));
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsFinalReview(call.Request)) return Task.FromResult(FinalApprove);
            return Task.FromResult(IsPanelReviewer(call.Request, "code-quality") ? PanelPass : Approve);
        });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var others = h.Runner.Requests.Where(r => r.Role != "implement").ToList();
        Assert.NotEmpty(others);
        Assert.All(others, r =>
        {
            Assert.NotEqual(ToolProfile.WorktreeEditVerify, r.Tools);
            Assert.Empty(r.AllowedCommands);
            Assert.Null(r.CommandTimeoutMinutes);
        });
    }
}
