using System.Text.Json;
using System.Text.RegularExpressions;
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
        PlainTextTranscripts.All().SelectMany(t => t.Id is PlainTextTranscripts.CapacityBoundary or PlainTextTranscripts.RepeatedComparison
            ? new[] { new object[] { t.Id, "manual-reopen" } }
            : new[] { new object[] { t.Id, "automatic" }, new object[] { t.Id, "manual-reopen" } });

    [Theory, MemberData(nameof(Matrix))]
    public async Task Delivered_request(string layout, string path)
    {
        var transcript = PlainTextTranscripts.All().Single(t => t.Id == layout);
        // Sanity check the fixture: all required records actually fit in one in-order excerpt.
        // This is not the delivery assertion; only the second implementation request is graded below.
        var witnessRows = new bool[transcript.Lines.Length];
        foreach (var block in transcript.RequiredBlocks)
        {
            var start = Enumerable.Range(0, transcript.Lines.Length - block.Length + 1)
                .First(i => transcript.Lines.AsSpan(i, block.Length).SequenceEqual(block));
            Array.Fill(witnessRows, true, start, block.Length);
        }
        var witness = string.Join('\n', transcript.Lines.Where((_, i) => witnessRows[i]));
        Assert.Empty(Grade(JsonSerializer.SerializeToElement(new { description = "Failed final verification check: two\n" + witness }), transcript));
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
        var rerunCalls = new List<(long ExecutionId, CommandRequest Request)>();
        h.Commands.OnRun = request =>
        {
            if (prompts.Count == 2 && h.Workspaces.Inner.CommitSha == RepairSha &&
                h.Notifier.Executions.LastOrDefault() is { Stage: "final-verification", State: ExecutionState.Running } execution)
                rerunCalls.Add((execution.Id, request));
        };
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
        var defects = Grade(ActiveTask(prompts[1]), transcript);
        if (settled.State != RunState.Succeeded) defects.Add($"rerun: ended {settled.State} ({settled.FailureReason})");
        var history = await h.Store.ListFinalVerificationsAsync(run.Id);
        if (history.Count != 2 || history[1].CandidateSha != RepairSha || !history[1].Completed ||
            !history[1].Outcomes.Select(o => (o.Name, o.Outcome)).SequenceEqual(new[] { ("one", FinalVerificationOutcome.Passed), ("two", FinalVerificationOutcome.Passed) }))
            defects.Add("rerun: no independent pass of both enrolled commands on the repair candidate");
        if (history.Count != 2 || !ReranSuite(rerunCalls.Where(c => c.ExecutionId == history[1].ExecutionId).Select(c => c.Request).ToList()))
            defects.Add("rerun: expected the final command runner to receive First.slnx then Second.slnx on candidate B");
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        if (executions.Count(e => e.Stage == "automatic-final-suite-repair" && e.Role == "factory") != (automatic ? 1 : 0) ||
            executions.Count(e => e.Stage == "retry" && e.Role == "factory") != (automatic ? 0 : 1))
            defects.Add("allocation: incorrect automatic/operator audit count");
        Assert.True(defects.Count == 0, string.Join(Environment.NewLine, defects));
    }

    internal static bool ReranSuite(IReadOnlyList<CommandRequest> calls) => calls is
        [{ FileName: "dotnet", Args: ["test", "First.slnx"] }, { FileName: "dotnet", Args: ["test", "Second.slnx"] }];

    private static IEnumerable<string> TaskStrings(JsonElement field) => field.ValueKind switch
    {
        JsonValueKind.String => [field.GetString()!],
        JsonValueKind.Object => field.EnumerateObject().SelectMany(p => TaskStrings(p.Value)),
        JsonValueKind.Array => field.EnumerateArray().SelectMany(TaskStrings),
        _ => []
    };

    internal static List<string> Grade(JsonElement task, Transcript transcript)
    {
        var defects = new List<string>();
        var lines = task.GetProperty("description").GetString()!.ReplaceLineEndings("\n").Split('\n');
        var all = TaskStrings(task).SelectMany(s => s.ReplaceLineEndings("\n").Split('\n')).ToArray();
        const string header = @"(?:^|\. +)(?:Repair )?failed final verification check:\s*";
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (all.Sum(l => Regex.Count(l, @"\bfailed final verification check:", options)) != 1 ||
            !lines.Any(l => Regex.IsMatch(l, header + @"two(?: \(exit code 1\)\.(?: .*)?)?$", options)))
            defects.Add("identity: expected a unique failed-check header naming two");
        if (all.Any(l => l.Contains(Earlier, StringComparison.Ordinal))) defects.Add("attribution: included output of passing check one");
        foreach (var block in transcript.RequiredBlocks)
            if (!Enumerable.Range(0, Math.Max(0, lines.Length - block.Length + 1)).Any(i => lines.AsSpan(i, block.Length).SequenceEqual(block)))
                defects.Add($"inclusion: missing or broken verbatim block beginning '{block[0]}' ({block.Length} line(s))");
        // Count verbatim command-output rows on the wire, including repetitions, not task instructions or the JSON wrapper.
        var emitted = transcript.Lines.Append(Earlier).ToHashSet(StringComparer.Ordinal);
        var records = all.Count(emitted.Contains);
        if (records > LineBudget) defects.Add($"budget: {records} verbatim output lines delivered, maximum {LineBudget}");
        return defects;
    }

    private static JsonElement ActiveTask(string request)
    {
        const string tag = "<task>";
        var start = request.IndexOf(tag, StringComparison.Ordinal);
        Assert.True(start >= 0, "delivery: no active task block");
        start += tag.Length;
        var end = request.IndexOf("</task>", start, StringComparison.Ordinal);
        Assert.True(end >= start, "delivery: incomplete task block");
        using var task = JsonDocument.Parse(request[start..end]);
        Assert.Equal("Repair final-suite failure", task.RootElement.GetProperty("title").GetString());
        return task.RootElement.Clone();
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
        // Use the on-disk default on the automatic arm, and the operator's opt-out on the manual arm.
        var config = JsonSerializer.SerializeToNode(h.Config, JsonSerializerOptions.Web)!.AsObject();
        // This matrix isolates repair delivery; a passing second command is scripted for the repair commit.
        config["autoFinalVerificationRetry"] = false;
        if (automatic) config.Remove("autoFinalSuiteRepair");
        else config["autoFinalSuiteRepair"] = false;
        var path = Path.Combine(h.Root, "config.json");
        File.WriteAllText(path, config.ToJsonString());
        h.Config = FactoryConfig.Load(path);
    }
}
