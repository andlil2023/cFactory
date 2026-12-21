using System.Net;
using System.Net.Sockets;
using System.Text;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace CFactory.Host.Tests;

public class CliTests
{
    private sealed record CliResult(int Exit, string Out, string Err);

    private static async Task<CliResult> RunAsync(string directory, string[] args,
        IDashboardLauncher? launcher = null, IAgentRunner? runner = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(directory, stdout, stderr, launcher ?? new FakeDashboardLauncher(),
            _ => runner ?? new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new CFactory.Core.Tests.FakeCommandRunner() };
        var exit = await Commands.RunAsync(args, context);
        return new CliResult(exit, stdout.ToString(), stderr.ToString());
    }

    private static string NewDirectory(FactoryConfig? config = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "cfactory-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        (config ?? new FactoryConfig { ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free() }).Save(ConfigLoader.ConfigPath(directory));
        return directory;
    }

    private const string NotRunning = "Factory is not running. Start it with: cfactory start";

    [Theory]
    [InlineData("submit", "--text", "hello")]
    [InlineData("status")]
    [InlineData("stop", "1")]
    [InlineData("clean", "1")]
    [InlineData("proceed", "1")]
    [InlineData("pr", "1")]
    [InlineData("proposal", "1", "--out", "x.json")]
    [InlineData("shutdown")]
    public async Task Client_commands_without_factory_exit_2_with_message(params string[] args)
    {
        var directory = NewDirectory();
        var result = await RunAsync(directory, args);
        Assert.Equal(2, result.Exit);
        Assert.Equal(NotRunning, result.Err.TrimEnd());
        Assert.Equal("", result.Out);
    }

    [Fact]
    public async Task Start_when_factory_already_running_exits_3()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var result = await RunAsync(factory.Directory, ["start", "--no-dashboard"]);
        Assert.Equal(3, result.Exit);
        Assert.Equal($"Factory is already running on port {factory.Config.ApiPort}.", result.Err.TrimEnd());
    }

    [Fact]
    public async Task Start_when_port_held_by_other_program_exits_1()
    {
        var directory = NewDirectory();
        var port = ConfigLoader.Load(directory).ApiPort;
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        try
        {
            var result = await RunAsync(directory, ["start", "--no-dashboard"]);
            Assert.Equal(1, result.Exit);
            Assert.Equal($"Port {port} is in use by another program.", result.Err.TrimEnd());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{ \"models\": null }")]
    [InlineData("{ \"claudePath\": null }")]
    [InlineData("{ \"apiPort\": \"abc\" }")]
    [InlineData("{ \"apiPort\": 0 }")]
    [InlineData("{ \"maxAttempts\": 0 }")]
    [InlineData("{ \"agentBackend\": \"openai\" }")]
    [InlineData("{ \"agentBackend\": \"pi\" }")]
    [InlineData("{ \"agentBackend\": \"pi\", \"pi\": { \"defaultModel\": \"openai/gpt\" } }")]
    [InlineData("{ \"maxAttempts\": -2 }")]
    [InlineData("{ \"models\": { \"summarise\": null } }")]
    public async Task Invalid_config_exits_1_with_message_and_no_stack_trace(string json)
    {
        var directory = NewDirectory();
        var path = ConfigLoader.ConfigPath(directory);
        await File.WriteAllTextAsync(path, json);

        foreach (var args in new[] { new[] { "start", "--no-dashboard" }, ["status"] })
        {
            var result = await RunAsync(directory, args);
            Assert.Equal(1, result.Exit);
            Assert.StartsWith($"Config file is invalid: {path}: ", result.Err);
            Assert.DoesNotContain("   at ", result.Err);
            Assert.Single(result.Err.TrimEnd().Split('\n'));
        }
    }

    [Fact]
    public async Task Start_runs_until_shutdown_starts_dashboard_and_prints_banner()
    {
        var config = new FactoryConfig { ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free() };
        var directory = NewDirectory(config);
        var launcher = new FakeDashboardLauncher(warning: "podman is not installed");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(directory, TextWriter.Synchronized(stdout), TextWriter.Synchronized(stderr), launcher,
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new CFactory.Core.Tests.FakeCommandRunner() };

        var start = Commands.RunAsync(["start"], context);
        using var client = new FactoryClient(config.ApiPort);
        var healthy = await Poll.UntilAsync(() => client.IsHealthyAsync(), ok => ok || start.IsCompleted);
        Assert.True(healthy, stdout + stderr.ToString());
        await Poll.UntilAsync(() => Task.FromResult(stdout.ToString()), s => s.Contains("Factory running"));

        Assert.Contains($"Factory running. API http://127.0.0.1:{config.ApiPort}  Dashboard http://localhost:{config.DashboardPort}",
            stdout.ToString());
        Assert.Contains("Warning: podman is not installed", stderr.ToString());
        Assert.Equal(1, launcher.Calls);
        Assert.True(File.Exists(Path.Combine(directory, "factory.db")));

        await client.ShutdownAsync();
        Assert.Equal(0, await start.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task Start_no_dashboard_does_not_call_launcher()
    {
        var config = new FactoryConfig { ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free() };
        var directory = NewDirectory(config);
        var launcher = new FakeDashboardLauncher();
        var stdout = new StringWriter();
        var context = new CliContext(directory, TextWriter.Synchronized(stdout), TextWriter.Null, launcher,
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new CFactory.Core.Tests.FakeCommandRunner() };

        var start = Commands.RunAsync(["start", "--no-dashboard"], context);
        using var client = new FactoryClient(config.ApiPort);
        await Poll.UntilAsync(() => Task.FromResult(stdout.ToString()), s => s.Contains("Factory running") || start.IsCompleted);
        Assert.Equal($"Factory running. API http://127.0.0.1:{config.ApiPort} (backend: claude-code)", stdout.ToString().TrimEnd());
        await client.ShutdownAsync();
        Assert.Equal(0, await start.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(0, launcher.Calls);
    }

    [Theory]
    [InlineData(AgentBackends.ClaudeCode, AgentBackends.Pi)]
    [InlineData(AgentBackends.Pi, AgentBackends.ClaudeCode)]
    public async Task Switching_backends_refuses_every_unfinished_run(string from, string to)
    {
        var directory = NewDirectory(new FactoryConfig
        {
            ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free(),
            AgentBackend = to, Pi = new() { DefaultModel = "gpt-example" },
        });
        await using var store = new SqliteRunStore(Path.Combine(directory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        var expected = new List<Run>();
        foreach (var state in new[] { RunState.Queued, RunState.Running, RunState.Paused, RunState.Blocked, RunState.ReviewFailed, RunState.Stopped })
        {
            var run = await store.AddRunAsync("text", state.ToString(), PbiSnapshot.Create("hi"), agentBackend: from);
            if (state != RunState.Queued)
            {
                await store.SetRunStateAsync(run.Id, RunState.Running);
                run = state switch
                {
                    RunState.Paused => await store.PauseRunAsync(run.Id, DateTimeOffset.UtcNow.AddHours(1)),
                    RunState.Running => (await store.GetRunAsync(run.Id))!,
                    _ => await store.SetRunStateAsync(run.Id, state),
                };
            }
            if (state != RunState.Stopped) expected.Add(run);
        }
        var launcher = new FakeDashboardLauncher();
        var result = await RunAsync(directory, ["start"], launcher);
        Assert.Equal(1, result.Exit);
        Assert.Equal(0, launcher.Calls);
        Assert.Contains($"Cannot switch to '{to}'", result.Err);
        foreach (var run in expected)
        {
            Assert.Contains($"#{run.Id} ({run.State}, {from})", result.Err);
            Assert.Equal(run.State, (await store.GetRunAsync(run.Id))!.State);
        }
        Assert.DoesNotContain("Stopped", result.Err);
    }

    [Fact]
    public async Task Start_refuses_when_state_is_locked_even_if_its_api_port_is_free()
    {
        var directory = NewDirectory();
        using var stateLock = new FileStream(Path.Combine(directory, "host.lock"), FileMode.Create,
            FileAccess.ReadWrite, FileShare.None);
        var result = await RunAsync(directory, ["start", "--no-dashboard"]);
        Assert.Equal(ExitCodes.AlreadyRunning, result.Exit);
        Assert.Contains("Cannot lock factory state", result.Err);
    }

    private sealed class CancellingLauncher(CancellationTokenSource cts) : IDashboardLauncher
    {
        public Task<string?> EnsureRunningAsync(FactoryConfig config, CancellationToken ct)
        {
            cts.Cancel(); // Ctrl+C while the dashboard container is being started
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<string?>(null);
        }
    }

    [Fact]
    public async Task Ctrl_c_during_startup_exits_0_without_error_output()
    {
        var directory = NewDirectory();
        using var cts = new CancellationTokenSource();
        var stderr = new StringWriter();
        var context = new CliContext(directory, TextWriter.Null, stderr, new CancellingLauncher(cts),
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new CFactory.Core.Tests.FakeCommandRunner() };

        var exit = await Commands.RunAsync(["start"], context, cts.Token);
        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task Submit_text_prints_queued_line()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var text = "Add a logout button. AC: user is returned to login screen.";
        var result = await RunAsync(factory.Directory, ["submit", "--text", text]);
        Assert.Equal(0, result.Exit);
        Assert.Equal($"Queued run #1: {text}", result.Out.TrimEnd());

        var detail = (await factory.Http.GetFromJsonAsyncRun(1))!;
        Assert.Equal("text", detail.Run.Source);
        Assert.Equal(text, detail.SnapshotText);
    }

    [Fact]
    public async Task Submit_text_title_is_first_line_cut_to_60_chars()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var first = new string('x', 80);
        var result = await RunAsync(factory.Directory, ["submit", "--text", first + "\nsecond line"]);
        Assert.Equal($"Queued run #1: {new string('x', 60)}", result.Out.TrimEnd());
    }

    [Fact]
    public async Task Submit_pbi_reads_snapshot_file_as_utf8()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var text = "<p>Ändra Åtgärd &amp; <b>logga ut</b></p>";
        var file = Path.Combine(factory.Directory, "pbi.html");
        await File.WriteAllTextAsync(file, text, new UTF8Encoding(false));

        var result = await RunAsync(factory.Directory, ["submit", "--pbi", "1234", "--title", "Logout", "--snapshot-file", file]);
        Assert.Equal(0, result.Exit);
        Assert.Equal("Queued run #1: Logout", result.Out.TrimEnd());

        var detail = (await factory.Http.GetFromJsonAsyncRun(1))!;
        Assert.Equal("pbi:1234", detail.Run.Source);
        Assert.Equal(text, detail.SnapshotText);
    }

    [Theory]
    [InlineData("# PBI 77: Fix \"x\" for $env:USERNAME `tick` 100% Åke\nType: Bug\n", "Fix \"x\" for $env:USERNAME `tick` 100% Åke")]
    [InlineData("# PBI 77:   Spaced title  \r\nType: Bug", "Spaced title")]
    [InlineData("Some other first line\nbody", "PBI 77")]
    [InlineData("# PBI 78: other id still gives a title\n", "other id still gives a title")]
    public async Task Submit_pbi_without_title_takes_it_from_snapshot_first_line(string snapshot, string expectedTitle)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var file = Path.Combine(factory.Directory, "pbi.md");
        await File.WriteAllTextAsync(file, snapshot, new UTF8Encoding(false));

        var result = await RunAsync(factory.Directory, ["submit", "--pbi", "77", "--snapshot-file", file]);
        Assert.Equal(0, result.Exit);
        Assert.Equal($"Queued run #1: {expectedTitle}", result.Out.TrimEnd());

        var detail = (await factory.Http.GetFromJsonAsyncRun(1))!;
        Assert.Equal(expectedTitle, detail.Run.Title);
        Assert.Equal(snapshot, detail.SnapshotText);
    }

    [Fact]
    public async Task Submit_pbi_explicit_title_wins_over_snapshot_first_line()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var file = Path.Combine(factory.Directory, "pbi.md");
        await File.WriteAllTextAsync(file, "# PBI 5: From file\n", new UTF8Encoding(false));

        var result = await RunAsync(factory.Directory, ["submit", "--pbi", "5", "--title", "Explicit", "--snapshot-file", file]);
        Assert.Equal("Queued run #1: Explicit", result.Out.TrimEnd());
    }

    [Fact]
    public async Task Submit_missing_snapshot_file_exits_1()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var file = Path.Combine(factory.Directory, "missing.html");
        var result = await RunAsync(factory.Directory, ["submit", "--pbi", "1", "--title", "t", "--snapshot-file", file]);
        Assert.Equal(1, result.Exit);
        Assert.Equal($"Snapshot file not found: {file}", result.Err.TrimEnd());
    }

    [Fact]
    public async Task Submit_without_enough_options_exits_1()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var result = await RunAsync(factory.Directory, ["submit", "--pbi", "1"]);
        Assert.Equal(1, result.Exit);
        Assert.Equal("Use --text, --issue, or --pbi with --snapshot-file (and optionally --title).", result.Err.TrimEnd());
    }

    private static readonly Dictionary<string, RepoConfig> Repos = new() { ["cfactory"] = new RepoConfig { Path = @"C:\repos\cfactory" } };

    [Fact]
    public async Task Submit_passes_the_repository()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var result = await RunAsync(factory.Directory, ["submit", "--text", "x", "--repo", "cfactory"]);
        Assert.Equal(0, result.Exit);
        Assert.Equal("cfactory", (await factory.Http.GetFromJsonAsyncRun(1))!.Run.Repo);
    }

    [Fact]
    public async Task Submit_pbi_passes_the_repository()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var file = Path.Combine(factory.Directory, "pbi.md");
        await File.WriteAllTextAsync(file, "# PBI 5: From file\n", new UTF8Encoding(false));
        var result = await RunAsync(factory.Directory, ["submit", "--pbi", "5", "--snapshot-file", file, "--repo", "cfactory"]);
        Assert.Equal(0, result.Exit);
        Assert.Equal("cfactory", (await factory.Http.GetFromJsonAsyncRun(1))!.Run.Repo);
    }

    [Fact]
    public async Task Submit_with_an_unknown_repository_prints_the_reason_and_fails()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var result = await RunAsync(factory.Directory, ["submit", "--text", "x", "--repo", "nope"]);
        Assert.Equal(1, result.Exit);
        Assert.Contains("Unknown repository 'nope'. Configured repositories: cfactory.", result.Err);
        Assert.Equal("", result.Out);
    }

    [Fact]
    public async Task A_repository_name_that_looks_like_an_option_does_not_queue_a_run()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var result = await RunAsync(factory.Directory, ["submit", "--text", "x", "--repo", "--foo"]);
        Assert.NotEqual(0, result.Exit);
        Assert.DoesNotContain("Queued", result.Out);
        var status = await RunAsync(factory.Directory, ["status"]);
        Assert.DoesNotContain("#1", status.Out);
    }

    [Fact]
    public async Task Clean_prints_what_was_removed()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        await RunAsync(factory.Directory, ["submit", "--text", "x", "--repo", "cfactory"]);
        await Poll.UntilAsync(async () => (await factory.Http.GetFromJsonAsyncRun(1))!.Run.State, s => s == "Succeeded");

        var result = await RunAsync(factory.Directory, ["clean", "1"]);
        Assert.Equal(0, result.Exit);
        Assert.Equal("Removed worktree of run #1. Branch cfactory/run-1 was kept.", result.Out.TrimEnd());
        Assert.Single(factory.Workspaces.Removed);

        var again = await RunAsync(factory.Directory, ["clean", "1"]);
        Assert.Equal((1, "Run #1 has no worktree."), (again.Exit, again.Err.TrimEnd()));
        var unknown = await RunAsync(factory.Directory, ["clean", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));
    }

    [Fact]
    public async Task Pr_prints_the_url_on_success_and_refuses_a_second_time_with_it()
    {
        var commands = new CFactory.Core.Tests.FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos,
            commands: new CFactory.Core.Tests.ScriptedAz(commands, ApiTests.AzJson));
        var run = await ApiTests.SeedSucceededRepoRunAsync(factory);

        var result = await RunAsync(factory.Directory, ["pr", run.Id.ToString()]);
        Assert.Equal(0, result.Exit);
        Assert.Contains(ApiTests.PrUrl, result.Out);

        var again = await RunAsync(factory.Directory, ["pr", run.Id.ToString()]);
        Assert.Equal(1, again.Exit);
        Assert.Contains(ApiTests.PrUrl, again.Err);
        Assert.Equal(1, commands.CommandLines.Count(l => l.StartsWith("git push")));
    }

    [Fact]
    public async Task Pr_of_an_unknown_run_exits_1()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var result = await RunAsync(factory.Directory, ["pr", "99"]);
        Assert.Equal((1, "Run #99 not found."), (result.Exit, result.Err.TrimEnd()));
    }

    [Fact]
    public async Task Pr_of_a_run_that_is_not_succeeded_exits_1_with_the_reason()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path);
        var result = await RunAsync(factory.Directory, ["pr", run.Id.ToString()]);
        Assert.Equal(1, result.Exit);
        Assert.Contains("not Succeeded", result.Err);
        Assert.Equal("", result.Out);
    }

    [Fact]
    public async Task Pr_failure_prints_the_command_output_and_exits_1()
    {
        var commands = new CFactory.Core.Tests.FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos,
            commands: new CFactory.Core.Tests.ScriptedAz(commands, "ERROR: Please run 'az login'", 1));
        var run = await ApiTests.SeedSucceededRepoRunAsync(factory);

        var result = await RunAsync(factory.Directory, ["pr", run.Id.ToString()]);

        Assert.Equal(1, result.Exit);
        Assert.Contains("az login", result.Err);
        Assert.Equal("", result.Out);
        Assert.Null((await factory.Http.GetFromJsonAsyncRun(run.Id))!.Run.PullRequestId);
    }

    [Fact]
    public async Task Proceed_prints_the_queued_run()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var original = await ApiTests.SeedNeedsClarificationAsync(factory);

        var result = await RunAsync(factory.Directory, ["proceed", original.Id.ToString()]);

        Assert.Equal(0, result.Exit);
        Assert.Equal($"Queued run #{original.Id + 1}: Add a logout button", result.Out.TrimEnd());
        var unknown = await RunAsync(factory.Directory, ["proceed", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));
    }

    [Fact]
    public async Task Proceed_prints_the_refusal_and_exits_with_an_error()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var run = await factory.SeedRunAsync(RunState.Failed, "text", "T", PbiSnapshot.Create("body"), failureReason: "boom");

        var result = await RunAsync(factory.Directory, ["proceed", run.Id.ToString()]);

        Assert.Equal((1, $"Run #{run.Id} is Failed. Only a run that needs clarification can be proceeded."),
            (result.Exit, result.Err.TrimEnd()));
        Assert.Equal("", result.Out);
    }

    [Fact]
    public async Task Status_lists_a_needs_clarification_run_under_finished()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var run = await ApiTests.SeedNeedsClarificationAsync(factory);

        var result = await RunAsync(factory.Directory, ["status"]);

        var lines = result.Out.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        var finished = Array.IndexOf(lines, "Finished");
        Assert.Matches($@"^  #{run.Id} \[cfactory\]  Add a logout button  -  NeedsClarification  ", lines[finished + 1]);
    }

    private static async Task<Run> SeedProposalRunAsync(TestFactory factory)
    {
        // The run stays Queued, so the factory using this helper must start without the scheduler.
        var run = await factory.Store.AddRunAsync("pbi:1234", "T", PbiSnapshot.Create("Body \"quoted\" Å."), "cfactory", @"C:\repos\cfactory");
        await factory.Store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Shows \"Ångström\" on login.", null, CriterionCheck.Review, null)],
            [new Gap(GapSeverity.Blocking, "AC1", "Which page?", null)], []));
        return run;
    }

    [Fact]
    public async Task Proposal_writes_the_file()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var run = await SeedProposalRunAsync(factory);
        var file = Path.Combine(factory.Directory, "proposal.json");
        await File.WriteAllTextAsync(file, "old content that is much longer than the new content, to prove an overwrite");

        var result = await RunAsync(factory.Directory, ["proposal", run.Id.ToString(), "--out", file]);

        Assert.Equal(0, result.Exit);
        Assert.Equal($"Wrote the proposal of run #{run.Id} to {file}.", result.Out.TrimEnd());
        var bytes = await File.ReadAllBytesAsync(file);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var json = Encoding.UTF8.GetString(bytes);
        Assert.Contains("\"pbiId\"", json);
        Assert.Contains("\"blockingGaps\"", json);
        var proposal = System.Text.Json.JsonSerializer.Deserialize<ProposalDto>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(1234, proposal.PbiId);
        Assert.Equal("Body \"quoted\" Å.", proposal.SnapshotText);
        Assert.Equal(["Shows \"Ångström\" on login."], proposal.Criteria);
        Assert.Equal(["Which page?"], proposal.BlockingGaps);

        var unknown = await RunAsync(factory.Directory, ["proposal", "99", "--out", file]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));
    }

    [Fact]
    public async Task Proposal_prints_the_reason_when_there_is_none()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var run = await ApiTests.SeedNeedsClarificationAsync(factory);
        var file = Path.Combine(factory.Directory, "none.json");

        var result = await RunAsync(factory.Directory, ["proposal", run.Id.ToString(), "--out", file]);

        Assert.Equal((1, $"Run #{run.Id} is not a PBI run, so there is no PBI to update."), (result.Exit, result.Err.TrimEnd()));
        Assert.Equal("", result.Out);
        Assert.False(File.Exists(file));
    }

    private static RunDto StatusRun(string state, int taskCount, int tasksDone)
    {
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        return new RunDto(1, "text", "Job", state, null, "sha", at, at, state == "Running" ? null : at, "sonnet", 0, 0,
            TaskCount: taskCount, TasksDone: tasksDone);
    }

    private static string StatusLine(RunDto run)
    {
        var writer = new StringWriter();
        StatusFormatter.Write(writer, [run], new DateTimeOffset(2026, 1, 1, 12, 5, 0, TimeSpan.Zero));
        return writer.ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Single(l => l.StartsWith("  #1"));
    }

    [Fact]
    public void Status_shows_progress_of_a_running_run_with_several_tasks()
    {
        Assert.Contains("Running 2/3", StatusLine(StatusRun("Running", 3, 2)));
    }

    [Fact]
    public void Status_shows_no_progress_for_one_task_or_a_finished_run()
    {
        Assert.Equal("  #1  Job  sonnet  Running  5:00 [claude-code]", StatusLine(StatusRun("Running", 1, 0)));
        Assert.Equal("  #1  Job  sonnet  Succeeded  0:00 [claude-code]", StatusLine(StatusRun("Succeeded", 3, 3)));
    }

    [Fact]
    public async Task Status_shows_the_repository_of_a_run()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        await RunAsync(factory.Directory, ["submit", "--text", "Job", "--repo", "cfactory"]);
        await Poll.UntilAsync(async () => (await factory.Http.GetFromJsonAsyncRun(1))!.Run.State, s => s == "Succeeded");

        var result = await RunAsync(factory.Directory, ["status"]);
        Assert.Contains(result.Out.Split('\n'), line => line.Contains("#1 [cfactory]  Job  sonnet  Succeeded"));
    }

    [Fact]
    public async Task Start_warns_about_a_repository_path_that_does_not_exist()
    {
        var missing = Path.Combine(Path.GetTempPath(), "cfactory-missing-" + Guid.NewGuid().ToString("N"));
        var config = new FactoryConfig
        {
            ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free(),
            Repos = new() { ["ghost"] = new RepoConfig { Path = missing } },
        };
        var directory = NewDirectory(config);
        var stderr = new StringWriter();
        var context = new CliContext(directory, TextWriter.Null, TextWriter.Synchronized(stderr), new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new CFactory.Core.Tests.FakeCommandRunner() };

        var start = Commands.RunAsync(["start", "--no-dashboard"], context);
        using var client = new FactoryClient(config.ApiPort);
        var healthy = await Poll.UntilAsync(() => client.IsHealthyAsync(), ok => ok || start.IsCompleted);
        Assert.True(healthy, stderr.ToString());
        await client.ShutdownAsync();
        Assert.Equal(0, await start.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains($"Warning: repository 'ghost' path not found: {missing}", stderr.ToString());
    }

    private static async Task<CliResult> RunWithTimeoutAsync(string directory, string[] args, TimeSpan timeout)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateClient = (port, _) => new FactoryClient(port, timeout) };
        var exit = await Commands.RunAsync(args, context);
        return new CliResult(exit, stdout.ToString(), stderr.ToString());
    }

    private static string DirectoryForPort(int port) =>
        NewDirectory(new FactoryConfig { ApiPort = port, DashboardPort = TestPorts.Free() });

    [Fact]
    public async Task Status_timeout_prints_timeout_message_and_exits_1()
    {
        using var server = new SilentServer(close: false);
        var result = await RunWithTimeoutAsync(DirectoryForPort(server.Port), ["status"], TimeSpan.FromSeconds(1));
        Assert.Equal(1, result.Exit);
        Assert.Equal("The factory did not answer within 1 seconds. It may still be working: check with cfactory status.",
            result.Err.TrimEnd());
    }

    [Fact]
    public async Task Clean_timeout_prints_timeout_message_and_exits_1()
    {
        using var server = new SilentServer(close: false);
        var result = await RunWithTimeoutAsync(DirectoryForPort(server.Port), ["clean", "1"], TimeSpan.FromSeconds(1));
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("The factory did not answer within 1 seconds.", result.Err);
    }

    // A loaded runner may take more than a second to accept and close the socket.
    // These cases test the disconnect path, not the one-second timeout above.
    private static readonly TimeSpan LostConnectionTestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Status_lost_connection_prints_message_and_exits_1()
    {
        using var server = new SilentServer(close: true);
        var result = await RunWithTimeoutAsync(DirectoryForPort(server.Port), ["status"], LostConnectionTestTimeout);
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("Error: Lost the connection to the factory:", result.Err);
    }

    [Fact]
    public async Task Clean_lost_connection_prints_message_and_exits_1()
    {
        using var server = new SilentServer(close: true);
        var result = await RunWithTimeoutAsync(DirectoryForPort(server.Port), ["clean", "1"], LostConnectionTestTimeout);
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("Lost the connection to the factory:", result.Err);
    }

    private static async Task<(CliResult Result, List<(int Port, TimeSpan? Timeout)> Created)> RunWithClientPortsAsync(
        string directory, string[] args, Func<int, int> mapPort)
    {
        var created = new List<(int, TimeSpan?)>();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            {
                CreateClient = (port, timeout) =>
                {
                    created.Add((port, timeout));
                    return new FactoryClient(mapPort(created.Count), timeout ?? TimeSpan.FromSeconds(1));
                },
            };
        var exit = await Commands.RunAsync(args, context);
        return (new CliResult(exit, stdout.ToString(), stderr.ToString()), created);
    }

    [Fact]
    public async Task Clean_builds_its_client_with_a_5_minute_timeout_and_status_with_the_default()
    {
        var directory = DirectoryForPort(TestPorts.Free());
        var clean = await RunWithClientPortsAsync(directory, ["clean", "1"], _ => TestPorts.Free());
        Assert.Equal(TimeSpan.FromMinutes(5), Assert.Single(clean.Created).Timeout);

        var status = await RunWithClientPortsAsync(directory, ["status"], _ => TestPorts.Free());
        Assert.Null(Assert.Single(status.Created).Timeout);
    }

    [Fact]
    public async Task Shutdown_with_lost_connection_and_refused_health_check_reports_shutting_down()
    {
        using var server = new SilentServer(close: true);
        using var reserved = TestPorts.ReserveRefused(out var refused);
        var (result, created) = await RunWithClientPortsAsync(DirectoryForPort(refused), ["shutdown"],
            call => call == 1 ? server.Port : refused);
        Assert.Equal(0, result.Exit);
        Assert.Equal("Factory is shutting down.", result.Out.TrimEnd());
        Assert.Equal("", result.Err);
        Assert.Equal(2, created.Count);
    }

    [Fact]
    public async Task Shutdown_with_lost_connection_and_factory_still_answering_reports_the_error()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        using var server = new SilentServer(close: true);
        var (result, _) = await RunWithClientPortsAsync(factory.Directory, ["shutdown"],
            call => call == 1 ? server.Port : factory.Config.ApiPort);
        Assert.Equal(1, result.Exit);
        Assert.StartsWith("Error: Lost the connection to the factory:", result.Err);
        Assert.Equal("", result.Out);
    }

    private static (string Directory, string Rules) RulesDirectory(Dictionary<string, RepoConfig>? repos = null)
    {
        var rules = Path.Combine(Path.GetTempPath(), "cfactory-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rules);
        var config = new FactoryConfig
        {
            ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free(), RulesPath = rules,
            Repos = repos ?? new() { ["c4D_Server"] = new RepoConfig { Path = @"C:\repos\c4d" } },
        };
        return (NewDirectory(config), rules);
    }

    private static void WriteRule(string rules, string id, string content)
    {
        var file = Path.Combine(rules, id.Replace('/', Path.DirectorySeparatorChar) + ".md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, content);
    }

    [Fact]
    public async Task Rules_lists_every_rule_with_its_tags()
    {
        var (directory, rules) = RulesDirectory();
        WriteRule(rules, "general", "---\nkind: coding\nseverity: must\n---\nBe good.\n");
        WriteRule(rules, "server/grpc", "---\nkind: review\nseverity: should\nrepos: [c4D_Server]\npaths: [\"src/Api/**\"]\n---\nGrpc.\n");

        var result = await RunAsync(directory, ["rules"]);

        Assert.Equal(0, result.Exit);
        var lines = result.Out.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["general  coding  must  repos: all  paths: all",
            "server/grpc  review  should  repos: c4D_Server  paths: src/Api/**"], lines);
    }

    [Fact]
    public async Task Rules_with_repo_lists_only_what_applies()
    {
        var (directory, rules) = RulesDirectory();
        WriteRule(rules, "general", "---\nkind: coding\n---\nx\n");
        WriteRule(rules, "other", "---\nkind: coding\nrepos: [elsewhere]\n---\nx\n");

        var result = await RunAsync(directory, ["rules", "--repo", "c4d_server"]);

        Assert.Equal(0, result.Exit);
        Assert.Contains("general  coding", result.Out);
        Assert.DoesNotContain("other  coding", result.Out);
    }

    [Fact]
    public async Task Rules_with_an_unknown_repo_fails()
    {
        var (directory, _) = RulesDirectory();
        var result = await RunAsync(directory, ["rules", "--repo", "nope"]);
        Assert.Equal(1, result.Exit);
        Assert.Contains("Unknown repository 'nope'. Configured repositories: c4D_Server.", result.Err);
    }

    [Fact]
    public async Task Rules_reports_malformed_files_and_fails()
    {
        var (directory, rules) = RulesDirectory();
        WriteRule(rules, "good", "---\nkind: coding\n---\nx\n");
        WriteRule(rules, "bad", "no front matter here\n");

        var result = await RunAsync(directory, ["rules"]);

        Assert.Equal(1, result.Exit);
        Assert.Contains("Malformed: " + Path.Combine(rules, "bad.md") + ": no front matter", result.Err);
        Assert.Contains("good  coding", result.Out);
    }

    [Fact]
    public async Task Rules_notes_unconfigured_repositories_and_root_only_globs()
    {
        var (directory, rules) = RulesDirectory();
        WriteRule(rules, "a", "---\nkind: coding\nrepos: [other]\npaths: [\"*.proto\"]\n---\nx\n");

        var result = await RunAsync(directory, ["rules"]);

        Assert.Equal(0, result.Exit);
        Assert.Contains("Note: a: repository 'other' is not configured here.", result.Out);
        Assert.Contains("Note: a: path '*.proto' matches only in the repository root; use '**/*.proto' for any depth.", result.Out);
    }

    [Fact]
    public async Task Rules_in_an_empty_folder_says_so()
    {
        var (directory, rules) = RulesDirectory();
        var result = await RunAsync(directory, ["rules"]);
        Assert.Equal(0, result.Exit);
        Assert.Equal($"No rules in {rules}.", result.Out.TrimEnd());
    }

    [Fact]
    public async Task Start_refuses_when_the_rules_folder_is_inside_the_worktree_root()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-wt-" + Guid.NewGuid().ToString("N"));
        var config = new FactoryConfig
        {
            ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free(),
            WorktreeRoot = root, RulesPath = Path.Combine(root, "rules"),
        };
        var directory = NewDirectory(config);

        var result = await RunAsync(directory, ["start", "--no-dashboard"]);

        Assert.Equal(1, result.Exit);
        Assert.StartsWith("Refusing to start: The rules folder", result.Err);
        Assert.False(File.Exists(Path.Combine(directory, "factory.db")));
    }

    [Fact]
    public async Task Start_warns_about_a_malformed_rule_file_and_still_starts()
    {
        var (directory, rules) = RulesDirectory([]);
        WriteRule(rules, "bad", "no front matter here\n");
        var config = ConfigLoader.Load(directory);
        var stderr = new StringWriter();
        var context = new CliContext(directory, TextWriter.Null, TextWriter.Synchronized(stderr), new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new CFactory.Core.Tests.FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new CFactory.Core.Tests.FakeCommandRunner() };

        var start = Commands.RunAsync(["start", "--no-dashboard"], context);
        using var client = new FactoryClient(config.ApiPort);
        var healthy = await Poll.UntilAsync(() => client.IsHealthyAsync(), ok => ok || start.IsCompleted);
        Assert.True(healthy, stderr.ToString());
        await client.ShutdownAsync();
        Assert.Equal(0, await start.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Contains("Warning: rule file " + Path.Combine(rules, "bad.md") + ": no front matter", stderr.ToString());
    }

    [Fact]
    public async Task Status_groups_runs()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        // One run active, one queued behind it (MaxActiveRuns is 1).
        await RunAsync(factory.Directory, ["submit", "--text", "First job"]);
        await runner.Started;
        await RunAsync(factory.Directory, ["submit", "--text", "Second job"]);
        await RunAsync(factory.Directory, ["submit", "--text", "Third job"]);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["stop", "3"])).Exit);

        var result = await RunAsync(factory.Directory, ["status"]);
        Assert.Equal(0, result.Exit);
        var lines = result.Out.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Queue", lines[0]);
        Assert.Matches(@"^  #2  Second job  -  Queued \[claude-code\]$", lines[1]);
        Assert.Equal("Active", lines[2]);
        Assert.Matches(@"^  #1  First job  haiku  Running  0:0\d \[claude-code\]$", lines[3]);
        Assert.Equal("Finished", lines[4]);
        Assert.Matches(@"^  #3  Third job  -  Stopped \[claude-code\]$", lines[5]);
    }

    [Fact]
    public void Status_durations_are_m_ss()
    {
        var start = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        RunDto Run(string state, DateTimeOffset? started, DateTimeOffset? finished) =>
            new(1, "text", "t", state, null, "h", start, started, finished, "haiku", 0, 0);

        Assert.Equal("", StatusFormatter.Duration(Run("Queued", null, null), start));
        Assert.Equal("1:05", StatusFormatter.Duration(Run("Running", start, null), start.AddSeconds(65)));
        Assert.Equal("75:03", StatusFormatter.Duration(Run("Succeeded", start, start.AddSeconds(4503)), start.AddDays(1)));
    }

    [Fact]
    public async Task Stop_reports_each_outcome()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        await RunAsync(factory.Directory, ["submit", "--text", "Job"]);
        await runner.Started;

        var stopping = await RunAsync(factory.Directory, ["stop", "1"]);
        Assert.Equal((0, "Stopping run #1."), (stopping.Exit, stopping.Out.TrimEnd()));

        var unknown = await RunAsync(factory.Directory, ["stop", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));

        await Poll.UntilAsync(async () => (await factory.Http.GetFromJsonAsyncRun(1))!.Run.State, s => s == "Stopped");
        var finished = await RunAsync(factory.Directory, ["stop", "1"]);
        Assert.Equal((1, "Run #1 has already finished."), (finished.Exit, finished.Err.TrimEnd()));
    }

    [Fact]
    public void Status_lists_a_paused_run_in_active_with_its_resume_time()
    {
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var resumeAt = at.AddHours(2);
        var run = new RunDto(1, "text", "Job", "Paused", null, "sha", at, at, null, "sonnet", 0, 0, ResumeAt: resumeAt);
        var writer = new StringWriter();
        StatusFormatter.Write(writer, [run], at.AddMinutes(5));
        var lines = writer.ToString().Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).ToList();

        var active = lines.IndexOf("Active");
        Assert.Contains($"Paused until {resumeAt.ToLocalTime():yyyy-MM-dd HH:mm}", lines[active + 1]);
        Assert.Equal("Finished", lines[active + 2]);
    }

    [Fact]
    public async Task Resume_reports_not_found_and_conflict_with_an_error_exit()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var run = await factory.SeedRunAsync(RunState.Failed, "text", "T", PbiSnapshot.Create("body"), failureReason: "boom");

        var unknown = await RunAsync(factory.Directory, ["resume", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));

        var refused = await RunAsync(factory.Directory, ["resume", run.Id.ToString()]);
        Assert.Equal(1, refused.Exit);
        Assert.Contains("Only a paused run can be resumed", refused.Err);
        Assert.Equal("", refused.Out);
    }

    private static async Task<(WebApplication App, int Port, List<(string Path, string Body)> Requests)> StartStubAsync()
    {
        var port = TestPorts.Free();
        var requests = new List<(string Path, string Body)>();
        var app = WebApplication.CreateBuilder().Build();
        app.Urls.Add($"http://127.0.0.1:{port}");
        var dto = new RunDto(1, "text", "Job", "Queued", null, "sha", DateTimeOffset.UnixEpoch, null, null, null, 0, 0);
        var json = System.Text.Json.JsonSerializer.Serialize(dto, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            lock (requests) requests.Add((context.Request.Path.Value ?? "", body));
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(json);
        });
        await app.StartAsync();
        return (app, port, requests);
    }

    private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

    [Fact]
    public async Task Fix_posts_the_findings_note_and_all_flag()
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port),
            ["fix", "7", "--finding", "12:0", "--finding", "12:criterion:AC2", "--note", "please fix"]);

        Assert.Equal(0, result.Exit);
        var request = Assert.Single(requests);
        Assert.Equal("/api/runs/7/fix", request.Path);
        var body = System.Text.Json.JsonSerializer.Deserialize<FixRequest>(request.Body, Web)!;
        Assert.Equal(["12:0", "12:criterion:AC2"], body.Findings);
        Assert.False(body.All);
        Assert.Equal("please fix", body.Note);
    }

    [Fact]
    public async Task Fix_all_posts_the_all_flag()
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port), ["fix", "7", "--all"]);

        Assert.Equal(0, result.Exit);
        var request = Assert.Single(requests);
        var body = System.Text.Json.JsonSerializer.Deserialize<FixRequest>(request.Body, Web)!;
        Assert.True(body.All);
        Assert.Empty(body.Findings);
    }

    [Fact]
    public async Task Accept_posts_the_note()
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port), ["accept", "7", "--note", "good enough"]);

        Assert.Equal(0, result.Exit);
        var request = Assert.Single(requests);
        Assert.Equal("/api/runs/7/accept", request.Path);
        Assert.Equal("good enough", System.Text.Json.JsonSerializer.Deserialize<AcceptRequest>(request.Body, Web)!.Note);
    }

    [Fact]
    public async Task Retry_posts_the_note()
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port), ["retry", "7", "--note", "once more"]);

        Assert.Equal(0, result.Exit);
        Assert.Equal("Retrying run #7.", result.Out.TrimEnd());
        var request = Assert.Single(requests);
        Assert.Equal("/api/runs/7/retry", request.Path);
        Assert.Equal("once more", System.Text.Json.JsonSerializer.Deserialize<RetryRequest>(request.Body, Web)!.Note);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("clean")]
    [InlineData("handoff")]
    public async Task Retry_posts_explicit_mode_source_and_note(string mode)
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port), ["retry", "7", "--mode", mode,
            "--plan", "2", "--task", "4", "--execution", "99", "--note", "continue here"]);
        Assert.Equal(0, result.Exit);
        var sent = Assert.Single(requests);
        Assert.Equal("/api/runs/7/retry", sent.Path);
        var request = System.Text.Json.JsonSerializer.Deserialize<RetryRequest>(sent.Body, Web)!;
        Assert.Equal(mode, request.Mode);
        Assert.Equal(new RecoverySourceDto(2, 4, 99), request.Source);
        Assert.Equal("continue here", request.Note);
    }

    [Fact]
    public async Task Retry_model_requires_an_explicit_resume_and_is_sent_outside_the_note()
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var dir = DirectoryForPort(port);
        string[] args = ["retry", "7", "--model", "strong", "--plan", "1", "--task", "7", "--execution", "3114"];
        Assert.Equal(1, (await RunAsync(dir, args)).Exit);
        Assert.Equal(1, (await RunAsync(dir, [.. args, "--mode", "clean"])).Exit);
        Assert.Equal(1, (await RunAsync(dir, [.. args, "--mode", "handoff"])).Exit);
        Assert.Empty(requests);
        Assert.Equal(0, (await RunAsync(dir, [.. args, "--mode", "resume"])).Exit);
        var request = System.Text.Json.JsonSerializer.Deserialize<RetryRequest>(Assert.Single(requests).Body, Web)!;
        Assert.Equal("strong", request.Model);
        Assert.Null(request.Note);
        Assert.Equal("resume", request.Mode);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("handoff")]
    public async Task Explicit_retry_requires_a_complete_source_before_sending_anything(string mode)
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port), ["retry", "7", "--mode", mode]);
        Assert.Equal(1, result.Exit);
        Assert.Contains("--execution", result.Err);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task Each_cli_action_records_exactly_one_intervention_and_proceed_records_both_runs()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos);

        var toStop = await ApiTests.SeedPausedTextRunAsync(factory);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["stop", toStop.Id.ToString()])).Exit);
        Assert.Equal(["stop"], await ApiTests.InterventionKindsAsync(factory, toStop.Id));

        var toResume = await ApiTests.SeedPausedTextRunAsync(factory);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["resume", toResume.Id.ToString()])).Exit);
        Assert.Equal(["resume"], await ApiTests.InterventionKindsAsync(factory, toResume.Id));

        var failed = await ApiTests.SeedFailedRepoRunAsync(factory);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["retry", failed.Id.ToString(), "--note", "again"])).Exit);
        Assert.Equal(["retry"], await ApiTests.InterventionKindsAsync(factory, failed.Id));

        var toAccept = await ApiTests.SeedReviewFailedTextRunAsync(factory);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["accept", toAccept.Id.ToString()])).Exit);
        Assert.Equal(["accept"], await ApiTests.InterventionKindsAsync(factory, toAccept.Id));

        var toFix = await ApiTests.SeedReviewFailedForFixAsync(factory);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["fix", toFix.Id.ToString(), "--all"])).Exit);
        Assert.Equal(["fix"], await ApiTests.InterventionKindsAsync(factory, toFix.Id));

        var original = await ApiTests.SeedNeedsClarificationAsync(factory);
        Assert.Equal(0, (await RunAsync(factory.Directory, ["proceed", original.Id.ToString()])).Exit);
        var newRun = Assert.Single(await factory.Store.ListRunsAsync(), r => r.ProceedsFrom == original.Id);
        Assert.Equal(["proceed"], await ApiTests.InterventionKindsAsync(factory, newRun.Id));
        Assert.Equal(["proceed"], await ApiTests.InterventionKindsAsync(factory, original.Id));
    }

    [Fact]
    public async Task A_refused_cli_retry_records_no_intervention()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("body"));

        Assert.Equal(1, (await RunAsync(factory.Directory, ["retry", run.Id.ToString()])).Exit);
        Assert.Equal(1, (await RunAsync(factory.Directory, ["stop", "99"])).Exit);

        Assert.Empty(await factory.Store.ListInterventionsAsync(run.Id));
        Assert.Empty(await factory.Store.ListInterventionsAsync(99));
    }

    [Fact]
    public async Task Retry_reports_not_found_and_refusal()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("body"));

        var unknown = await RunAsync(factory.Directory, ["retry", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));

        var refused = await RunAsync(factory.Directory, ["retry", run.Id.ToString()]);
        Assert.Equal(1, refused.Exit);
        Assert.Contains("Only a failed or stopped run can be retried.", refused.Err);
    }

    [Fact]
    public async Task Unblock_posts_the_note()
    {
        var (app, port, requests) = await StartStubAsync();
        await using var _ = app;
        var result = await RunAsync(DirectoryForPort(port), ["unblock", "7", "--note", "it is published"]);

        Assert.Equal(0, result.Exit);
        Assert.Equal("Unblocking run #7.", result.Out.TrimEnd());
        var request = Assert.Single(requests);
        Assert.Equal("/api/runs/7/unblock", request.Path);
        Assert.Equal("it is published", System.Text.Json.JsonSerializer.Deserialize<UnblockRequest>(request.Body, Web)!.Note);
    }

    [Fact]
    public async Task Unblock_reports_not_found_and_refusal()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("body"));

        var unknown = await RunAsync(factory.Directory, ["unblock", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));

        var refused = await RunAsync(factory.Directory, ["unblock", run.Id.ToString()]);
        Assert.Equal(1, refused.Exit);
        Assert.Contains("Only a blocked run can be unblocked.", refused.Err);
    }

    [Fact]
    public async Task Fix_without_a_selection_prints_a_message_and_exits_1()
    {
        var result = await RunAsync(NewDirectory(), ["fix", "7"]);
        Assert.Equal((1, "Give --all or at least one --finding."), (result.Exit, result.Err.TrimEnd()));
    }

    [Fact]
    public async Task Fix_and_accept_report_not_found_and_refusal()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("body"));

        var unknown = await RunAsync(factory.Directory, ["fix", "99", "--all"]);
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));
        var unknownAccept = await RunAsync(factory.Directory, ["accept", "99"]);
        Assert.Equal((1, "Run #99 not found."), (unknownAccept.Exit, unknownAccept.Err.TrimEnd()));

        var refusedFix = await RunAsync(factory.Directory, ["fix", run.Id.ToString(), "--all"]);
        Assert.Equal(1, refusedFix.Exit);
        Assert.Contains("Only a run whose review failed can be sent back.", refusedFix.Err);
        var refusedAccept = await RunAsync(factory.Directory, ["accept", run.Id.ToString()]);
        Assert.Equal(1, refusedAccept.Exit);
        Assert.Contains("Only a run whose review failed can be accepted.", refusedAccept.Err);
    }

    [Fact]
    public async Task Shutdown_command_stops_the_factory()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var stopped = new TaskCompletionSource();
        factory.App.Lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());

        var result = await RunAsync(factory.Directory, ["shutdown"]);
        Assert.Equal(0, result.Exit);
        Assert.Equal("Factory is shutting down.", result.Out.TrimEnd());
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}

internal static class HttpClientRunExtensions
{
    public static Task<RunDetailDto?> GetFromJsonAsyncRun(this HttpClient http, long id) =>
        System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<RunDetailDto>(http, $"/api/runs/{id}");
}
