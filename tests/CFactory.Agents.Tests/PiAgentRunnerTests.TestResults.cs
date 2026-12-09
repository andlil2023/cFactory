using System.Text.Json;
using CFactory.Core;

namespace CFactory.Agents.Tests;

public sealed partial class PiAgentRunnerTests
{
    [NodeFact]
    public async Task Read_only_review_can_lookup_results_over_live_stdin_without_shell_or_checks()
    {
        var runner = await FakeAsync("");
        await File.WriteAllTextAsync(Path.Combine(_state, "pi", "worker", "worker.mjs"), """
            import {createInterface} from 'node:readline';
            const reader = createInterface({input:process.stdin});
            const input = reader[Symbol.asyncIterator]();
            const request = JSON.parse((await input.next()).value);
            if (request.tools !== 'read' || request.testResults !== true || request.checks.length) process.exit(2);
            console.log(JSON.stringify({type:'test-results',identity:'App.Tests.Case',offset:0}));
            const reply = JSON.parse((await input.next()).value).evidence;
            console.log(JSON.stringify({type:'result',success:true,finalText:reply}));
            reader.close(); process.stdin.destroy();
            """);
        var calls = 0;
        var request = Request() with { ReadTestResults = (identity, offset, ct) =>
        {
            Assert.Equal("App.Tests.Case", identity); Assert.Equal(0, offset); calls++;
            return Task.FromResult("{\"status\":\"observed\",\"outcome\":\"Passed\"}");
        } };
        var log = new List<AgentOutput>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunAsync(request, line => { log.Add(line); return Task.CompletedTask; }, cts.Token);
        Assert.True(result.Success, result.Error);
        Assert.Contains("Passed", result.FinalText);
        Assert.Equal(1, calls);
        Assert.DoesNotContain(log, o => o.Text.Contains("App.Tests.Case") || o.Text.Contains("Passed"));
        Assert.False((await runner.RunAsync(request with { Role = "implement", Tools = ToolProfile.WorktreeEdit }, _ => Task.CompletedTask, default)).Success);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("{\"type\":\"test-results\",\"identity\":\"App.Case\",\"execution\":123}")]
    [InlineData("{\"type\":\"test-results\",\"identity\":\"App.Case\",\"offset\":-1}")]
    [InlineData("{\"type\":\"test-results\",\"identity\":\"App.Case\",\"offset\":\"0\"}")]
    [InlineData("{\"type\":\"test-results\",\"identity\":\"App.Case\",\"identity\":\"Other.Case\"}")]
    [InlineData("{\"type\":\"test-results\",\"identity\":\"\\uD800\"}")]
    public async Task Malformed_lookup_parameters_never_reach_the_callback(string text)
    {
        using var document = JsonDocument.Parse(text);
        var calls = 0;
        var reply = await PiAgentRunner.DispatchTestResultsAsync(document.RootElement, (_, _, _) =>
        { calls++; return Task.FromResult("unexpected"); }, default);
        Assert.Contains("invalid-query", reply);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Worker_cannot_lookup_when_host_did_not_grant_the_capability()
    {
        using var input = new StringReader("{\"type\":\"test-results\",\"identity\":\"App.Case\"}\n");
        using var output = new StringWriter();
        await Assert.ThrowsAsync<JsonException>(() => PiAgentRunner.PumpMessagesAsync(input, output, _ => Task.CompletedTask, null, default));
        Assert.Equal("", output.ToString());
    }
}
