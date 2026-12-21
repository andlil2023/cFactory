using CFactory.Core;

namespace CFactory.Agents.Tests;

public sealed class NodeFactAttribute : FactAttribute
{
    public NodeFactAttribute()
    {
        if (!Path.IsPathFullyQualified(ExecutableResolver.Resolve("node").FileName))
            Skip = "Node.js not found on PATH.";
    }
}

public sealed partial class PiAgentRunnerTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "cfactory pi " + Guid.NewGuid().ToString("N"));

    private async Task<PiAgentRunner> FakeAsync(string source)
    {
        var folder = Path.Combine(_state, "pi", "worker");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "worker.mjs"), """
            import fs from 'node:fs';
            const request = JSON.parse(fs.readFileSync(0, 'utf8'));
            const send = fields => console.log(JSON.stringify(fields));
            """ + "\n" + source);
        return new PiAgentRunner("node", _state);
    }

    private AgentRequest Request() => new("review", "gpt-example", "日本語 and emoji 🍵", _state, ToolProfile.WorktreeRead);

    public void Dispose()
    {
        if (Directory.Exists(_state)) Directory.Delete(_state, recursive: true);
    }

    [NodeFact]
    public async Task Local_and_OpenAI_checks_and_runs_use_separate_provider_requests()
    {
        await FakeAsync("""
            const ids = request.models ?? [request.model];
            if (ids.length !== 1) process.exit(1);
            const p = request.localProvider;
            if (ids[0] === 'local-demo/qwen') {
                if (p?.name !== 'local-demo' || p.model !== 'qwen' || p.baseUrl !== 'http://127.0.0.1:8080/v1') process.exit(2);
            } else if (p || ids[0] !== 'gpt-example') process.exit(3);
            send({type:'result',success:true,finalText:'done'});
            """);
        var runner = new PiAgentRunner("node", _state, localProviders:
            [new("local-demo", "http://127.0.0.1:8080/v1", "qwen", 8192, 1024)]);
        Assert.True((await runner.CheckAsync(["gpt-example", "local-demo/qwen"], default)).Success);
        foreach (var id in new[] { "local-demo/qwen", "gpt-example", "local-demo/unknown" })
        {
            var result = await runner.RunAsync(Request() with { Model = id }, _ => Task.CompletedTask, default);
            Assert.Equal(id != "local-demo/unknown", result.Success);
        }
    }

    [NodeFact]
    public async Task Sends_UTF8_and_reads_stream_usage_and_final_text()
    {
        var runner = await FakeAsync("""
            if (process.argv.length !== 2 || request.tools !== 'read' || request.model !== 'gpt-example') process.exit(2);
            send({type:'output',kind:'text',text:request.prompt});
            send({type:'output',kind:'tool',text:'workspace_read'});
            send({type:'result',success:true,finalText:'{"approved":true}',inputTokens:31,outputTokens:7,cacheReadTokens:11,turns:2});
            """);
        var output = new List<AgentOutput>();
        var request = Request();
        var result = await runner.RunAsync(request, item => { output.Add(item); return Task.CompletedTask; }, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.Equal([new("text", request.Prompt), new("tool", "workspace_read")], output);
        Assert.Equal("{\"approved\":true}", result.FinalText);
        Assert.Equal(31, result.InputTokens);
        Assert.Equal(7, result.OutputTokens);
        Assert.Equal(11, result.Usage?.CacheReadTokens);
        Assert.Equal(2, result.Usage?.Turns);
        Assert.Null(result.Usage?.CostUsd);
    }

    [NodeFact]
    public async Task Activity_records_update_only_allowlisted_execution_slot_and_ignore_late_activity()
    {
        var runner = await FakeAsync("""
            send({type:'activity',phase:'streaming',signal:'progress',toolArgs:'secret-tool',providerPayload:'secret-provider'});
            send({type:'activity',signal:'heartbeat',phase:'waiting',privateReasoning:'secret-reasoning'});
            send({type:'result',success:true,finalText:'done'});
            send({type:'activity',signal:'heartbeat'});
            """);
        var activity = new PiExecutionActivity();
        var request = Request() with { PiActivity = activity };
        var result = await runner.RunAsync(request, _ => Task.CompletedTask, CancellationToken.None);
        Assert.True(result.Success, result.Error);
        Assert.Equal("streaming", activity.Snapshot.Phase);
        Assert.Equal(activity.Snapshot.PhaseStartedAt, activity.Snapshot.LastProgressAt);
        Assert.NotNull(activity.Snapshot.LastHeartbeatAt);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(activity.Snapshot));
    }

    [Fact]
    public async Task Worker_tool_outcomes_are_optional_allowlisted_error_metadata()
    {
        using var messages = new StringReader("""
            {"type":"output","kind":"error","text":"a","toolOutcome":"lookup-miss"}
            {"type":"output","kind":"error","text":"b","toolOutcome":"edit-denied"}
            {"type":"output","kind":"error","text":"c","toolOutcome":"future-value"}
            {"type":"output","kind":"error","text":"lookup-miss"}
            {"type":"output","kind":"text","text":"e","toolOutcome":"lookup-miss"}
            {"type":"result","success":false,"error":"provider"}
            """);
        var outputs = new List<AgentOutput>();
        var result = await PiAgentRunner.PumpMessagesAsync(messages, TextWriter.Null,
            o => { outputs.Add(o); return Task.CompletedTask; }, null, default);
        Assert.Equal([WorkspaceToolOutcome.LookupMiss, WorkspaceToolOutcome.EditDenied, null, null, null], outputs.Select(o => o.ToolOutcome));
        Assert.Equal(AgentFailureOrigin.Provider, result!.FailureOrigin);
    }

    [NodeFact]
    public async Task Readiness_checks_models_and_classifies_temporary_limits_only()
    {
        var runner = await FakeAsync("""
            if (request.command === 'check' && request.models.length === 1 && request.models[0] === 'gpt-example') send({type:'result',success:true});
            else send({type:'result',success:false,error:'rate-limit',limitResetsAt:'2030-01-01T00:00:00Z'});
            """);
        Assert.True((await runner.CheckAsync(["gpt-example"], CancellationToken.None)).Success);
        var result = await runner.RunAsync(Request(), _ => Task.CompletedTask, CancellationToken.None);
        Assert.False(result.Success);
        Assert.True(result.UsageLimited);
        Assert.Equal(DateTimeOffset.Parse("2030-01-01T00:00:00Z"), result.LimitResetsAt);
    }

    [NodeFact]
    public async Task Invalid_or_missing_result_is_failure_without_dumping_stderr()
    {
        var runner = await FakeAsync("console.error('private debug value');");
        var result = await runner.RunAsync(Request(), _ => Task.CompletedTask, CancellationToken.None);
        Assert.False(result.Success);
        Assert.DoesNotContain("private debug value", result.Error);
        Assert.Contains("without a result", result.Error);
        Assert.Equal(AgentFailureOrigin.Worker, result.FailureOrigin);

        runner = await FakeAsync("console.log('not JSON');");
        result = await runner.RunAsync(Request(), _ => Task.CompletedTask, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("invalid protocol", result.Error);

        runner = await FakeAsync("send({type:'result',success:true});");
        result = await runner.RunAsync(Request(), _ => Task.CompletedTask, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("without a complete final answer", result.Error);
    }

    [NodeFact]
    public async Task Named_check_returns_diagnostics_to_worker_and_logs_status_only()
    {
        var runner = await FakeAsync("");
        await File.WriteAllTextAsync(Path.Combine(_state, "pi", "worker", "worker.mjs"), """
            import {createInterface} from 'node:readline';
            const reader = createInterface({input:process.stdin});
            const input = reader[Symbol.asyncIterator]();
            const request=JSON.parse((await input.next()).value);
            const diagnostics = [];
            for (const filter of ['FullyQualifiedName~NewRegression', 'FullyQualifiedName=NewRegression', undefined]) {
                console.log(JSON.stringify({type:'check',text:request.checks[0],filter}));
                diagnostics.push(JSON.parse((await input.next()).value).diagnostic);
            }
            console.log(JSON.stringify({type:'result',success:true,finalText:diagnostics.join('\n')}));
            reader.close();
            process.stdin.destroy();
            """);
        var request = Request() with { Role = "implement", Tools = ToolProfile.WorktreeEdit, QuickCheckNames = ["unit"],
            RunQuickCheck = (name, filter, ct) => Task.FromResult(name + ": failed\ncompile error for " + (filter ?? "default")) };
        var log = new List<AgentOutput>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunAsync(request, o => { log.Add(o); return Task.CompletedTask; }, timeout.Token);
        Assert.True(result.Success, result.Error);
        Assert.Equal("unit: failed\ncompile error for FullyQualifiedName~NewRegression\n" +
            "unit: failed\ncompile error for FullyQualifiedName=NewRegression\nunit: failed\ncompile error for default", result.FinalText);
        Assert.Equal(3, log.Count);
        Assert.All(log, item => Assert.Equal(new AgentOutput("system", "quick check: unit: failed"), item));
        Assert.False((await runner.RunAsync(request with { Role = "review" }, _ => Task.CompletedTask, default)).Success);
    }

    [NodeFact]
    public async Task Malformed_worker_discriminator_returns_a_sanitized_failure_without_running_a_check()
    {
        var runner = await FakeAsync("");
        await File.WriteAllTextAsync(Path.Combine(_state, "pi", "worker", "worker.mjs"), """
            import {createInterface} from 'node:readline';
            const reader = createInterface({input:process.stdin});
            const input = reader[Symbol.asyncIterator]();
            await input.next();
            console.log(JSON.stringify({type:'chec\uD800',text:'unit'}));
            await input.next();
            reader.close();
            process.stdin.destroy();
            """);
        var calls = 0;
        var request = Request() with { Role = "implement", Tools = ToolProfile.WorktreeEdit, QuickCheckNames = ["unit"],
            RunQuickCheck = (_, _, _) => { calls++; return Task.FromResult("unexpected check"); } };
        var log = new List<AgentOutput>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunAsync(request, o => { log.Add(o); return Task.CompletedTask; }, timeout.Token);

        Assert.False(result.Success);
        Assert.Equal("Pi worker sent an invalid protocol message.", result.Error);
        Assert.Equal(0, calls);
        Assert.Empty(log);
    }

    [Fact]
    public async Task Late_activity_does_not_make_other_trailing_messages_valid()
    {
        using var messages = new StringReader("""
            {"type":"result","success":true,"finalText":"done"}
            {"type":"activity","signal":"heartbeat"}
            {"type":"output","kind":"system","text":"too late"}
            """);
        var slot = new PiExecutionActivity();
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => PiAgentRunner.PumpMessagesAsync(
            messages, TextWriter.Null, _ => throw new InvalidOperationException(), null, CancellationToken.None, activity: slot));
        Assert.Null(slot.Snapshot.LastHeartbeatAt);
    }

    [NodeFact]
    public async Task Cancel_kills_the_worker()
    {
        var runner = await FakeAsync("""
            send({type:'output',kind:'system',text:String(process.pid)});
            setInterval(() => {}, 100000);
            """);
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var activity = new PiExecutionActivity();
        var run = runner.RunAsync(Request() with { PiActivity = activity }, item => { started.TrySetResult(int.Parse(item.Text)); return Task.CompletedTask; }, cancel.Token);
        var pid = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var worker = System.Diagnostics.Process.GetProcessById(pid);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(10)));
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        activity.Publish(null, "heartbeat", null, null);
        Assert.Null(activity.Snapshot.LastHeartbeatAt);
    }

    [Fact]
    public async Task Shell_profile_is_refused_before_starting_a_worker()
    {
        var runner = new PiAgentRunner("unused", _state);
        var result = await runner.RunAsync(Request() with { Tools = ToolProfile.WorktreeEditVerify },
            _ => throw new InvalidOperationException(), CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("does not run shell", result.Error);
    }
}
