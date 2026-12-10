using System.Text.Json;
using CFactory.Agents;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public sealed class PiQuickCheckDispatchTests
{
    private const string ConfiguredFilter = "FullyQualifiedName~Case&Category!=Slow";
    private static readonly Workspace Work = new("repo", "work", "branch", "git", "gitfile");
    private static PiQuickChecks Checks(IWorkspaceProvider workspaces, ICommandRunner commands,
        int maxCalls = RepoConfig.DefaultPiQuickCheckMaxCalls) => new(
        new Dictionary<string, PiQuickCheck>
        {
            ["unit"] = new("tests/Unit.csproj", "test", ConfiguredFilter),
            ["build"] = new("src/Build.csproj"),
        }, workspaces, commands, maxCalls);

    private static async Task<string> DispatchAsync(string line, Func<string, string?, CancellationToken, Task<string>> check,
        List<AgentOutput>? log = null, CancellationToken ct = default)
    {
        using var message = JsonDocument.Parse(line);
        var reply = await PiAgentRunner.DispatchQuickCheckAsync(message.RootElement, check,
            output => { log?.Add(output); return Task.CompletedTask; }, ct);
        using var parsedReply = JsonDocument.Parse(reply);
        return parsedReply.RootElement.GetProperty("diagnostic").GetString()!;
    }

    private static string TestMessage(string filter) => JsonSerializer.Serialize(new { type = "check", text = "unit", filter });
    private const string UnfilteredTest = """{"type":"check","text":"unit"}""";

    [Fact]
    public async Task Serialized_selectors_replace_one_argument_without_changing_the_configured_project_or_filter()
    {
        var commands = new FakeCommandRunner();
        var checks = Checks(new FakeWorkspaceProvider(), commands);
        var check = checks.Bind(Work);
        var substring = "FullyQualifiedName~Suite.New_Regression2";
        var equality = "FullyQualifiedName=NewRegression";
        var maxLength = "FullyQualifiedName=" + new string('A', 256 - "FullyQualifiedName=".Length);

        var replies = new List<string>();
        replies.Add(await DispatchAsync(TestMessage(substring), check));
        replies.Add(await DispatchAsync(TestMessage(maxLength), check));
        // Overrides are per call, even within the same attempt.
        replies.Add(await DispatchAsync(TestMessage(equality), check));
        replies.Add(await DispatchAsync(UnfilteredTest, check));

        Assert.Equal(4, commands.Requests.Count);
        string[] expectedFilters = [substring, maxLength, equality, ConfiguredFilter];
        for (var i = 0; i < expectedFilters.Length; i++)
        {
            var request = commands.Requests[i];
            Assert.Equal("dotnet", request.FileName);
            Assert.Equal(["test", "./tests/Unit.csproj", "--nologo", "--disable-build-servers", "--filter", expectedFilters[i]], request.Args);
            AssertScope(replies[i], request);
            Assert.Contains("passed", replies[i]);
            if (i < 3) Assert.DoesNotContain(JsonSerializer.Serialize(ConfiguredFilter), replies[i]);
        }
    }

    private static void AssertScope(string reply, CommandRequest request)
    {
        var firstLine = reply.Split('\n')[0];
        Assert.Contains("exploratory, non-authoritative", firstLine);
        Assert.Contains("project=" + JsonSerializer.Serialize(request.Args[1][2..]), firstLine);
        Assert.Contains("operation=" + request.Args[0], firstLine);
        if (request.Args[0] == "test")
            Assert.Contains("filter=" + JsonSerializer.Serialize(request.Args[5]), firstLine);
        else
            Assert.DoesNotContain("filter=", firstLine);
    }

    [Fact]
    public async Task Malformed_worker_requests_never_launch_or_take_a_slot()
    {
        var commands = new FakeCommandRunner();
        var workspaces = new FakeWorkspaceProvider();
        var check = Checks(workspaces, commands).Bind(Work);
        var buildReply = await DispatchAsync("""{"type":"check","text":"build"}""", check);
        Assert.Contains("passed", buildReply);
        Assert.Equal(["build", "./src/Build.csproj", "--nologo", "--disable-build-servers"], Assert.Single(commands.Requests).Args);
        AssertScope(buildReply, commands.Requests[0]);

        string[] invalidMessages =
        [
            """{"type":"check","text":"missing"}""",
            """{"type":"check","text":"tests/Unit.csproj"}""",
            """{"type":"check","text":"unit","project":"Other.csproj"}""",
            """{"type":"check","text":"unit","args":["--extra"]}""",
            """{"type":"check","text":"unit","filter":null}""",
            """{"type":"check","text":"unit","filter":12}""",
            """{"type":"check","text":"unit","filter":"FullyQualifiedName=\uD800"}""",
            """{"type":"check","text":"unit","filter":"","filter":"FullyQualifiedName=Case"}""",
            """{"type":"check","text":"build","filter":"FullyQualifiedName~Case"}""",
        ];
        string[] invalidFilters =
        [
            "", "FullyQualifiedName~", "fullyQualifiedName=Case", "FullyQualifiedName=One|FullyQualifiedName=Two",
            "FullyQualifiedName=One&Category=Two", " FullyQualifiedName=Case", "FullyQualifiedName=Case\n",
            "FullyQualifiedName=Two Words", "FullyQualifiedName=Å", "FullyQualifiedName=New-Case",
            "FullyQualifiedName=" + new string('A', 257 - "FullyQualifiedName=".Length),
        ];
        foreach (var invalid in invalidMessages.Concat(invalidFilters.Select(TestMessage)))
        {
            var denied = await DispatchAsync(invalid, check);
            Assert.StartsWith("Denied", denied);
            Assert.DoesNotContain("project=", denied);
            Assert.DoesNotContain("operation=", denied);
            Assert.DoesNotContain("filter=", denied);
            Assert.Single(commands.Requests);
            Assert.Single(workspaces.Calls);
        }

        Assert.Contains("passed", await DispatchAsync(UnfilteredTest, check));
        Assert.Equal(2, commands.Requests.Count);
    }

    [Fact]
    public async Task Stdout_routing_rejects_an_undecodable_discriminator_before_dispatch()
    {
        using var stdout = new StringReader("""{"type":"chec\uD800","text":"unit"}""");
        using var stdin = new StringWriter();
        var calls = 0;
        var log = new List<AgentOutput>();

        await Assert.ThrowsAsync<JsonException>(() => PiAgentRunner.PumpMessagesAsync(stdout, stdin,
            output => { log.Add(output); return Task.CompletedTask; },
            (_, _, _) => { calls++; return Task.FromResult("unexpected check"); }, default));

        Assert.Equal(0, calls);
        Assert.Empty(log);
        Assert.Empty(stdin.ToString());
    }

    [Fact]
    public async Task Failing_check_returns_the_full_diagnostic_but_logs_only_its_status()
    {
        var commands = new FakeCommandRunner().On(
            "dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter FullyQualifiedName=NewRegression",
            FakeCommand.Fail(1, "diagnostic first line", "diagnostic second line"));
        var log = new List<AgentOutput>();
        var reply = await DispatchAsync(TestMessage("FullyQualifiedName=NewRegression"),
            Checks(new FakeWorkspaceProvider(), commands).Bind(Work), log);

        var status = reply.Split('\n')[0];
        AssertScope(reply, Assert.Single(commands.Requests));
        Assert.DoesNotContain(JsonSerializer.Serialize(ConfiguredFilter), status);
        Assert.StartsWith("unit: failed (exit 1)", status);
        Assert.Equal(status + "\ndiagnostic first line\ndiagnostic second line", reply);
        Assert.Equal(new AgentOutput("system", "quick check: " + status), Assert.Single(log));
    }

    [Fact]
    public async Task Timeout_and_configured_control_characters_remain_on_one_scoped_line()
    {
        const string filter = "FullyQualifiedName~Case\nCategory=Other";
        var commands = new FakeCommandRunner().On(
            "dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter " + filter,
            FakeCommand.Timeout("timeout detail"));
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("tests/Unit.csproj", "test", filter) },
            new FakeWorkspaceProvider(), commands);
        var log = new List<AgentOutput>();
        var reply = await DispatchAsync(UnfilteredTest, checks.Bind(Work), log);
        AssertScope(reply, Assert.Single(commands.Requests));
        Assert.Contains("timed out", reply);
        Assert.EndsWith("\ntimeout detail", reply);
        Assert.Equal(new AgentOutput("system", "quick check: " + reply.Split('\n')[0]), Assert.Single(log));
    }

    [Fact]
    public async Task Workspace_validation_must_succeed_before_a_direct_timed_launch_and_cancellation_reaches_the_runner()
    {
        using var cancellation = new CancellationTokenSource();
        var workspaces = new FakeWorkspaceProvider();
        workspaces.ThrowsOnCall["verify"] = (1, new WorkspaceException("workspace tampered"));
        var commands = new FakeCommandRunner().On(
            "dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter " + ConfiguredFilter, FakeCommand.Hold());
        var runner = new InspectingRunner(commands, (request, token) =>
        {
            Assert.Equal(["verify", "verify"], workspaces.Calls);
            Assert.Equal(cancellation.Token, token);
            Assert.Equal(Work.Path, request.WorkingDirectory);
            Assert.True(request.RequireDirectExecutable);
            Assert.Equal(TimeSpan.FromSeconds(90), request.Timeout);
        });
        // With one slot, the successful launch also proves failed validation did not spend it.
        var check = Checks(workspaces, runner, maxCalls: 1).Bind(Work);

        await Assert.ThrowsAsync<WorkspaceException>(() => DispatchAsync(UnfilteredTest, check, ct: cancellation.Token));
        Assert.Empty(commands.Requests);
        var pending = DispatchAsync(UnfilteredTest, check, ct: cancellation.Token);
        try { await commands.WaitForCallAsync(0); }
        finally { cancellation.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Cancellation_while_validating_prevents_any_launch()
    {
        using var cancellation = new CancellationTokenSource();
        var workspaces = new FakeWorkspaceProvider();
        workspaces.Delays["verify"] = Timeout.InfiniteTimeSpan;
        var commands = new FakeCommandRunner();
        var pending = DispatchAsync(UnfilteredTest, Checks(workspaces, commands).Bind(Work), ct: cancellation.Token);
        try
        {
            await workspaces.WaitForCallAsync("verify");
            Assert.Empty(commands.Requests);
        }
        finally { cancellation.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(commands.Requests);
    }

    private sealed class InspectingRunner(ICommandRunner runner, Action<CommandRequest, CancellationToken> beforeLaunch) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            beforeLaunch(request, ct);
            return runner.RunAsync(request, onLine, ct);
        }
    }

    [Theory]
    [InlineData(AgentBackends.Pi, true, true, true, ToolProfile.WorktreeEdit)]
    [InlineData(AgentBackends.Pi, false, true, false, ToolProfile.WorktreeEdit)]
    [InlineData(AgentBackends.Pi, true, false, false, ToolProfile.WorktreeEdit)]
    [InlineData(AgentBackends.ClaudeCode, true, true, false, ToolProfile.WorktreeEditVerify)]
    [InlineData(AgentBackends.ClaudeCode, false, true, false, ToolProfile.WorktreeEdit)]
    public void Pipeline_only_offers_named_checks_to_eligible_pi_implementations(string backend, bool selfVerify,
        bool namedChecks, bool offered, ToolProfile profile)
    {
        var repo = new RepoConfig
        {
            Path = "repo", SelfVerify = selfVerify,
            Verify = [new() { Name = "verify", Command = "dotnet", Args = ["test", "--nologo"] }],
        };
        if (namedChecks) repo.PiQuickChecks.Add("unit", new("tests/Unit.csproj", "test", ConfiguredFilter));
        var config = new FactoryConfig { AgentBackend = backend, Repos = new() { ["r"] = repo } };
        var pipeline = new PipelineSelector(new InMemoryRunStore(), new FakeWorkspaceProvider(), config,
            "trees", new FakeCommandRunner(), new("no-rules", false));
        var run = new Run(1, "pbi:42", "title", PbiSnapshot.Create("task"), RunState.Running, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "r", repo.Path, AgentBackend: backend);
        var steps = pipeline.For(run);
        var implement = Assert.Single(steps.OfType<TaskLoopStep>()).Implement;

        Assert.Equal(profile, implement.Tools);
        Assert.Equal(offered, implement.QuickChecks is not null);
        if (offered) Assert.Equal(["unit"], implement.QuickChecks!.Names);
        Assert.Equal(offered, implement.BuildPrompt(new(run, Work.Path), []).Contains("factory_check", StringComparison.Ordinal));
        if (profile == ToolProfile.WorktreeEditVerify) Assert.Equal(["dotnet test --nologo"], implement.AllowedCommands);
        else Assert.Empty(implement.AllowedCommands);
        var investigate = Assert.Single(steps.OfType<InvestigateStep>());
        Assert.Equal(ToolProfile.WorktreeRead, investigate.Tools);
        Assert.DoesNotContain("factory_check", investigate.BuildPrompt(new(run, Work.Path)));
    }

    [Theory]
    [InlineData("review", ToolProfile.WorktreeEdit, true)]
    [InlineData("implement", ToolProfile.WorktreeRead, true)]
    [InlineData("implement", ToolProfile.WorktreeEdit, false)]
    public async Task Runner_refuses_check_callbacks_outside_named_edit_implementations(string role, ToolProfile tools, bool namedChecks)
    {
        var runner = new PiAgentRunner("unused", "unused");
        var request = new AgentRequest(role, "model", "task", Work.Path, tools)
        {
            QuickCheckNames = namedChecks ? ["unit"] : [],
            RunQuickCheck = (_, _, _) => throw new InvalidOperationException("The check must not run."),
        };
        var result = await runner.RunAsync(request, _ => Task.CompletedTask, default);
        Assert.False(result.Success);
        Assert.Equal("Quick checks require the implementation worktree.", result.Error);
    }

    // Ported from the removed changed-tests dispatch tests: the worker-edit metadata is still parsed by the runner.
    [Fact]
    public async Task Internal_provenance_round_trips_but_malformed_metadata_never_reaches_callback()
    {
        var calls = 0;
        TrackedQuickCheck tracked = (name, filter, changes, ct) =>
        {
            calls++;
            Assert.Equal("changed", name);
            Assert.Null(filter);
            Assert.Equal("OwnedTests.cs", Assert.Single(changes!).Path);
            return Task.FromResult("selected");
        };
        var valid = JsonSerializer.Serialize(new { type = "check", text = "changed", changes = new[] {
            new { path = "OwnedTests.cs", original = (string?)null, current = new string('a', 64) } } });
        using var message = JsonDocument.Parse(valid);
        var result = await PiAgentRunner.DispatchQuickCheckAsync(message.RootElement,
            (_, _, _) => throw new Exception("Legacy callback must not run"), _ => Task.CompletedTask, default, tracked);
        Assert.Contains("selected", result);
        string[] invalid = [
            "{\"type\":\"check\",\"text\":\"changed\",\"changes\":{}}",
            "{\"type\":\"check\",\"text\":\"changed\",\"changes\":[{\"path\":\"x\",\"current\":\"bad\",\"original\":null}]}",
            "{\"type\":\"check\",\"text\":\"changed\",\"changes\":[],\"changes\":[]}",
            "{\"type\":\"check\",\"text\":\"changed\",\"project\":\"Other.csproj\"}"
        ];
        foreach (var json in invalid)
        {
            using var bad = JsonDocument.Parse(json);
            Assert.Contains("Denied", await PiAgentRunner.DispatchQuickCheckAsync(bad.RootElement,
                (_, _, _) => throw new Exception("No legacy callback"), _ => Task.CompletedTask, default, tracked));
        }
        Assert.Equal(1, calls);
    }
}
