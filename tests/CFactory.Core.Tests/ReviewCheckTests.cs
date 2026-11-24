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
