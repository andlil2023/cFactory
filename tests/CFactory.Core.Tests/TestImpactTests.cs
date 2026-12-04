using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TestImpactTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly SelectedTest Consumer = new("CFactory.Host.Tests", "Consumer.Tests.DependencyRegression");
    private static ImpactSelection Selection(params ImpactTest[] tests) => new(true, null, tests, []);

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    [InlineData(false, "Only documentation changed; runtime untouched", true)]
    public void Empty_selection_requires_nonbehavioral_explanation_and_no_uncovered_AC(bool changed, string? reason, bool allowed)
    {
        var selection = new ImpactSelection(changed, reason, [], []);
        Assert.Equal(allowed, TestImpactEvidence.Validate(selection, [], []) is null);
        Assert.NotNull(TestImpactEvidence.Validate(selection, ["AC1"], []));
    }

    [Fact]
    public void Gaps_unknown_projects_missing_reasons_and_unknown_ACs_cannot_authorize_execution()
    {
        Assert.NotNull(TestImpactEvidence.Validate(new(true, null, [], ["Missing focused test"]), ["AC1"], [Consumer.Project]));
        Assert.NotNull(TestImpactEvidence.Validate(Selection(new ImpactTest(Consumer, "", ["AC1"])), ["AC1"], [Consumer.Project]));
        Assert.NotNull(TestImpactEvidence.Validate(Selection(new ImpactTest(Consumer, "dependency", ["wrong"])), ["AC1"], [Consumer.Project]));
        Assert.NotNull(TestImpactEvidence.Validate(Selection(new ImpactTest(Consumer, "dependency", ["AC1"])), ["AC1"], []));
        Assert.Null(TestImpactEvidence.Parse("{\"tests\":[],\"gaps\":[]}"));
    }

    [Theory]
    [InlineData(SelectedTestOutcome.Failed)]
    [InlineData(SelectedTestOutcome.Skipped)]
    [InlineData(SelectedTestOutcome.NotFound)]
    [InlineData(SelectedTestOutcome.VerificationError)]
    public void A_command_success_or_test_name_is_not_passing_AC_evidence(SelectedTestOutcome outcome)
    {
        var selection = Selection(new ImpactTest(Consumer, "AC behavior", ["AC1"]));
        var actual = new SelectedTestActual(Consumer.Method, Consumer.Method, outcome);
        var test = new SelectedTestEvidence(Consumer, outcome, [actual]);
        var report = TestImpactEvidence.Reconcile(1, 1, selection, ["AC1"], new([new(Consumer.Project, [test], [actual], null)]));
        Assert.False(report.Satisfied);
        Assert.Equal(outcome, Assert.Single(Assert.Single(report.Criteria).Tests).Outcome);
        Assert.False(TestImpactEvidence.Reconcile(1, 1, selection, ["AC1"], new([])).Satisfied);
    }

    [Fact]
    public async Task Diff_selection_crosses_project_dependency_without_running_consumers_whole_suite()
    {
        using var f = new Fixture();
        f.Services.Selection = Selection(new ImpactTest(Consumer, "Core API change affects Host consumer; regression checks AC1", ["AC1"]));
        Assert.Null(await f.Check.CheckAsync(f.Context, new(1, []), f.Services, default));
        Assert.Equal(ToolProfile.WorktreeRead, f.Services.Tools);
        Assert.Contains("actual delivered diff", f.Services.Prompt);
        Assert.Contains("CFactory.Core.Tests", f.Services.Prompt);
        Assert.Equal(2, f.Commands.Count); // selected-project build and bounded VSTest execution, not a project test run
        Assert.Equal("build", f.Commands[0].Args[0]);
        Assert.Contains("/TestCaseFilter:FullyQualifiedName=" + Consumer.Method, f.Commands[1].Args);
        Assert.DoesNotContain(f.Commands, c => c.Args.FirstOrDefault() == "test");
        var report = f.Context.TestImpact!;
        Assert.True(report.Satisfied);
        Assert.Equal(SelectedTestOutcome.Passed, Assert.Single(Assert.Single(report.Criteria).Tests).Outcome);
        Assert.Empty(report.Regressions);
        Assert.Contains(f.Services.Output, o => o.Kind == "test-impact-evidence");
    }

    [Fact]
    public async Task Missing_AC_test_rejects_then_repair_reselects_changed_diff_and_passes()
    {
        using var f = new Fixture();
        f.Services.Selection = new(true, null, [], ["AC1 needs a focused test"]);
        var feedback = await f.Check.CheckAsync(f.Context, new(1, []), f.Services, default);
        Assert.Equal("test-evidence-gap", feedback!.Reason);
        Assert.Empty(f.Commands);
        f.Workspaces.Diff = "repaired actual delivered diff with new focused test";
        f.Services.Selection = Selection(new ImpactTest(Consumer, "New focused test demonstrates AC1", ["AC1"]));
        Assert.Null(await f.Check.CheckAsync(f.Context, new(2, []), f.Services, default));
        Assert.Equal(2, f.Services.Calls);
        Assert.Contains("repaired actual delivered diff", f.Services.Prompt);
        Assert.True(f.Context.TestImpact!.Satisfied);
        Assert.True(f.Context.TestImpact.GapRetrySeconds >= 0);
    }

    [Fact]
    public async Task Normal_attempt_loop_repairs_gap_instead_of_waiving_evidence()
    {
        using var f = new Fixture();
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", f.Root);
        var context = new RunContext(run with { FinalVerificationEnrolled = true }, f.Root)
        {
            Workspace = f.Context.Workspace, Specification = f.Context.Specification, TaskNumber = 1
        };
        var runner = new FakeAgentRunner();
        runner.AnswersInvestigation = false;
        var selections = 0;
        runner.Handler = (call, _, _) => Task.FromResult(call.Request.Role == "test-impact"
            ? new AgentResult(true, null, 0, 0, JsonSerializer.Serialize(++selections == 1
                ? new ImpactSelection(true, null, [], ["Add test for AC1"])
                : Selection(new ImpactTest(Consumer, "Repair focused AC1 test", ["AC1"])), Json))
            : new AgentResult(true, null, 0, 0, "implemented"));
        var steps = new StepRunner(store, runner, f.Workspaces, new FactoryConfig { MaxAttempts = 2, MaxVerifyRepairs = 1 }, _ => Task.CompletedTask);
        var end = await steps.RunAgentStepAsync(new ImplementStep([f.Check]), context, default);
        Assert.Null(end);
        Assert.Equal(2, selections);
        Assert.Contains(await store.ListExecutionsAsync(run.Id), e => e.Stage == "implement-repair");
        Assert.Contains(await store.ListFeedbackAsync(run.Id), item => item.Feedback.Source == "test-impact");
        Assert.True(context.TestImpact!.Satisfied);
    }

    [Fact]
    public async Task Regressions_are_reported_separately_and_readonly_diff_mutation_rejects_selection()
    {
        using var f = new Fixture();
        var regression = new SelectedTest("CFactory.Core.Tests", "Core.Tests.Regression");
        f.Services.Selection = Selection(new(Consumer, "AC1", ["AC1"]), new(regression, "source regression", []));
        Assert.Null(await f.Check.CheckAsync(f.Context, new(1, []), f.Services, default));
        Assert.Equal(regression, Assert.Single(f.Context.TestImpact!.Regressions).Request);
        f.Services.OnSelection = () => f.Workspaces.Diff = "changed by misconfigured agent";
        Assert.NotNull(await f.Check.CheckAsync(f.Context, new(2, []), f.Services, default));
    }

    [Fact]
    public void Targets_cannot_build_or_test_original_checkout_instead_of_delivered_worktree()
    {
        using var f = new Fixture();
        var projects = new Dictionary<string, SelectedTestDiscoveryTarget>(f.Pilot.Projects);
        projects[Consumer.Project] = projects[Consumer.Project] with { AssemblyPath = "../original-checkout/stale.dll" };
        Assert.Throws<InvalidOperationException>(() => (f.Pilot with { Projects = projects }).Targets(f.Root));
    }

    [Fact]
    public void Pilot_keeps_nontest_checks_review_and_full_final_commands_while_other_repos_remain_unchanged()
    {
        using var f = new Fixture();
        VerifyCommand[] verify = [new() { Name = "build", Command = "dotnet", Args = ["build"] },
            new() { Name = "tests", Command = "dotnet", Args = ["test"] }];
        var config = new FactoryConfig { Repos = new() { ["r"] = new() { Path = f.Root, Verify = [.. verify], TestImpact = f.Pilot } } };
        var store = new InMemoryRunStore();
        var run = f.Context.Run;
        var rules = new RulesLocation(f.Root, false);
        var selected = new PipelineSelector(store, f.Workspaces, config, f.Root, f, rules).For(run).OfType<TaskLoopStep>().Single();
        Assert.Single(selected.Implement.Checks.OfType<VerifyCommandCheck>());
        Assert.Single(selected.Implement.Checks.OfType<TestImpactCheck>());
        Assert.Single(selected.Implement.Checks.OfType<ReviewCheck>());
        Assert.NotNull(selected.FinalVerificationCommands);
        config.Repos["r"] = config.Repos["r"] with { TestImpact = null };
        var ordinary = new PipelineSelector(store, f.Workspaces, config, f.Root, f, rules).For(run).OfType<TaskLoopStep>().Single();
        Assert.Equal(2, ordinary.Implement.Checks.OfType<VerifyCommandCheck>().Count());
        Assert.Empty(ordinary.Implement.Checks.OfType<TestImpactCheck>());
    }

    [Fact]
    public async Task Reviewer_receives_actual_AC_outcomes_and_pilot_verification_boundary()
    {
        using var f = new Fixture();
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", f.Root);
        f.Context.Run = run with { FinalVerificationEnrolled = true };
        f.Services.Selection = Selection(new ImpactTest(Consumer, "proves consumer AC1", ["AC1"]));
        Assert.Null(await f.Check.CheckAsync(f.Context, new(1, []), f.Services, default));
        Assert.Null(await new ReviewCheck(store, f.Workspaces, []).CheckAsync(f.Context, new(1, []), f.Services, default));
        Assert.Contains("<test_impact_evidence>", f.Services.Prompt);
        Assert.Contains("\"outcome\":\"Passed\"", f.Services.Prompt);
        Assert.Contains("AC1", f.Services.Prompt);
        Assert.Contains("selected execution replaces task-level project test runs", f.Services.Prompt);
    }

    [Fact]
    public void Selection_miss_requires_unexecuted_method_not_merely_unrequested_theory_row()
    {
        var row = Consumer with { CaseName = "row2" };
        Assert.True(TestImpactMisses.IsUnselected(row, Selection()));
        Assert.False(TestImpactMisses.IsUnselected(row, Selection(new ImpactTest(Consumer with { CaseName = "row1" }, "reason", []))));
    }

    [Fact]
    public void Confirmed_misses_require_actual_final_failure_original_task_and_specific_causal_trace()
    {
        var failed = new TestImpactFinalFailure("candidate", Consumer);
        var miss = new ConfirmedSelectionMiss("candidate", Consumer, 1, "Host consumes changed Core API",
            "Core.Service now drops reply", "Host regression expects reply; new Core branch returns empty");
        var accepted = new Dictionary<int, TestImpactReport>
        {
            [1] = new(1, 1, new(false, "Documentation", [], []), new([]), [], [], 1, 0, null)
        };
        Assert.True(TestImpactMisses.IsConfirmed(miss, [failed], accepted));
        Assert.False(TestImpactMisses.IsConfirmed(miss, [], accepted));
        Assert.False(TestImpactMisses.IsConfirmed(miss with { Task = 2 }, [failed], accepted));
        Assert.False(TestImpactMisses.IsConfirmed(miss with { FailureMechanism = "" }, [failed], accepted));
        Assert.False(TestImpactMisses.IsConfirmed(miss with { ChangeEvidence = "" }, [failed], accepted));
        Assert.False(TestImpactMisses.IsConfirmed(miss with { Candidate = "unrelated" }, [failed], accepted));
        accepted[1] = accepted[1] with { Selection = Selection(new ImpactTest(Consumer, "selected", [])) };
        Assert.False(TestImpactMisses.IsConfirmed(miss, [failed], accepted));
    }

    [Fact]
    public void Final_suite_capture_preserves_scope_and_settings_without_duplicate_result_flags()
    {
        var args = FinalVerificationGate.WithResultCapture(
            ["test", "CFactory.slnx", "--logger", "console", "--logger", "trx;LogFileName=old.trx",
                "--results-directory", "old", "--", "RunConfiguration.MaxCpuCount=1"], "new");
        Assert.Equal(new[] { "test", "CFactory.slnx", "--logger", "console", "--logger", "trx;LogFilePrefix=final",
            "--results-directory", "new", "--", "RunConfiguration.MaxCpuCount=1" }, args);
    }

    [Fact]
    public void Final_TRX_failure_capture_requires_unambiguous_pilot_assembly_and_actual_failed_outcome()
    {
        using var f = new Fixture();
        var trx = System.Xml.Linq.XDocument.Parse(SelectedTestExecutionTests.Trx([(Consumer.Method, "Failed"), ("Other.Tests.Pass", "Passed")]));
        var ns = trx.Root!.Name.Namespace;
        foreach (var unit in trx.Descendants(ns + "UnitTest"))
            unit.SetAttributeValue("storage", f.Pilot.Projects[Consumer.Project].AssemblyPath);
        var path = Path.Combine(f.Root, "final.trx");
        trx.Save(path);
        var failures = TestImpactMisses.ReadFailures("candidate", f.Root, f.Pilot.Projects);
        var failure = Assert.Single(failures);
        Assert.Equal(Consumer.Method, failure.Test.Method);
        Assert.Equal(Consumer.Project, failure.Test.Project);
        Assert.Equal("candidate", failure.Candidate);
        File.WriteAllText(path, "unreadable TRX");
        Assert.Empty(TestImpactMisses.ReadFailures("candidate", f.Root, f.Pilot.Projects));
    }

    private sealed class Services : IAttemptServices
    {
        public ImpactSelection Selection { get; set; } = new(true, null, [], []);
        public string Prompt { get; private set; } = "";
        public ToolProfile Tools { get; private set; }
        public int Calls { get; private set; }
        public Action? OnSelection { get; set; }
        public List<AgentOutput> Output { get; } = [];
        public Task WriteAsync(string kind, string text) { Output.Add(new(kind, text)); return Task.CompletedTask; }
        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt, IReadOnlyList<string> notes, CancellationToken ct)
        {
            if (stepName == "review")
            {
                Prompt = prompt;
                return Task.FromResult(new CheckAgentRun(2, "{\"summary\":\"ok\",\"findings\":[]}", []));
            }
            Assert.Equal("test-impact", stepName);
            Assert.Equal("test-impact", role);
            Tools = tools; Prompt = prompt; Calls++; OnSelection?.Invoke();
            return Task.FromResult(new CheckAgentRun(1, JsonSerializer.Serialize(Selection, Json), []));
        }
    }

    private sealed class Fixture : ICommandRunner, IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "cf-impact-" + Guid.NewGuid().ToString("N"));
        public FakeWorkspaceProvider Workspaces { get; } = new() { Diff = "actual delivered diff of Core API" };
        public Services Services { get; } = new();
        public List<CommandRequest> Commands { get; } = [];
        public TestImpactPilot Pilot { get; }
        public RunContext Context { get; }
        public TestImpactCheck Check { get; }
        public Fixture()
        {
            var projects = new Dictionary<string, SelectedTestDiscoveryTarget>();
            foreach (var area in new[] { "Agents", "Core", "Dashboard", "Host", "Storage", "Workspaces" })
            {
                var name = "CFactory." + area + ".Tests";
                var dir = Path.Combine(Root, name);
                Directory.CreateDirectory(dir);
                string Touch(string file) { var path = Path.Combine(dir, file); File.WriteAllText(path, ""); return path; }
                projects[name] = new(Touch(name + ".csproj"), "net10.0", Touch(name + ".dll"), Touch("vstest.console.dll"),
                    Touch("xunit.testadapter.dll"), "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>");
            }
            Pilot = new() { Replaces = ["tests"], AssignedProjects = ["CFactory.Core.Tests"], Projects = projects };
            var run = new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: Root, FinalVerificationEnrolled: true);
            Context = new(run, Root)
            {
                Workspace = new(Root, Root, "branch", Root, "gitdir: fake"), TaskNumber = 1,
                Specification = new(1, SpecificationOutcome.Clear, "summary", [new("AC1", "consumer behavior", null, CriterionCheck.Test, null)], [], [])
            };
            var executor = new SelectedTestExecutor(this, (target, filter) => Task.FromResult(new SelectedTestDiscoveryResult(target, filter,
                filter.Split('|').Select(s => new DiscoveredSelectedTest(s[19..], s[19..])).ToArray(), true, null)));
            Check = new(Pilot, Workspaces, this, executor);
        }
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Commands.Add(request);
            if (request.Args.FirstOrDefault() != "build")
            {
                var directory = request.Args.Single(a => a.StartsWith("/ResultsDirectory:"))[18..];
                var names = request.Args.Single(a => a.StartsWith("/TestCaseFilter:"))[16..].Split('|').Select(s => s[19..]);
                File.WriteAllText(Path.Combine(directory, "results.trx"), SelectedTestExecutionTests.Trx(names.Select(n => (n, "Passed"))));
            }
            return Task.FromResult(new CommandResult(0, false, TimeSpan.Zero));
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
