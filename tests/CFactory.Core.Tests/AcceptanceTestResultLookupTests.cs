using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;

namespace CFactory.Core.Tests;

public sealed class AcceptanceTestResultLookupTests
{
    private const string Method = "Demo.ReplanTests.Replans";
    private const string Command = "core-tests";
    private const string PrivateText = "private-task-output-sentinel";
    private static readonly SelectedTestActual FalseCase = new(Method, Method + "(timeout: False)", SelectedTestOutcome.Passed);
    private static readonly SelectedTestActual TrueCase = new(Method, Method + "(timeout: True)", SelectedTestOutcome.Passed);
    private static readonly AgentResult Unmet = new(true, null, 0, 0,
        """{"summary":"Independent verdict","criteria":[{"id":"AC1","met":false,"reason":"Missing branch behavior"}],"findings":[]}""");
    private static readonly AgentResult Pass = new(true, null, 0, 0,
        """{"summary":"Fine","criteria":[{"id":"AC1","met":true,"reason":"Checked the branch"}],"findings":[]}""");

    [Fact]
    public async Task Ambiguous_trx_rows_survive_live_and_reopened_recorded_lookup_and_legacy_is_unknown()
    {
        var root = Directory.CreateTempSubdirectory("cf-ambiguous-lookup-");
        try
        {
            var trx = Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt");
            var actual = SelectedTestTrx.Read("project", [], trx).Actual.ToArray();
            Assert.Equal(2, actual.Length);
            Assert.All(actual, r => { Assert.True(r.CaseAmbiguous); Assert.Equal(SelectedTestOutcome.Passed, r.Outcome); });
            var live = TestResultLookup.Bind([new TaskTestVerificationEvidence(Command, "configured test command", [], actual)]);
            using (var page = JsonDocument.Parse(await live(actual[0].TestName, 0, default)))
                Assert.All(page.RootElement.GetProperty("results").EnumerateArray(), r => Assert.True(r.GetProperty("caseAmbiguous").GetBoolean()));
            var database = Path.Combine(root.FullName, "run.db");
            long runId;
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = await AddRunAsync(store, AgentBackends.Pi);
                runId = run.Id;
                await AddEvidenceAsync(store, run, 1, 1, actual);
                var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 2, 1);
                await store.AppendOutputAsync(execution.Id, "task-test-evidence", "{\"command\":\"legacy\",\"scope\":\"configured test command\",\"results\":[{\"method\":\"Legacy.Method\",\"testName\":\"Legacy case\",\"outcome\":\"Passed\"}]}");
            }
            await using var reopened = new SqliteRunStore(database, TimeProvider.System);
            await reopened.InitializeAsync();
            var lookup = await RecordedTaskResultLookup.BindAsync(reopened, runId, default);
            using var recorded = JsonDocument.Parse(await lookup(actual[0].TestName, 0, default));
            Assert.All(recorded.RootElement.GetProperty("results").EnumerateArray(), r => Assert.True(r.GetProperty("caseAmbiguous").GetBoolean()));
            using var legacy = JsonDocument.Parse(await lookup("Legacy case", 0, default));
            Assert.False(legacy.RootElement.GetProperty("sourceComplete").GetBoolean());
            Assert.True(Assert.Single(legacy.RootElement.GetProperty("results").EnumerateArray()).GetProperty("caseAmbiguous").GetBoolean());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Pi_acceptance_reads_reopened_task_history_and_keeps_its_independent_verdict_and_request_cutoff()
    {
        var root = Directory.CreateTempSubdirectory("cf-acceptance-results-");
        var database = Path.Combine(root.FullName, "runs.db");
        try
        {
            Run run, other;
            OutputEvent original;
            await using (var seed = new SqliteRunStore(database, TimeProvider.System))
            {
                await seed.InitializeAsync();
                run = await AddRunAsync(seed, AgentBackends.Pi);
                // The scoped task has approved this candidate; acceptance must still make an independent verdict.
                await seed.AddReviewAsync(run.Id, new Review(1, 1, true, "Scoped task approved", [], [], Task: 3));
                other = await AddRunAsync(seed, AgentBackends.ClaudeCode);
                original = await AddEvidenceAsync(seed, run, task: 3, attempt: 1,
                    [FalseCase, TrueCase, new("Demo.Noise.Other", "Unrelated case", SelectedTestOutcome.Passed)]);
                await AddEvidenceAsync(seed, other, task: 3, attempt: 1, [TrueCase]);
            }

            await using var store = new SqliteRunStore(database, TimeProvider.System);
            await store.InitializeAsync();
            var before = new[] { Row(original, 3, FalseCase), Row(original, 3, TrueCase) };
            var siblingArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new FakeAgentRunner
            {
                Handler = async (call, _, ct) =>
                {
                    if (!call.Request.Prompt.Contains("You are the acceptance reviewer.", StringComparison.Ordinal))
                    {
                        AssertNoLookup(call.Request);
                        siblingArrived.SetResult();
                        return new(true, null, 0, 0, """{"summary":"Fine","findings":[]}""");
                    }

                    var lookup = AcceptanceLookup(call.Request);
                    Assert.Equal(before, await QueryRowsAsync(lookup, Method, ct));
                    Assert.Equal(before[1], Assert.Single(await QueryRowsAsync(lookup, TrueCase.TestName, ct)));
                    // The sibling can enter while the acceptance execution is still running.
                    await siblingArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    return Unmet;
                },
            };

            var end = await RunPanelAsync(store, run, runner, "acceptance", "code-quality");
            Assert.Equal(RunState.ReviewFailed, end!.State);
            Assert.Equal(2, runner.Requests.Count);
            var executions = await store.ListExecutionsAsync(run.Id);
            Assert.Equal(new[] { "implement", "review:acceptance#1", "review:code-quality#1" }, executions.Select(e => e.Stage).Order());
            var first = Assert.Single(executions, e => e.Stage == "review:acceptance#1");
            var verdict = Assert.Single(await store.ListReviewsAsync(run.Id), r => r.Reviewer == "acceptance");
            Assert.Equal((first.Id, ReviewStatus.Fail, 1, "Independent verdict"),
                (verdict.ExecutionId, verdict.Status, verdict.Round!.Value, verdict.Summary));
            Assert.False(Assert.Single(verdict.Criteria!).Met);
            Assert.Empty(await store.ListReviewDecisionsAsync(run.Id));
            foreach (var panel in executions.Where(e => e.Role == "review"))
            {
                Assert.All(await store.ListOutputAsync(panel.Id), output =>
                {
                    Assert.DoesNotContain(Method, output.Text);
                    Assert.DoesNotContain("totalMatches", output.Text);
                    Assert.DoesNotContain(PrivateText, output.Text);
                });
            }
            // Policy observations are best effort and may remain pending under SQLite contention
            // from the concurrent reviewers. Dispatch journaling is covered by RequestPolicyDispatchTests;
            // this test verifies acceptance history, verdict attribution, and the request cutoff.

            var skipped = new SelectedTestActual(Method, Method + "(timeout: Unknown)", SelectedTestOutcome.Skipped);
            var failed = TrueCase with { Outcome = SelectedTestOutcome.Failed };
            var appended = await AppendEvidenceAsync(store, original.ExecutionId, task: 3, attempt: 1, [skipped]);
            var repair = await AddEvidenceAsync(store, run, task: 3, attempt: 2, [failed]);
            var oldLookup = AcceptanceLookup(Assert.Single(runner.Requests, r => r.ReadTestResults is not null));
            Assert.Equal(before, await QueryRowsAsync(oldLookup, Method, default));

            await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack, [$"{verdict.Id}:criterion:AC1"], [], null));
            var roundTwo = new FakeAgentRunner
            {
                Handler = async (call, _, ct) =>
                {
                    var lookup = AcceptanceLookup(call.Request);
                    Assert.Equal(before.Concat(new[] { Row(appended, 3, skipped), Row(repair, 3, failed) }),
                        await QueryRowsAsync(lookup, Method, ct));
                    Assert.Equal(new[] { before[1], Row(repair, 3, failed) }, await QueryRowsAsync(lookup, TrueCase.TestName, ct));
                    return Pass;
                },
            };
            Assert.Null(await RunPanelAsync(store, run, roundTwo, "acceptance", "code-quality"));
            Assert.Single(roundTwo.Requests);
            var later = Assert.Single(await store.ListExecutionsAsync(run.Id), e => e.Stage == "review:acceptance#2");
            Assert.Equal(later.Id, Assert.Single(await store.ListReviewsAsync(run.Id), r => r.Round == 2).ExecutionId);
            Assert.Equal(new[] { original, appended }, (await store.ListOutputAsync(original.ExecutionId))
                .Where(e => e.Kind == "test-impact-evidence"));
            Assert.Equal(repair, Assert.Single(await store.ListOutputAsync(repair.ExecutionId), e => e.Kind == "test-impact-evidence"));
            Assert.Equal(5, (await store.ListExecutionsAsync(run.Id)).Count);

            var nonPi = new FakeAgentRunner { Handler = (call, _, _) => { AssertNoLookup(call.Request); return Task.FromResult(Pass); } };
            Assert.Null(await RunPanelAsync(store, other, nonPi, "acceptance"));
            Assert.Single(nonPi.Requests);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Acceptance_lookup_pages_attributed_rows_in_order_with_both_limits_and_oversized_accounting()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var small = Enumerable.Range(0, 60).Select(i => TrueCase with { TestName = $"case {i}" }).ToArray();
        var escaped = Enumerable.Range(60, 32).Select(i => TrueCase with { TestName = $"case {i}: " + new string('<', 180) }).ToArray();
        var huge = TrueCase with { TestName = new string('<', 50_000) };
        var first = await AddEvidenceAsync(store, run, 3, 1, small);
        var second = await AddEvidenceAsync(store, run, 4, 1, [huge, .. escaped]);
        var runner = new FakeAgentRunner();
        runner.Script(Pass);
        Assert.Null(await RunPanelAsync(store, run, runner, "Acceptance"));
        var lookup = AcceptanceLookup(Assert.Single(runner.Requests));
        var actual = new List<ResultRow>();
        var oversized = 0;
        int? offset = 0;
        while (offset is { } cursor)
        {
            var json = await lookup(Method, cursor, default);
            Assert.True(json.Length <= 24_000);
            using var page = JsonDocument.Parse(json);
            var result = page.RootElement;
            var rows = ReadRows(result);
            Assert.InRange(rows.Length, 0, 50);
            actual.AddRange(rows);
            oversized += result.GetProperty("oversizedRows").GetInt32();
            Assert.Equal(small.Length + escaped.Length + 1, result.GetProperty("totalMatches").GetInt32());
            var next = result.GetProperty("nextOffset");
            offset = next.ValueKind == JsonValueKind.Null ? null : next.GetInt32();
            if (offset is { } value) Assert.InRange(value, cursor + 1, small.Length + escaped.Length);
        }
        Assert.Equal(small.Select(r => Row(first, 3, r)).Concat(escaped.Select(r => Row(second, 4, r))), actual);
        Assert.Equal(1, oversized);

        using var missing = JsonDocument.Parse(await lookup("Demo.ReplanTests", 0, default));
        Assert.Equal("not-observed", missing.RootElement.GetProperty("status").GetString());
        Assert.Empty(ReadRows(missing.RootElement));
        Assert.Equal("{\"status\":\"invalid-query\"}", await lookup(Method, -1, default));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => lookup(Method, 0, cts.Token));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("command-only")]
    public async Task Acceptance_lookup_is_unavailable_without_detailed_task_rows(string history)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        if (history == "legacy")
        {
            var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
            await store.AppendOutputAsync(task.Id, "test-impact-evidence", """{"command":"core-tests","resultRows":null,"results":null}""");
        }
        else
        {
            var final = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
            await store.AppendOutputAsync(final.Id, "verify", """{"command":"core-tests","exitCode":0}""");
        }

        var runner = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                Assert.Empty(await QueryRowsAsync(AcceptanceLookup(call.Request), Method, ct, "unavailable", false));
                return Pass;
            },
        };
        Assert.Null(await RunPanelAsync(store, run, runner, "acceptance"));
        Assert.Equal(ReviewStatus.Pass, Assert.Single(await store.ListReviewsAsync(run.Id)).Status);
    }

    [Theory]
    [InlineData(false, "not-observed", true)]
    [InlineData(true, "unavailable", false)]
    public async Task Acceptance_lookup_counts_a_zero_row_check_pass_without_error_as_complete(bool withError, string status, bool sourceComplete)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
        await store.AppendOutputAsync(task.Id, "test-impact-evidence", JsonSerializer.Serialize(new
        {
            command = Command, resultRows = 0, results = Array.Empty<object>(), error = withError ? "runner crashed" : null,
        }, TaskTestVerificationEvidence.Json));

        var runner = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                Assert.Empty(await QueryRowsAsync(AcceptanceLookup(call.Request), Method, ct, status, sourceComplete));
                return Pass;
            },
        };
        Assert.Null(await RunPanelAsync(store, run, runner, "acceptance"));
    }

    [Fact]
    public async Task Acceptance_lookup_marks_malformed_property_names_incomplete_without_aborting_review()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
        var malformed = await store.AppendOutputAsync(task.Id, "test-impact-evidence", $$"""
            {"\uD800nvocations":null,"command":"{{Command}}","resultRows":1,"results":[
                {"method":"{{Method}}","testName":"{{FalseCase.TestName}}","outcome":"Passed"}
            ],"error":null}
            """);
        var valid = await AppendEvidenceAsync(store, task.Id, 3, 1, [TrueCase]);
        var runner = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                var lookup = AcceptanceLookup(call.Request);
                Assert.Equal(new[] { Row(malformed, 3, FalseCase), Row(valid, 3, TrueCase) },
                    await QueryRowsAsync(lookup, Method, ct, "observed", false));
                return Pass;
            },
        };
        Assert.Null(await RunPanelAsync(store, run, runner, "acceptance"));
        Assert.Equal(ReviewStatus.Pass, Assert.Single(await store.ListReviewsAsync(run.Id)).Status);
    }

    [Fact]
    public async Task Acceptance_lookup_ignores_claims_and_recovers_only_valid_rows_from_partial_history()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
        var review = await store.AddExecutionAsync(run.Id, "review", "review", "fixture/model", 1, 3);
        var claim = $"{TrueCase.TestName} Passed";
        await store.AddReviewAsync(run.Id, new Review(1, review.Id, true, claim, [], [], Task: 3));
        await store.AppendOutputAsync(task.Id, "text", claim);
        var lookalike = JsonSerializer.Serialize(new { command = Command, results = new[] { TrueCase } }, TaskTestVerificationEvidence.Json);
        await store.AppendOutputAsync(task.Id, "quick-check", lookalike);
        await store.AppendOutputAsync(task.Id, "verify", lookalike);
        var nonTask = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
        await store.AppendOutputAsync(nonTask.Id, "test-impact-evidence", lookalike);
        await store.AppendOutputAsync(task.Id, "test-impact-evidence", "{ truncated JSON");

        var first = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                Assert.Empty(await QueryRowsAsync(AcceptanceLookup(call.Request), TrueCase.TestName, ct, "unavailable", false));
                return Unmet;
            },
        };
        Assert.Equal(RunState.ReviewFailed, (await RunPanelAsync(store, run, first, "acceptance"))!.State);
        var verdict = Assert.Single(await store.ListReviewsAsync(run.Id), r => r.Round == 1);
        Assert.Equal(ReviewStatus.Fail, verdict.Status);
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack, [$"{verdict.Id}:criterion:AC1"], [], null));

        var skipped = FalseCase with { Outcome = SelectedTestOutcome.Skipped };
        var partial = await store.AppendOutputAsync(task.Id, "test-impact-evidence", $$"""
            {"command":"{{Command}}","resultRows":10,"results":[
                {"method":"{{Method}}","testName":"{{skipped.TestName}}","outcome":"Skipped"},
                {"method":"{{Method}}","testName":"{{skipped.TestName}}"},
                {"method":"{{Method}}","testName":"{{skipped.TestName}}","outcome":0},
                {"method":"{{Method}}","testName":"{{skipped.TestName}}","outcome":"Unknown"},
                {"testName":"{{skipped.TestName}}","outcome":"Passed"},
                {"method":"{{Method}}","testName":" ","outcome":"Passed"},
                {"method":"{{Method}}","testName":"{{TrueCase.TestName}}","outcome":"Failed","out\u0063ome":"Passed"},
                {"method":"Demo.Other.Check","method":"{{Method}}","testName":"{{TrueCase.TestName}}","outcome":"Passed"},
                {"method":"{{Method}}","testName":"{{FalseCase.TestName}}","testName":"{{TrueCase.TestName}}","outcome":"Passed"},
                null
            ]}
            """);
        await store.AppendOutputAsync(task.Id, "test-impact-evidence", JsonSerializer.Serialize(
            new { command = " ", results = new[] { TrueCase } }, TaskTestVerificationEvidence.Json));
        await store.AppendOutputAsync(task.Id, "test-impact-evidence", $$"""
            {"command":"other-tests","command":"{{Command}}","resultRows":1,"results":[
                {"method":"{{Method}}","testName":"{{TrueCase.TestName}}","outcome":"Passed"}
            ]}
            """);

        var second = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                var lookup = AcceptanceLookup(call.Request);
                Assert.Equal(Row(partial, 3, skipped), Assert.Single(await QueryRowsAsync(lookup, Method, ct, "observed", false)));
                Assert.Equal(Row(partial, 3, skipped), Assert.Single(await QueryRowsAsync(lookup, skipped.TestName, ct, "observed", false)));
                Assert.Empty(await QueryRowsAsync(lookup, TrueCase.TestName, ct, "not-observed", false));
                return Pass;
            },
        };
        Assert.Null(await RunPanelAsync(store, run, second, "acceptance"));
        Assert.Equal(ReviewStatus.Pass, Assert.Single(await store.ListReviewsAsync(run.Id), r => r.Round == 2).Status);
    }

    [Theory]
    [InlineData("projects", true, false, false)]
    [InlineData("projects", true, true, false)]
    [InlineData("projects", false, true, false)]
    [InlineData(null, true, false, false)]
    [InlineData("configured", false, true, true)]
    public async Task Acceptance_lookup_requires_invocation_detail_when_project_execution_is_recorded(
        string? scope, bool hasExecutedTarget, bool includeNullInvocations, bool sourceComplete)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
        var payload = new Dictionary<string, object?>
        {
            ["command"] = Command,
            ["scope"] = scope,
            ["executedTargets"] = hasExecutedTarget ? new[] { "Demo.Tests.csproj" } : null,
            ["resultRows"] = 1,
            ["results"] = new[] { TrueCase },
        };
        if (includeNullInvocations) payload.Add("invocations", null);
        var output = await store.AppendOutputAsync(task.Id, "test-impact-evidence",
            JsonSerializer.Serialize(payload, TaskTestVerificationEvidence.Json));

        var runner = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                var rows = await QueryRowsAsync(AcceptanceLookup(call.Request), Method, ct, sourceComplete: sourceComplete);
                Assert.Equal(Row(output, 3, TrueCase), Assert.Single(rows));
                return Pass;
            },
        };
        Assert.Null(await RunPanelAsync(store, run, runner, "acceptance"));
        Assert.Equal(ReviewStatus.Pass, Assert.Single(await store.ListReviewsAsync(run.Id)).Status);
    }

    [Theory]
    [InlineData("Demo.Tests.csproj", null, true)]
    [InlineData("Demo.Tests.csproj", "Other.Tests.csproj", false)]
    [InlineData("Other.Tests.csproj", null, false)]
    public async Task Acceptance_lookup_checks_executed_targets_even_when_aggregate_rows_match(
        string firstTarget, string? secondTarget, bool sourceComplete)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
        var payload = new
        {
            command = Command,
            scope = "projects",
            executedTargets = secondTarget is null ? new[] { firstTarget } : new[] { firstTarget, secondTarget },
            resultRows = 1,
            results = new[] { TrueCase },
            invocations = new[] { new { target = "Demo.Tests.csproj", results = new[] { TrueCase } } },
        };
        var output = await store.AppendOutputAsync(task.Id, "test-impact-evidence",
            JsonSerializer.Serialize(payload, TaskTestVerificationEvidence.Json));

        var runner = new FakeAgentRunner();
        runner.Script(Pass);
        Assert.Null(await RunPanelAsync(store, run, runner, "acceptance"));
        var lookup = AcceptanceLookup(Assert.Single(runner.Requests));
        var rows = await QueryRowsAsync(lookup, Method, default, sourceComplete: sourceComplete);
        Assert.Equal(Row(output, 3, TrueCase), Assert.Single(rows));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("ordered-subset")]
    [InlineData("conflicting")]
    public async Task Acceptance_lookup_recovers_invocation_detail_without_counting_aggregate_copies(string aggregateShape)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var task = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 1, 3);
        var failed = FalseCase with { Outcome = SelectedTestOutcome.Failed };
        object[]? aggregate = aggregateShape switch
        {
            "partial" => [FalseCase, new { TrueCase.Method, TrueCase.TestName }],
            "ordered-subset" => [FalseCase],
            "conflicting" => [failed, TrueCase],
            _ => null,
        };
        var invocations = new[] { new { target = "Demo.Tests.csproj", results = new[] { FalseCase, TrueCase } } };
        object payload = aggregateShape == "ordered-subset"
            ? new { command = Command, results = aggregate, invocations }
            : new { command = Command, resultRows = 2, results = aggregate, invocations };
        var output = await store.AppendOutputAsync(task.Id, "test-impact-evidence",
            JsonSerializer.Serialize(payload, TaskTestVerificationEvidence.Json));
        var expected = new[] { Row(output, 3, aggregateShape == "conflicting" ? failed : FalseCase), Row(output, 3, TrueCase) };
        var runner = new FakeAgentRunner
        {
            Handler = async (call, _, ct) =>
            {
                var lookup = AcceptanceLookup(call.Request);
                Assert.Equal(expected, await QueryRowsAsync(lookup, Method, ct, "observed", false));
                Assert.Equal(expected[1], Assert.Single(await QueryRowsAsync(lookup, TrueCase.TestName, ct, "observed", false)));
                return Pass;
            },
        };
        Assert.Null(await RunPanelAsync(store, run, runner, "acceptance"));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, false)]
    public async Task Configured_and_impact_records_keep_their_own_task_execution_and_outcome(int omitted, bool complete)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var impact = await AddEvidenceAsync(store, run, 1, 1, [TrueCase]);
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, 2);
        var configured = new TaskTestVerificationEvidence("configured", "configured test command", [],
            [TrueCase with { Project = "Demo.Tests.csproj", Outcome = SelectedTestOutcome.Skipped }], omitted);
        await store.AppendOutputAsync(execution.Id, "task-test-evidence", JsonSerializer.Serialize(configured, TaskTestVerificationEvidence.Json));
        await store.AppendOutputAsync(execution.Id, "task-test-evidence", JsonSerializer.Serialize(configured with { Scope = "forged" }, TaskTestVerificationEvidence.Json));
        var lookup = await RecordedTaskResultLookup.BindAsync(store, run.Id, default);
        using var page = JsonDocument.Parse(await lookup(Method, 0, default));
        Assert.False(page.RootElement.GetProperty("sourceComplete").GetBoolean());
        var results = page.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(2, results.Length);
        Assert.Equal(impact.ExecutionId, results[0].GetProperty("executionId").GetInt64());
        Assert.Equal(execution.Id, results[1].GetProperty("executionId").GetInt64());
        Assert.Equal("Demo.Tests.csproj", results[1].GetProperty("project").GetString());
        Assert.Equal("Skipped", results[1].GetProperty("outcome").GetString());
        var other = await AddRunAsync(store, AgentBackends.Pi);
        var current = await store.AddExecutionAsync(other.Id, "implement", "implement", "model", 1, 1);
        await store.AppendOutputAsync(current.Id, "task-test-evidence", JsonSerializer.Serialize(configured, TaskTestVerificationEvidence.Json));
        var isolated = await RecordedTaskResultLookup.BindAsync(store, other.Id, default);
        using var single = JsonDocument.Parse(await isolated(Method, 0, default));
        Assert.Equal(complete, single.RootElement.GetProperty("sourceComplete").GetBoolean());
        Assert.Equal(1, single.RootElement.GetProperty("totalMatches").GetInt32());
    }

    [Theory]
    [InlineData(null, "A.csproj", true)]
    [InlineData("A.csproj", "A.csproj", true)]
    [InlineData("A.csproj", "B.csproj", false)]
    [InlineData("A.csproj", null, false)]
    public async Task Historical_detail_can_supply_but_not_replace_an_aggregate_project(
        string? aggregateProject, string? detailProject, bool recover)
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var edit = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, 1);
        var payload = new
        {
            command = Command,
            results = new[] { FalseCase with { Project = aggregateProject } },
            invocations = new[] { new { target = "A.csproj", results = new[]
                { FalseCase with { Project = detailProject }, TrueCase with { Project = "A.csproj" } } } }
        };
        await store.AppendOutputAsync(edit.Id, "test-impact-evidence", JsonSerializer.Serialize(payload, TaskTestVerificationEvidence.Json));
        var lookup = await RecordedTaskResultLookup.BindAsync(store, run.Id, default);
        using var page = JsonDocument.Parse(await lookup(Method, 0, default));
        Assert.False(page.RootElement.GetProperty("sourceComplete").GetBoolean());
        var rows = page.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(recover ? 2 : 1, rows.Length);
        Assert.All(rows, row => Assert.Equal("A.csproj", row.GetProperty("project").GetString()));
        Assert.Equal(recover ? TrueCase.TestName : FalseCase.TestName, rows.Last().GetProperty("testName").GetString());
    }

    [Fact]
    public async Task Impact_history_distinguishes_the_same_case_from_different_projects()
    {
        var store = new InMemoryRunStore();
        var run = await AddRunAsync(store, AgentBackends.Pi);
        var edit = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, 1);
        SelectedTestActual[] results =
        [
            TrueCase with { Project = "A/Tests.csproj" },
            TrueCase with { Project = "B/Tests.csproj", Outcome = SelectedTestOutcome.Skipped }
        ];
        await store.AppendOutputAsync(edit.Id, "test-impact-evidence", JsonSerializer.Serialize(
            new { command = Command, resultRows = results.Length, results }, TaskTestVerificationEvidence.Json));
        var lookup = await RecordedTaskResultLookup.BindAsync(store, run.Id, default);
        using var page = JsonDocument.Parse(await lookup(TrueCase.TestName, 0, default));
        Assert.Contains("historical", page.RootElement.GetProperty("source").GetString());
        Assert.True(page.RootElement.GetProperty("sourceComplete").GetBoolean());
        var observed = page.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(["Passed", "Skipped"], observed.Select(r => r.GetProperty("outcome").GetString()));
        Assert.Equal(results.Select(r => r.Project), observed.Select(r => r.TryGetProperty("project", out var p) ? p.GetString() : null));
    }

    private static Task<Run> AddRunAsync(IRunStore store, string backend) =>
        store.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "repo", Path.GetTempPath(), agentBackend: backend);

    private static Task<StepEnd?> RunPanelAsync(IRunStore store, Run run, FakeAgentRunner runner, params string[] reviewers)
    {
        var directory = Path.GetTempPath();
        var context = new RunContext(run, directory)
        {
            Workspace = new(directory, directory, "branch", directory, "gitdir: fake"),
            Specification = new(1, SpecificationOutcome.Clear, "scope", [new("AC1", "criterion", null, CriterionCheck.Test, null)], [], []),
        };
        var config = new FactoryConfig
        {
            AgentBackend = run.AgentBackend,
            Pi = new PiConfig { DefaultModel = "fixture/model" },
            Reviewers = reviewers.Select(name => new ReviewerConfig { Name = name }).ToList(),
        };
        var workspace = new FakeWorkspaceProvider();
        var steps = new StepRunner(store, runner, workspace, config, _ => Task.CompletedTask);
        return steps.RunAsync(new ReviewPanelStep(store, workspace, config, new RepoConfig { Review = true }, ""), context, default);
    }

    private static async Task<OutputEvent> AddEvidenceAsync(IRunStore store, Run run, int task, int attempt, SelectedTestActual[] rows)
    {
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", attempt, task);
        await store.AppendOutputAsync(execution.Id, "text", PrivateText);
        var output = await AppendEvidenceAsync(store, execution.Id, task, attempt, rows);
        var failed = rows.Any(r => r.Outcome == SelectedTestOutcome.Failed);
        await store.FinishExecutionAsync(execution.Id, failed ? ExecutionState.Failed : ExecutionState.Succeeded, 0, 0, null);
        return output;
    }

    private static Task<OutputEvent> AppendEvidenceAsync(IRunStore store, long execution, int task, int attempt, SelectedTestActual[] rows) =>
        store.AppendOutputAsync(execution, "test-impact-evidence", JsonSerializer.Serialize(new
        {
            task, attempt, command = Command, resultRows = rows.Length, scope = "projects", results = rows,
            invocations = new[] { new { target = "Demo.Tests.csproj", classes = Array.Empty<string>(), results = rows } },
            fallbackReason = PrivateText,
        }, TaskTestVerificationEvidence.Json));

    private static Func<string, int, CancellationToken, Task<string>> AcceptanceLookup(AgentRequest request)
    {
        Assert.Contains("Before reporting missing execution evidence for a named task test, query `factory_test_results`", request.Prompt);
        Assert.Contains("historical outcomes recorded during task checks in this run", request.Prompt);
        Assert.Contains("not results on the final commit", request.Prompt);
        Assert.Contains("do not prove a criterion is met", request.Prompt);
        Assert.DoesNotContain(TrueCase.TestName, request.Prompt);
        Assert.DoesNotContain(PrivateText, request.Prompt);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Empty(request.AllowedCommands);
        Assert.Empty(request.QuickCheckNames);
        Assert.Null(request.RunQuickCheck);
        Assert.Null(request.RunTrackedQuickCheck);
        return Assert.IsType<Func<string, int, CancellationToken, Task<string>>>(request.ReadTestResults);
    }

    private static void AssertNoLookup(AgentRequest request)
    {
        Assert.Null(request.ReadTestResults);
        Assert.DoesNotContain("factory_test_results", request.Prompt);
    }

    private sealed record ResultRow(int Task, long ExecutionId, int EventSequence, string Command, string Method, string TestName, string Outcome);
    private static ResultRow Row(OutputEvent output, int task, SelectedTestActual row) =>
        new(task, output.ExecutionId, output.Seq, Command, row.Method, row.TestName, row.Outcome.ToString());

    private static async Task<ResultRow[]> QueryRowsAsync(Func<string, int, CancellationToken, Task<string>> lookup,
        string identity, CancellationToken ct, string status = "observed", bool sourceComplete = true)
    {
        var json = await lookup(identity, 0, ct);
        Assert.DoesNotContain(PrivateText, json);
        using var document = JsonDocument.Parse(json);
        var result = document.RootElement;
        Assert.Equal(status, result.GetProperty("status").GetString());
        Assert.Equal(sourceComplete, result.GetProperty("sourceComplete").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("nextOffset").ValueKind);
        return ReadRows(result);
    }

    private static ResultRow[] ReadRows(JsonElement result) => result.GetProperty("results").EnumerateArray().Select(row =>
    {
        Assert.Equal(new[] { "caseAmbiguous", "command", "eventSequence", "executionId", "method", "outcome", "task", "testName" },
            row.EnumerateObject().Select(p => p.Name).Order());
        return new ResultRow(row.GetProperty("task").GetInt32(), row.GetProperty("executionId").GetInt64(),
            row.GetProperty("eventSequence").GetInt32(), row.GetProperty("command").GetString()!, row.GetProperty("method").GetString()!,
            row.GetProperty("testName").GetString()!, row.GetProperty("outcome").GetString()!);
    }).ToArray();
}
