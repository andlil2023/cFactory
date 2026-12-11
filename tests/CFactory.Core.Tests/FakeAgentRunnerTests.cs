namespace CFactory.Core.Tests;

public class FakeAgentRunnerTests
{
    static readonly AgentRequest Investigate = new("investigate", "m", "p", @"C:\wt");
    static readonly AgentResult Ok = new(true, null, 1, 1, "done");

    [Fact]
    public async Task A_scripted_investigation_reply_while_investigations_are_answered_fails_loudly()
    {
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(true, null, 5, 3, """{"criteria":[{"id":"AC1","text":"x","check":"test"}],"gaps":[]}"""), Ok);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(Investigate, _ => Task.CompletedTask, default));

        Assert.Contains("AnswersInvestigation", error.Message);
        Assert.Contains("Investigating()", error.Message);
    }

    [Fact]
    public async Task Scripting_only_other_calls_still_gets_the_default_investigation()
    {
        var runner = new FakeAgentRunner();
        runner.Script(Ok);

        var result = await runner.RunAsync(Investigate, _ => Task.CompletedTask, default);

        Assert.Same(FakeAgentRunner.ClearInvestigation, result);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task A_scripted_review_verdict_with_criteria_does_not_trip_the_check()
    {
        var runner = new FakeAgentRunner();
        runner.Script(Ok, new AgentResult(true, null, 1, 1, """{"approved":true,"criteria":[{"id":"AC1","met":true}],"findings":[]}"""));

        Assert.Same(FakeAgentRunner.ClearInvestigation, await runner.RunAsync(Investigate, _ => Task.CompletedTask, default));
    }

    [Fact]
    public async Task A_scripted_investigation_reply_is_used_when_investigations_are_not_answered()
    {
        var reply = new AgentResult(true, null, 5, 3, """{"criteria":[],"gaps":[]}""");
        var runner = new FakeAgentRunner { AnswersInvestigation = false };
        runner.Script(reply);

        Assert.Same(reply, await runner.RunAsync(Investigate, _ => Task.CompletedTask, default));
    }
}
