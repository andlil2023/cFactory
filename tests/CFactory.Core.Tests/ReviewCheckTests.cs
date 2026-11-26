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
