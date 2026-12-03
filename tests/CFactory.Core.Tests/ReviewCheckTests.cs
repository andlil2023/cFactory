using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReviewCheckTests
{
    private sealed class RecordingServices : IAttemptServices
    {
        public string? Prompt { get; private set; }

        public Task WriteAsync(string kind, string text) => Task.CompletedTask;

        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
            IReadOnlyList<string> notes, CancellationToken ct)
        {
            Prompt = prompt;
            return Task.FromResult(new CheckAgentRun(1, "{\"summary\":\"fine\",\"findings\":[]}", []));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_final_review_step_runs_only_for_a_specification_with_criteria(bool hasSpecification, bool hasCriteria)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", @"C:\repos\r");
        var criteria = hasCriteria ? [new Criterion("AC1", "does a thing", null, CriterionCheck.Test, null)] : new List<Criterion>();
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            Specification = hasSpecification ? new Specification(5, SpecificationOutcome.Clear, "s", criteria, [], []) : null,
        };

        var repo = new RepoConfig { Path = @"C:\repos\r" };
        var plan = await new ReviewPanelStep(store, new FakeWorkspaceProvider(), new FactoryConfig(), repo, "")
            .PrepareAsync(context, CancellationToken.None);

        Assert.Equal(hasSpecification && hasCriteria, plan.Entries.Count == 1);
    }

    private static async Task<string> ReviewPromptAsync(Specification? specification)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", @"C:\repos\r");
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            Specification = specification,
        };
        var services = new RecordingServices();

        await new ReviewCheck(store, new FakeWorkspaceProvider(), []).CheckAsync(context, new AttemptInfo(1, []), services,
            CancellationToken.None);

        return services.Prompt!;
    }

    private sealed class VerdictServices(params string[] responses) : IAttemptServices
    {
        private int index;
        public Task WriteAsync(string kind, string text) => Task.CompletedTask;
        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
            IReadOnlyList<string> notes, CancellationToken ct) => Task.FromResult(new CheckAgentRun(1, responses[index++], []));
    }

    [Fact]
    public void History_matches_only_blockers_by_file_and_identifier()
    {
        var old = new ReviewFinding(RuleSeverity.Must, "R1", "a", 1, "old", "fix", "AC1");
        var criterion = new ReviewFinding(RuleSeverity.Must, null, "b", 1, "old", null, "AC2");
        var advice = new ReviewFinding(RuleSeverity.Should, "R2", "c", 1, "advice", null);
        var noId = new ReviewFinding(RuleSeverity.Must, null, "d", 1, "old", null);
        var noFile = new ReviewFinding(RuleSeverity.Must, "R3", null, 1, "old", null);
        var earlier = new[] { new Review(1, 1, false, "", [], [old, criterion, advice, noId, noFile]), new Review(2, 2, true, "", [], []) };
        var findings = new[]
        {
            old with { Severity = RuleSeverity.Should, Rule = "r1", Criterion = "different", Line = 99, Problem = "changed", Fix = "changed" },
            criterion with { Criterion = "ac2" }, old with { File = "A" }, old with { Rule = "other" },
            old with { Rule = null }, criterion with { Rule = "R1" }, old with { File = null },
            criterion with { Criterion = null }, advice,
            criterion with { Criterion = "AC3" }, noId, noId with { Criterion = "AC4" },
            noFile, noFile with { File = "e" },
        };
        var labeled = ReviewFindingHistory.Annotate(findings, earlier);
        Assert.Equal(new[] { "repeat", "repeat", "new", "new", "new", "new", "new", "new", "new",
            "new", "new", "new", "new", "new" }, labeled.Select(f => f.History));
        Assert.Equal(99, labeled[0].Line);
        Assert.Equal("changed", labeled[0].Problem);
    }

    [Theory]
    [InlineData(false, "must", false, null)]
    [InlineData(true, "must", false, "new")]
    [InlineData(true, "must", true, "repeat")]
    [InlineData(true, "should", true, "repeat")]
    public async Task Task_history_labels_do_not_change_the_decision(bool later, string severity, bool match, string? label)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", @"C:\repos\r");
        var other = await store.AddRunAsync("pbi:43", "other", PbiSnapshot.Create("body"), "r", @"C:\repos\r");
        var blocker = new ReviewFinding(RuleSeverity.Must, "R1", "a", 1, "old", null);
        await store.AddReviewAsync(other.Id, new Review(1, 1, false, "other run", [], [blocker], Task: 2));
        await store.AddReviewAsync(run.Id, new Review(1, 1, false, "other task", [], match ? [blocker] : [], Task: 1));
        if (later) await store.AddReviewAsync(run.Id, StoredReview(1, 2, "prior task review"));
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            TaskNumber = 2,
        };
        var json = $$"""{"summary":"s","findings":[{"severity":"{{severity}}","rule":"r1","file":"a","problem":"problem"}]}""";
        var feedback = await new ReviewCheck(store, new FakeWorkspaceProvider(), []).CheckAsync(context, new AttemptInfo(2, []),
            new VerdictServices("unreadable", json), CancellationToken.None);
        var saved = (await store.ListReviewsAsync(run.Id)).Last();
        Assert.Equal(label, Assert.Single(saved.Findings).History);
        Assert.Equal(severity == "should", saved.Approved);
        Assert.Equal(severity == "must", feedback is not null);
    }

    [Fact]
    public async Task Earlier_rule_overridden_blocker_is_repeated_on_a_later_task_review()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", @"C:\repos\r");
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            TaskNumber = 2,
            Rules = new RuleSet([new Rule("R1", RuleKind.Review, RuleSeverity.Must, [], [], "rule")], []),
        };
        var check = new ReviewCheck(store, new FakeWorkspaceProvider(), []);
        const string first = """{"summary":"first","findings":[{"severity":"should","rule":"R1","file":"a","problem":"old"}]}""";
        const string second = """{"summary":"second","findings":[{"severity":"should","rule":"r1","file":"a","problem":"different"}]}""";

        var firstFeedback = await check.CheckAsync(context, new AttemptInfo(1, []), new VerdictServices(first), CancellationToken.None);
        var earlier = Assert.Single(await store.ListReviewsAsync(run.Id));
        Assert.Equal(RuleSeverity.Must, Assert.Single(earlier.Findings).Severity);
        Assert.Null(earlier.Findings[0].History);
        Assert.NotNull(firstFeedback);

        var secondFeedback = await check.CheckAsync(context, new AttemptInfo(2, []), new VerdictServices(second), CancellationToken.None);
        var later = (await store.ListReviewsAsync(run.Id)).Last();
        var finding = Assert.Single(later.Findings);
        Assert.Equal(RuleSeverity.Must, finding.Severity);
        Assert.Equal("repeat", finding.History);
        Assert.False(later.Approved);
        Assert.NotNull(secondFeedback);
    }

    private static Review StoredReview(int attempt, int? task, string summary) =>
        new(attempt, 1, false, summary, [], [], Task: task);

    private static TaskScope Scope() =>
        new(new PlanTask(2, 1, "Second", "Do second.", ["AC1"], []), 2, 2,
            [new PlanTask(1, 1, "First", "Do first.", ["AC1"], [], TaskState.Done, "0123456789"),
             new PlanTask(2, 1, "Second", "Do second.", ["AC1"], [])], null);

    [Fact]
    public async Task Only_the_reviews_of_the_same_task_reach_the_prompt()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", @"C:\repos\r");
        await store.AddReviewAsync(run.Id, StoredReview(1, 1, "summary of task one"));
        await store.AddReviewAsync(run.Id, StoredReview(1, 2, "summary of task two"));
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            TaskNumber = 2,
            Scope = Scope(),
        };
        var services = new RecordingServices();

        await new ReviewCheck(store, new FakeWorkspaceProvider(), []).CheckAsync(context, new AttemptInfo(2, []), services,
            CancellationToken.None);

        var prompt = services.Prompt ?? "";
        var previous = prompt[prompt.IndexOf("<previous_reviews>", StringComparison.Ordinal)..];
        Assert.Contains("summary of task two", previous);
        Assert.DoesNotContain("summary of task one", prompt);
        Assert.Contains("<task>", prompt);
    }

    [Fact]
    public async Task The_stored_review_carries_the_task()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", @"C:\repos\r");
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            TaskNumber = 3,
        };

        await new ReviewCheck(store, new FakeWorkspaceProvider(), []).CheckAsync(context, new AttemptInfo(1, []),
            new RecordingServices(), CancellationToken.None);

        var stored = Assert.Single(await store.ListReviewsAsync(run.Id));
        Assert.Equal(3, stored.Task);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_claims_never_attest_to_unrun_checks_and_fix_rounds_keep_their_existing_contract(bool fixRound)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("body"), "r", @"C:\repos\r");
        var finding = new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "Missing evidence", "Prove it");
        await store.AddReviewAsync(run.Id, new Review(1, 77, false, "reject", [], [finding], Task: 1));
        await store.AddFeedbackAsync(run.Id, "implement", ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 77), 1);
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            TaskNumber = 1,
            FixRound = fixRound ? 1 : null,
        };
        var services = new RecordingServices();
        var final = fixRound ? "existing free-text fix explanation" :
            """{"dispositions":[{"id":"R77-B1","status":"disputed","justification":"Inspect the existing guard"}]}""";
        var command = new VerifyCommand { Name = "configured-only", Command = "check", Env = new() { ["TOKEN"] = "private-sentinel-not-for-review" } };
        var feedback = await new ReviewCheck(store, new FakeWorkspaceProvider(), [command])
            .CheckAsync(context, new AttemptInfo(2, [], final), services, CancellationToken.None);
        Assert.Null(feedback);
        Assert.NotNull(services.Prompt);
        Assert.DoesNotContain("private-sentinel-not-for-review", services.Prompt);
        if (fixRound) Assert.DoesNotContain("<task_repair_claims>", services.Prompt);
        else
        {
            using var claims = System.Text.Json.JsonDocument.Parse(services.Prompt.Split("<task_repair_claims>")[1].Split("</task_repair_claims>")[0]);
            Assert.Empty(claims.RootElement.GetProperty("factoryVerification").EnumerateArray());
            Assert.Equal("disputed", Assert.Single(claims.RootElement.GetProperty("dispositions").EnumerateArray()).GetProperty("status").GetString());
            Assert.Contains("an empty list supplies no verification proof", services.Prompt);
        }
    }

    [Fact]
    public async Task The_review_gets_the_specification_of_the_run()
    {
        var spec = new Specification(5, SpecificationOutcome.Clear, "restated",
            [new Criterion("AC1", "does a thing", null, CriterionCheck.Test, null)], [], []);

        var with = await ReviewPromptAsync(spec);
        var without = await ReviewPromptAsync(null);

        Assert.Contains(SpecificationPrompt.Block(spec), with);
        Assert.DoesNotContain("<specification>", without);
    }
}
