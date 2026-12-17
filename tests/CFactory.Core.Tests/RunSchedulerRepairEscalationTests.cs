using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    /// <summary>Run 117: the same model was sent the same failing test five times.</summary>
    [Theory]
    [InlineData(true, "same failure", "same failure", new[] { "weak", "weak", "strong" })]
    [InlineData(true, "first failure", "another failure", new[] { "weak", "weak", "weak" })]
    [InlineData(false, "same failure", "same failure", new[] { "weak", "weak", "weak" })]
    public async Task A_repeated_verification_failure_is_repaired_by_the_escalation_model(bool configured, string first,
        string second, string[] models)
    {
        var pi = new PiConfig { DefaultModel = "other", Models = new() { ["implement"] = "weak" } };
        if (configured) pi.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 1, maxVerifyRepairs: 3, pi: pi);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Pass());
        h.Commands.On(Test, FakeCommand.Fail(1, first), FakeCommand.Fail(1, second), FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(models, h.Runner.Requests.Select(r => r.Model));
        var repairs = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement-repair").ToList();
        Assert.Equal(models.Skip(1), repairs.Select(e => e.Model));
        var notes = new List<string>();
        foreach (var e in await h.Store.ListExecutionsAsync(run.Id))
            notes.AddRange((await h.Store.ListOutputAsync(e.Id)).Where(o => o.Kind == "system").Select(o => o.Text));
        Assert.Equal(models.Contains("strong"), notes.Contains("verification repair: the same failure repeated; this repair uses strong"));
    }

    [Fact]
    public async Task Changed_diagnostics_for_the_same_case_keep_escalation_until_the_case_changes()
    {
        var pi = new PiConfig { DefaultModel = "weak", Models = new() { [FactoryConfig.ImplementEscalationKey] = "strong" } };
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 1, maxVerifyRepairs: 4, pi: pi);
        h.Runner.Script(Ok);
        h.Commands.On(Test,
            FakeCommand.Fail(1, "  Failed N.Test.Cleanup(row: 1) [1 s]", " Error Message:", "FirstException"),
            FakeCommand.Fail(1, "  Failed N.Test.Other [1 s]", "  Failed N.Test.Cleanup(row: 1) [2 s]", " Error Message:", "SecondException"),
            FakeCommand.Fail(1, "  Failed N.Test.Cleanup(row: 1) [3 s]", " Error Message:", "ThirdException"),
            FakeCommand.Fail(1, "  Failed N.Test.Cleanup(row: 2) [1 s]"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(["weak", "weak", "strong", "strong", "weak"], h.Runner.Requests.Select(r => r.Model));
        Assert.Contains("same failing test recurred", h.Runner.Requests[2].Prompt);
        Assert.Contains("Change strategy", h.Runner.Requests[3].Prompt);
        var outer = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(2, (await h.Store.ListOutputAsync(outer.Id)).Count(row => row.Text.Contains("same failing test in consecutive checks")));
    }

    [Fact]
    public void Case_matching_does_not_cross_commands_or_review_and_ignores_abbreviated_names()
    {
        Assert.Null(VerifyOutputDigest.CaseIdentities(["  Failed N.Type.Name(arg: ···) [1 s]", "  Failed N.Type.Name… [2 s]"]));
        var a = AttemptFeedback.Create(1, "a", "exit-code", "bad", "first", []) with { FailedCases = ["N.T.Test"], FactoryVerification = [] };
        var b = a with { Source = "b", Details = "other" };
        Assert.False(VerificationGuidance.Repeated([a, b]));
        Assert.False(VerificationGuidance.Repeated([a, a with { FailedCases = ["N.T.Test(row: 2)"] }]));
        Assert.False(VerificationGuidance.Repeated([a, a with { Reason = "review-rejected" }, a]));
        Assert.True(VerificationGuidance.Repeated([AttemptFeedback.FromJson(a.ToJson()), b with { Source = "a" }]));
    }

    [Fact]
    public void Escalation_model_is_absent_unless_it_differs_from_the_implement_model()
    {
        static FactoryConfig Pi(string? escalation)
        {
            var models = new Dictionary<string, string> { ["implement"] = "weak" };
            if (escalation is not null) models[FactoryConfig.ImplementEscalationKey] = escalation;
            return new FactoryConfig { AgentBackend = AgentBackends.Pi, Pi = new PiConfig { DefaultModel = "other", Models = models } };
        }
        Assert.Null(Pi(null).ImplementEscalationModel());
        Assert.Null(Pi("weak").ImplementEscalationModel());
        Assert.Equal("strong", Pi("strong").ImplementEscalationModel());
        Assert.Contains("strong", Pi("strong").PiModelIds());
        Assert.Equal("opus", new FactoryConfig { Models = new() { [FactoryConfig.ImplementEscalationKey] = "opus" } }.ImplementEscalationModel());
        Assert.Null(new FactoryConfig().ImplementEscalationModel());
    }
}
