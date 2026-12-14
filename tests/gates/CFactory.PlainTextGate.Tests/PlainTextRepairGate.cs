using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using Harness = CFactory.Host.Tests.FinalVerificationSchedulerTests.Harness;

namespace CFactory.PlainTextGate.Tests;

public sealed class PlainTextRepairGate
{
    private const string Earlier = "other check: stale diagnostic";
    private const string FirstSha = "candidate-A", RepairSha = "candidate-B";
    private const int LineBudget = 100;

    public static IEnumerable<object[]> Matrix() =>
        PlainTextTranscripts.All().SelectMany(t => new[] { new object[] { t.Id, "automatic" }, new object[] { t.Id, "manual-reopen" } });

    [Theory, MemberData(nameof(Matrix))]
    public async Task Delivered_request(string layout, string path)
    {
        var transcript = PlainTextTranscripts.All().Single(t => t.Id == layout);
        // Sanity check the fixture: all required records actually fit in one in-order excerpt.
        // This is not the delivery assertion; only the second implementation request is graded below.
        var requiredLines = transcript.RequiredBlocks.SelectMany(b => b).ToHashSet(StringComparer.Ordinal);
        var witness = string.Join('\n', transcript.Lines.Where(requiredLines.Contains));
        Assert.Empty(Grade("Failed final verification check: two\n" + witness, transcript));
        var automatic = path == "automatic";
        await using var h = new Harness(false);
        Configure(h, automatic);
        await h.Open();
        var prompts = new List<string>();
        void RecordRequests() => h.Agents.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement")
            {
                prompts.Add(call.Request.Prompt);
                h.Workspaces.Inner.CommitSha = prompts.Count == 1 ? FirstSha : RepairSha;
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1,
                call.Request.Role == "review" ? """{"summary":"pass","findings":[]}""" : null));
        };
        RecordRequests();
        h.Commands.On("dotnet test First.slnx", FakeCommand.Pass(Earlier), FakeCommand.Pass());
        h.Commands.On("dotnet test Second.slnx", FakeCommand.Fail(1, transcript.Lines), FakeCommand.Pass());
        var run = await h.Submit();
        var settled = await StartAndSettle(h, run.Id);

        // Validate the source before grading dispatch: a pipeline/setup failure isn't evidence loss.
        var source = (await h.Store.ListFinalVerificationsAsync(run.Id)).First();
        Assert.Equal(FirstSha, source.CandidateSha);
        Assert.False(source.Completed);
        Assert.Collection(source.Outcomes,
            o => Assert.Equal((0, "one", FinalVerificationOutcome.Passed, (int?)0), (o.Position, o.Name, o.Outcome, o.ExitCode)),
            o => Assert.Equal((1, "two", FinalVerificationOutcome.Failed, (int?)1), (o.Position, o.Name, o.Outcome, o.ExitCode)));
        var raw = await h.Store.ListOutputAsync(source.ExecutionId);
        Assert.Equal(transcript.Lines.Prepend(Earlier), raw.Where(o => o.Kind == "verify").Select(o => o.Text));

        if (!automatic)
        {
            Assert.Equal(RunState.Failed, settled.State);
            Assert.Single(prompts);
            await h.Close();
            await h.Open();
            RecordRequests();
            Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
            settled = await StartAndSettle(h, run.Id);
        }

        Assert.True(prompts.Count == 2,
            $"delivery: expected one repair implementation request after the initial one; got {prompts.Count - 1}. " +
            $"Run ended {settled.State} ({settled.FailureReason}). Attribution, inclusion and line budget not graded.");
        var description = RepairDescription(prompts[1]);
        var defects = Grade(description, transcript);
        if (settled.State != RunState.Succeeded) defects.Add($"rerun: ended {settled.State} ({settled.FailureReason})");
        var history = await h.Store.ListFinalVerificationsAsync(run.Id);
        if (history.Count != 2 || history[1].CandidateSha != RepairSha || !history[1].Completed ||
            !history[1].Outcomes.Select(o => (o.Name, o.Outcome)).SequenceEqual(new[] { ("one", FinalVerificationOutcome.Passed), ("two", FinalVerificationOutcome.Passed) }))
            defects.Add("rerun: no independent pass of both enrolled commands on the repair candidate");
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        if (executions.Count(e => e.Stage == "automatic-final-suite-repair" && e.Role == "factory") != (automatic ? 1 : 0) ||
            executions.Count(e => e.Stage == "retry" && e.Role == "factory") != (automatic ? 0 : 1))
            defects.Add("allocation: incorrect automatic/operator audit count");
        Assert.True(defects.Count == 0, string.Join(Environment.NewLine, defects));
    }

    private static List<string> Grade(string description, Transcript transcript)
    {
        var defects = new List<string>();
        if (!description.Contains("check: two", StringComparison.Ordinal)) defects.Add("identity: failed check two not identified");
        if (description.Contains(Earlier, StringComparison.Ordinal)) defects.Add("attribution: included output of passing check one");
        var lines = description.ReplaceLineEndings("\n").Split('\n');
        foreach (var block in transcript.RequiredBlocks)
            if (!Enumerable.Range(0, Math.Max(0, lines.Length - block.Length + 1)).Any(i => lines.AsSpan(i, block.Length).SequenceEqual(block)))
                defects.Add($"inclusion: missing or broken verbatim block beginning '{block[0]}' ({block.Length} line(s))");
        // Count verbatim command-output rows on the wire, including repetitions, not task instructions or the JSON wrapper.
        var emitted = transcript.Lines.Append(Earlier).ToHashSet(StringComparer.Ordinal);
        var records = lines.Count(emitted.Contains);
        if (records > LineBudget) defects.Add($"budget: {records} verbatim output lines delivered, maximum {LineBudget}");
        return defects;
    }

    private static string RepairDescription(string request)
    {
        const string tag = "<task>";
        var start = request.IndexOf(tag, StringComparison.Ordinal);
        Assert.True(start >= 0, "delivery: no active task block");
        start += tag.Length;
        var end = request.IndexOf("</task>", start, StringComparison.Ordinal);
        Assert.True(end >= start, "delivery: incomplete task block");
        using var task = JsonDocument.Parse(request[start..end]);
        Assert.Equal("Repair final-suite failure", task.RootElement.GetProperty("title").GetString());
        return task.RootElement.GetProperty("description").GetString()!;
    }

    private static Task<Run> StartAndSettle(Harness h, long id)
    {
        var terminal = new TaskCompletionSource<Run>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Notifier.OnRunChanged = r =>
        {
            if (r.Id == id && r.State is RunState.Failed or RunState.Succeeded or RunState.Stopped or RunState.NeedsClarification or RunState.ReviewFailed or RunState.Blocked)
                terminal.TrySetResult(r);
        };
        h.Start();
        return terminal.Task.WaitAsync(h.Notifier.WaitTimeout);
    }

    private static void Configure(Harness h, bool automatic)
    {
        var project = Path.Combine(h.Root, "trees", "run-1", "tests", "App.Tests");
        var built = Directory.CreateDirectory(Path.Combine(project, "bin", "Debug", "net10.0"));
        File.WriteAllText(Path.Combine(project, "App.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.Copy(typeof(BenchStartRequest).Assembly.Location, Path.Combine(built.FullName, "App.Tests.dll"));
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with {
            Path = Directory.CreateDirectory(Path.Combine(h.Root, "repo")).FullName,
            Verify = [new() { Name = "one", Command = "dotnet", Args = ["test", "First.slnx"] },
                      new() { Name = "two", Command = "dotnet", Args = ["test", "Second.slnx"] }],
            TestImpact = new() { Replaces = ["one", "two"], TestAssemblies = ["tests/*/bin/Debug/net10.0/*.Tests.dll"] }
        } } };
        // Exercise the configured scheduler as shipped. On older baselines the switch is unknown and ignored;
        // that is intentionally observed as missing automatic dispatch, not simulated by calling RetryAsync.
        var config = JsonSerializer.SerializeToNode(h.Config)!.AsObject();
        config["AutoFinalSuiteRepair"] = automatic;
        h.Config = config.Deserialize<FactoryConfig>()!;
    }
}
