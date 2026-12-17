using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using ScriptedRunner = CFactory.Core.Tests.FakeAgentRunner;

namespace CFactory.Host.Tests;

public sealed class FinalVerificationSchedulerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Production_selector_keeps_task_results_distinct_and_blocks_a_failed_final_suite(bool review, bool fail)
    {
        await using var h = new Harness(review);
        await h.Open();
        h.Commands.On("check one", FakeCommand.Pass(), fail ? FakeCommand.Fail(9) : FakeCommand.Pass());
        var run = await h.Submit();
        await h.StartAndWait(run.Id, fail ? RunState.Failed : RunState.Succeeded);
        Assert.Equal(fail ? new[] { "check one", "check two", "check one" } : new[] { "check one", "check two", "check one", "check two" }, h.Commands.CommandLines);
        Assert.All(await h.Store.ListVerifyResultsAsync(run.Id), r => Assert.True(r.Passed));
        var invocation = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        var candidate = (await h.Store.GetRunAsync(run.Id))!.CommitSha;
        Assert.Equal(candidate, invocation.CandidateSha);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "final-verification");
        Assert.Null(execution.Task);
        Assert.Equal("factory", execution.Role);
        Assert.Equal(!fail, invocation.Completed);
        Assert.Single(h.Workspaces.Inner.CommitMessages);
        if (review && !fail)
        {
            var panel = Assert.Single(h.Agents.Requests, r => r.Prompt.Contains("<final_verification>"));
            Assert.Contains(candidate!, panel.Prompt);
            Assert.Contains("snapshot diff", panel.Prompt);
            Assert.DoesNotContain("PRIVATE_ENV_KEY", panel.Prompt);
            Assert.DoesNotContain("PRIVATE_ENV_VALUE", panel.Prompt);
            Assert.DoesNotContain("PRIVATE_ENV_TEMPLATE", panel.Prompt);
        }
        Assert.Contains(h.Commands.Requests, r => r.Env!.ContainsKey("PRIVATE_ENV_KEY"));
    }

    [Fact]
    public async Task Failed_final_suite_records_misses_and_the_repair_task_requires_the_failed_tests()
    {
        await using var h = new Harness(false);
        h.Config = h.Config with { AutoFinalVerificationRetry = false };
        await h.Open();
        h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Fail(1, "  Failed N.T.B(x: 1) [3 ms]", "  Failed N.T.A [12 ms]", "Failed!  - Failed: 2, Passed: 5"));
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "final-verification");
        var misses = Assert.Single(await h.Store.ListOutputAsync(execution.Id), o => o.Kind == "test-impact-misses");
        var report = FinalRunMisses.Read(misses.Text)!;
        Assert.Empty(report.Selected);
        Assert.Empty(report.Trimmed);
        Assert.Equal(["N.T.A", "N.T.B"], report.Unselected);

        await h.Close();
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with { TestImpact = new() { Replaces = ["none"], TestAssemblies = ["tests/*/bin/Debug/net10.0/*.Tests.dll"] } } } };
        await h.Open();
        Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Repair final-suite failure");
        Assert.Equal(["N.T.A", "N.T.B"], repair.Evidence!.RequiredTests);
        Assert.DoesNotContain("test-impact", repair.Description);
    }

    [Fact]
    public async Task Failed_final_suite_classifies_misses_from_stored_task_check_events()
    {
        await using var h = new Harness(false);
        h.Config = h.Config with { AutoFinalVerificationRetry = false };
        await h.Open();
        h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Fail(1, "  Failed N.T.Ran [3 ms]", "  Failed N.T.Cut [3 ms]", "  Failed N.T.Never [3 ms]"));
        var run = await h.Submit();
        var check = await h.Store.AddExecutionAsync(run.Id, "implement", "implement", "fixture/model", 7, 1);
        await h.Store.AppendOutputAsync(check.Id, "test-impact-selection", System.Text.Json.JsonSerializer.Serialize(new
        {
            task = 7, attempt = 1, command = "unit", direct = new[] { "N.T.Ran" }, oneHop = new[] { "N.T.Cut" },
            unmappable = Array.Empty<string[]>(), leftToFinalRun = Array.Empty<string>(), changedMembers = 1, selectionSeconds = 0.1
        }, TaskTestVerificationEvidence.Json));
        await h.Store.AppendOutputAsync(check.Id, "test-impact-evidence", System.Text.Json.JsonSerializer.Serialize(new
        {
            task = 7, attempt = 1, command = "unit", resultRows = 0, results = Array.Empty<string>(),
            ran = new { direct = 1, oneHop = 0, unmappable = 0 }, trimmed = new { direct = 0, oneHop = 1, unmappable = 0 },
            unmappableListsRun = 0, skipped = 0
        }, TaskTestVerificationEvidence.Json));
        await h.StartAndWait(run.Id, RunState.Failed);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "final-verification");
        var report = FinalRunMisses.Read(Assert.Single(await h.Store.ListOutputAsync(execution.Id), o => o.Kind == "test-impact-misses").Text)!;
        Assert.Equal(["N.T.Ran"], report.Selected);
        Assert.Equal(["N.T.Cut"], report.Trimmed);
        Assert.Equal(["N.T.Never"], report.Unselected);
    }

    [Fact]
    public async Task Failed_final_suite_without_parsable_test_names_records_empty_misses()
    {
        await using var h = new Harness(false);
        await h.Open();
        h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Fail(1, "error CS1002: ; expected"));
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "final-verification");
        var report = FinalRunMisses.Read(Assert.Single(await h.Store.ListOutputAsync(execution.Id), o => o.Kind == "test-impact-misses").Text)!;
        Assert.Empty(report.Selected.Concat(report.Trimmed).Concat(report.Unselected));
    }

    [Fact]
    public async Task Existing_integration_plan_can_reach_final_verification_without_a_separate_unit_task()
    {
        await using var h = new Harness(true);
        h.Config = h.Config with { Reviewers = [new() { Name = "acceptance" }], Repos = new() { ["r"] = h.Repo with { Investigate = true } } };
        await h.Open();
        h.Agents.AnswersInvestigation = false;
        h.Agents.Handler = (call, _, _) => Task.FromResult(new AgentResult(true, null, 1, 1,
            call.Request.Role == "investigate" ? """
                {"summary":"verification","criteria":[{"id":"AC1","text":"Existing integration behavior","check":"test",
                "verification":{"risk":"boundary","existingEvidence":"tests/Integration.cs","gaps":"none","level":"integration","ownership":"none"}}],
                "gaps":[],"tasks":[{"title":"Deliver","description":"Deliver behavior","criteria":["AC1"]}]}
                """ : call.Request.Role == "review" && call.Request.Prompt.Contains("You are the acceptance reviewer")
                ? """{"approved":true,"summary":"ok","criteria":[{"id":"AC1","met":true,"reason":"existing test"}],"findings":[]}"""
                : call.Request.Role == "review" ? """{"summary":"ok","findings":[]}""" : null));
        var run = await h.Scheduler.SubmitAsync("text", "title", "Preserve the existing integration behavior.", "r", h.Repo.Path);
        await h.StartAndWait(run.Id, RunState.Succeeded);
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal("tests/Integration.cs", Assert.Single((await h.Store.GetSpecificationAsync(run.Id))!.Criteria).Verification!.ExistingEvidence);
        Assert.Single(h.Workspaces.Inner.CommitMessages);
        Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Completed);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null && r.Approved);
    }

    [Fact]
    public async Task Missing_verification_blocks_the_sqlite_scheduler_and_survives_reopen()
    {
        await using var h = new Harness(true);
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with { Investigate = true } } };
        await h.Open();
        h.Agents.AnswersInvestigation = false;
        h.Agents.Handler = (call, _, _) => Task.FromResult(new AgentResult(true, null, 1, 1,
            call.Request.Role == "investigate" ? """
                {"summary":"verification","criteria":[
                  {"id":"AC1","text":"Existing integration","check":"test","verification":{"risk":"boundary","existingEvidence":"tests/Integration.cs","gaps":"none","level":"integration","ownership":"none"}},
                  {"id":"AC2","text":"Required unit test","check":"test","verification":{"risk":"failure","existingEvidence":"unknown","gaps":"PBI requires unit test","level":"unit","ownership":"Deliver"}}
                ],"gaps":[],"tasks":[{"title":"Deliver","description":"Deliver behavior and verification","criteria":["AC1","AC2"]}]}
                """ : call.Request.Role == "review" ? """
                {"summary":"missing test","findings":[{"severity":"must","criterion":"AC2","problem":"The required unit test is absent","criterionEvidence":{"kind":"test-gap","trigger":"The required unit boundary is exercised","failure":"The required behavior is unverified","inspection":{"result":"no-tests-found","searched":"unit test fixtures","missing":"No unit test verifies the behavior"}}}]}
                """ : null));
        var run = await h.Scheduler.SubmitAsync("text", "title", "Existing integration behavior must remain. Add the behavior and a unit test.", "r", h.Repo.Path);
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Empty(h.Workspaces.Inner.CommitMessages);
        Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.False(Assert.Single(await h.Store.ListReviewsAsync(run.Id)).Approved);
        await h.Close();
        await h.Open();
        var stored = (await h.Store.GetSpecificationAsync(run.Id))!;
        Assert.Equal("tests/Integration.cs", stored.Criteria[0].Verification!.ExistingEvidence);
        Assert.Equal("PBI requires unit test", stored.Criteria[1].Verification!.Gaps);
        Assert.Equal(CriterionCheck.Test, stored.Criteria[1].Check);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal("AC2", Assert.Single(Assert.Single(await h.Store.ListReviewsAsync(run.Id)).Findings).Criterion);
    }

    [Fact]
    public async Task Interrupted_final_suite_reopens_and_retries_original_enrollment_without_reimplementing()
    {
        await using var h = new Harness(false);
        await h.Open();
        h.Commands.On("check two", FakeCommand.Pass(), FakeCommand.Hold());
        var run = await h.Submit();
        h.Start();
        await h.Commands.WaitForCallAsync(3);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);
        var before = (await h.Store.ListTasksAsync(run.Id)).ToArray();
        var checks = (await h.Store.ListVerifyResultsAsync(run.Id)).ToArray();
        var original = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.False(original.Completed);
        await h.Close();
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with { FinalVerification = false, Verify = [new() { Name = "replacement", Command = "replacement" }] } } };
        h.Commands = new FakeCommandRunner();
        await h.Open();
        Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
        await h.StartAndWait(run.Id, RunState.Succeeded);
        Assert.Equal(new[] { "check one", "check two" }, h.Commands.CommandLines);
        Assert.Single(h.Workspaces.Inner.CommitMessages);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before), System.Text.Json.JsonSerializer.Serialize(await h.Store.ListTasksAsync(run.Id)));
        Assert.Equal(checks, await h.Store.ListVerifyResultsAsync(run.Id));
        var invocations = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(2, invocations.Count);
        Assert.Equal(original, invocations[0] with { Outcomes = original.Outcomes });
        Assert.Equal(original.CandidateSha, invocations[1].CandidateSha);
        Assert.NotNull(await h.Store.FindFinalVerificationPassAsync(run.Id, original.CandidateSha));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dirty_candidate_before_or_during_final_check_cannot_succeed(bool during)
    {
        await using var h = new Harness(false);
        await h.Open();
        if (during) h.Commands.OnRun = _ => { if (h.Commands.Requests.Count >= 3) h.Workspaces.Dirty = true; };
        else h.Workspaces.AfterCommit = () => h.Workspaces.Dirty = true;
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Null(await h.Store.FindFinalVerificationPassAsync(run.Id, h.Workspaces.Inner.CommitSha));
        Assert.Equal(during ? 1 : 0, (await h.Store.ListFinalVerificationsAsync(run.Id)).Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Default_off_and_empty_suites_remain_unenrolled(bool enabled, bool empty)
    {
        await using var h = new Harness(false);
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with { FinalVerification = enabled && empty, Verify = empty ? [] : h.Repo.Verify } } };
        await h.Open();
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Succeeded);
        Assert.Null(await h.Store.GetFinalVerificationEnrollmentAsync(run.Id));
        Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Equal(empty ? 0 : 2, h.Commands.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dirty_candidate_cannot_escape_through_empty_panel_or_after_panel_approval(bool empty)
    {
        await using var h = new Harness(true);
        if (empty) h.Config = h.Config with { Reviewers = [] };
        await h.Open();
        h.Workspaces.OnValidate = call => { if (call == (empty ? 3 : 5)) h.Workspaces.Dirty = true; };
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Equal(empty ? 0 : 1, h.Agents.Requests.Count(r => r.Prompt.Contains("<final_verification>")));
    }

    [Fact]
    public async Task Loaded_configuration_enrolls_submit_proceed_and_benchmark_atomically_and_survives_reopen()
    {
        await using var h = new Harness(false);
        Directory.CreateDirectory(h.Root);
        var path = Path.Combine(h.Root, "config.json");
        await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(h.Config, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        h.Config = FactoryConfig.Load(path);
        await h.Open();
        var submitted = await h.Submit();
        await h.Store.SetRunStateAsync(submitted.Id, RunState.Running);
        await h.Store.AddSpecificationAsync(submitted.Id, new Specification(0, SpecificationOutcome.NeedsClarification, "scope", [], [], []));
        await h.Store.SetRunStateAsync(submitted.Id, RunState.NeedsClarification);
        var proceeded = (await h.Scheduler.ProceedAsync(submitted.Id))!;
        var directory = Path.Combine(h.Root, "bench", "case");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "case.md"), "---\nrepo: r\nbaseCommit: abc1234\ntitle: case\n---\nImplement change.\n");
        var service = new BenchService(h.Store, h.Config, h.Workspaces, h.Root);
        var bench = await service.StartAsync([], 1, null, CancellationToken.None);
        var item = Assert.Single(await h.Store.ListBenchItemsAsync(bench.Bench.Id));
        await h.Close();
        await h.Open();
        var expected = System.Text.Json.JsonSerializer.Serialize(h.Repo.Verify);
        foreach (var id in new[] { submitted.Id, proceeded.Id, item.RunId })
        {
            Assert.True((await h.Store.GetRunAsync(id))!.FinalVerificationEnrolled);
            Assert.Equal(expected, System.Text.Json.JsonSerializer.Serialize(await h.Store.GetFinalVerificationEnrollmentAsync(id)));
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(id));
        }
        var text = await h.Scheduler.SubmitAsync("text", "title", "summarise");
        Assert.Null(await h.Store.GetFinalVerificationEnrollmentAsync(text.Id));
    }

    [Theory]
    [InlineData(TaskState.Failed, RunState.Failed)]
    [InlineData(TaskState.Blocked, RunState.Blocked)]
    public async Task Unsuccessful_exhaustion_never_starts_an_invocation(TaskState taskState, RunState expected)
    {
        await using var h = new Harness(false);
        await h.Open();
        var run = await h.Submit();
        await h.Store.AddTasksAsync(run.Id, 1, [TaskPlan.Single("work", [])]);
        await h.Store.SetTaskStateAsync(run.Id, 1, taskState);
        await h.StartAndWait(run.Id, expected);
        Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Empty(h.Commands.Requests);
    }

    [Fact]
    public async Task Failed_task_checks_never_start_final_verification()
    {
        await using var h = new Harness(false);
        await h.Open();
        h.Commands.On("check one", FakeCommand.Fail(1));
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Empty(h.Workspaces.Inner.CommitMessages);
    }

    [Fact]
    public async Task Timeout_is_distinct_failed_final_evidence_not_a_task_failure()
    {
        await using var h = new Harness(false);
        h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Timeout());
        await h.Open();
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        var invocation = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Equal(FinalVerificationOutcome.TimedOut, Assert.Single(invocation.Outcomes).Outcome);
        Assert.All(await h.Store.ListTasksAsync(run.Id), t => Assert.Equal(TaskState.Done, t.State));
        Assert.All(await h.Store.ListVerifyResultsAsync(run.Id), r => Assert.True(r.Passed));
    }

    [Fact]
    public async Task Both_panel_dispatches_use_persisted_pass_without_environment_or_output_metadata()
    {
        await using var h = new Harness(true);
        var variable = "PRIVATE_ENV_TEMPLATE_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, "PRIVATE_EXPANDED_VALUE");
        try
        {
            var suite = h.Repo.Verify.Select(c => c with { Env = new() { ["PRIVATE_ENV_KEY"] = "%" + variable + "%" } }).ToList();
            h.Config = h.Config with { Reviewers = [new() { Name = "acceptance" }, new() { Name = "code-quality" }], Repos = new() { ["r"] = h.Repo with { Verify = suite } } };
            h.Commands.On("check one", FakeCommand.Pass("PRIVATE_OUTPUT_SENTINEL"));
            await h.Open();
            h.Agents.Handler = (call, index, ct) => Task.FromResult(new AgentResult(true, null, 1, 1, call.Request.Role != "review" ? null
                : call.Request.Prompt.Contains("You are the acceptance reviewer")
                    ? "{\"summary\":\"pass\",\"criteria\":[{\"id\":\"AC1\",\"met\":true,\"reason\":\"proved\"}],\"findings\":[]}"
                    : "{\"summary\":\"pass\",\"findings\":[]}"));
            var run = await h.Submit();
            await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "scope", [new("AC1", "works", null, CriterionCheck.Test, "test")], [], []));
            await h.StartAndWait(run.Id, RunState.Succeeded);
            var pass = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
            var panels = h.Agents.Requests.Where(r => r.Prompt.Contains("<final_verification>")).ToList();
            Assert.Equal(2, panels.Count);
            foreach (var panel in panels)
            {
                var json = panel.Prompt.Split("<final_verification>")[1].Split("</final_verification>")[0];
                using var document = System.Text.Json.JsonDocument.Parse(json);
                Assert.Equal(pass.CandidateSha, document.RootElement.GetProperty("candidate").GetString());
                Assert.Equal(pass.ExecutionId, document.RootElement.GetProperty("execution").GetInt64());
                Assert.Equal(pass.Outcomes.Select(o => o.Name), document.RootElement.GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
                Assert.DoesNotContain("PRIVATE_", panel.Prompt);
            }
            Assert.All(h.Commands.Requests, r => Assert.Equal("PRIVATE_EXPANDED_VALUE", r.Env!["PRIVATE_ENV_KEY"]));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Both_real_repair_routes_reverify_new_commit_before_next_panel(bool automatic, bool failB)
    {
        await using var h = new Harness(true);
        h.Config = h.Config with { AutoFinalReviewRepair = automatic };
        await h.Open();
        var panels = new List<string>();
        var implementations = 0;
        h.Agents.Handler = (call, index, ct) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "implement")
            {
                h.Workspaces.Inner.CommitSha = ++implementations == 1 ? "candidate-A" : "candidate-B";
                answer = PanelReply.Success(request);
            }
            if (request.Role == "review")
            {
                var panel = request.Prompt.Contains("<final_verification>");
                if (panel) panels.Add(request.Prompt);
                answer = panel && panels.Count == 1
                    ? "{\"summary\":\"repair\",\"findings\":[{\"severity\":\"must\",\"file\":\"a.cs\",\"line\":1,\"problem\":\"broken\",\"fix\":\"repair it\"}]}"
                    : "{\"summary\":\"pass\",\"findings\":[]}";
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        if (failB) h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Fail(1));
        var run = await h.Submit();
        h.Start();
        if (!automatic)
        {
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
            Assert.NotNull(await h.Scheduler.FixAsync(run.Id, [], true, "repair"));
        }
        await h.Notifier.WaitForRunStateAsync(run.Id, failB ? RunState.Failed : RunState.Succeeded);
        Assert.Equal(2, implementations);
        var invocations = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(new[] { "candidate-A", "candidate-B" }, invocations.Select(i => i.CandidateSha));
        Assert.Contains("candidate-A", panels[0]);
        Assert.Equal(failB ? 1 : 2, panels.Count);
        if (!failB) Assert.Contains("candidate-B", panels[1]);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(2, tasks.Count);
        Assert.Equal(1, tasks[1].FixRound);
        Assert.Equal(TaskState.Done, tasks[1].State);
        Assert.Equal("candidate-A", tasks[0].CommitSha);
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var allocation = await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id);
        Assert.Equal(automatic, allocation is not null);
        if (allocation is not null) Assert.Equal(tasks[1].Number, allocation.TaskNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_change_and_error_only_sendbacks_keep_the_same_verified_candidate(bool errorOnly)
    {
        await using var h = new Harness(true);
        await h.Open();
        var implementations = 0;
        var panels = 0;
        h.Agents.Handler = (call, index, ct) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "implement" && ++implementations > 1)
            {
                h.Workspaces.Inner.ChangedFiles = [[]];
                answer = PanelReply.Success(request, dispute: true);
            }
            if (request.Role == "review")
            {
                var panel = request.Prompt.Contains("<final_verification>");
                if (panel) panels++;
                answer = panel && (errorOnly ? panels <= 2 : panels == 1)
                    ? errorOnly ? "unreadable" : "{\"summary\":\"repair\",\"findings\":[{\"severity\":\"must\",\"file\":\"a.cs\",\"line\":1,\"problem\":\"broken\",\"fix\":\"repair\"}]}"
                    : "{\"summary\":\"pass\",\"findings\":[]}";
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.ReviewFailed);
        await h.Scheduler.FixAsync(run.Id, [], true, "retry");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Single(h.Workspaces.Inner.CommitMessages);
        Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Equal(errorOnly ? 1 : 2, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(errorOnly ? 1 : 2, implementations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_accept_requires_clean_current_pass_and_refusal_writes_nothing(bool dirty)
    {
        await using var h = new Harness(true);
        await h.Open();
        h.Agents.Handler = (call, index, ct) => Task.FromResult(new AgentResult(true, null, 1, 1,
            call.Request.Role != "review" ? null : call.Request.Prompt.Contains("<final_verification>")
                ? "{\"summary\":\"repair\",\"findings\":[{\"severity\":\"must\",\"file\":\"a.cs\",\"line\":1,\"problem\":\"broken\",\"fix\":\"repair\"}]}"
                : "{\"summary\":\"pass\",\"findings\":[]}"));
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.ReviewFailed);
        h.Workspaces.Dirty = dirty;
        if (dirty)
        {
            await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.AcceptAsync(run.Id, "accept"));
            Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
            Assert.Equal(RunState.ReviewFailed, (await h.Store.GetRunAsync(run.Id))!.State);
        }
        else Assert.Equal(RunState.Succeeded, (await h.Scheduler.AcceptAsync(run.Id, "accept"))!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_accept_rejects_stale_or_incomplete_evidence_without_recording_a_decision(bool incomplete)
    {
        await using var h = new Harness(true);
        await h.Open();
        h.Agents.Handler = (call, index, ct) => Task.FromResult(new AgentResult(true, null, 1, 1, call.Request.Role != "review" ? null
            : call.Request.Prompt.Contains("<final_verification>")
                ? "{\"summary\":\"repair\",\"findings\":[{\"severity\":\"must\",\"file\":\"a.cs\",\"line\":1,\"problem\":\"broken\",\"fix\":\"repair\"}]}"
                : "{\"summary\":\"pass\",\"findings\":[]}"));
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.ReviewFailed);
        h.Workspaces.Inner.CommitSha = "new-candidate";
        await h.Store.SetRunCommitAsync(run.Id, "new-candidate", ["a.cs"]);
        if (incomplete)
        {
            var execution = await h.Store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
            var invocation = await h.Store.StartFinalVerificationAsync(run.Id, "new-candidate", execution.Id);
            for (var i = 0; i < h.Repo.Verify.Count; i++) await h.Store.AddFinalVerificationOutcomeAsync(invocation,
                new(i, h.Repo.Verify[i].Name, FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
            await h.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
        }
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.AcceptAsync(run.Id, "accept"));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(RunState.ReviewFailed, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    internal sealed class Harness(bool review) : IAsyncDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "cf-final-" + Guid.NewGuid().ToString("N"));
        internal RepoConfig Repo => Config.Repos["r"];
        internal FactoryConfig Config = new() { MaxAttempts = 1, MaxReplans = 0, Reviewers = [new() { Name = "code-quality" }], Repos = new() { ["r"] = new()
        {
            Path = Path.Combine(Path.GetTempPath(), "final-fake-repo"), Investigate = false, Review = review, FinalVerification = true,
            Verify = [new() { Name = "one", Command = "check", Args = ["one"], Env = new() { ["PRIVATE_ENV_KEY"] = "PRIVATE_ENV_VALUE" } }, new() { Name = "two", Command = "check", Args = ["two"] }]
        } } };
        internal SqliteRunStore Store = null!;
        internal RunScheduler Scheduler = null!;
        internal RecordingNotifier Notifier = null!;
        internal FakeCommandRunner Commands = new();
        internal CandidateWorkspace Workspaces = new();
        internal ScriptedRunner Agents = new();
        private CancellationTokenSource? stop;
        private Task? loop;
        internal async Task Open(IWorkspaceProvider? provider = null)
        {
            Store = new SqliteRunStore(Path.Combine(Root, "runs.db"), TimeProvider.System);
            await Store.InitializeAsync();
            // This wait spans the whole SQLite-backed pipeline, including the final suite and panel.
            Notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(30) };
            Agents = new ScriptedRunner();
            Agents.Handler = (call, index, ct) => Task.FromResult(new AgentResult(true, null, 1, 1,
                call.Request.Role == "review" ? "{\"summary\":\"pass\",\"findings\":[]}" : null));
            provider ??= Workspaces;
            var selector = new PipelineSelector(Store, provider, Config, Path.Combine(Root, "trees"), Commands, new RulesLocation(Path.Combine(Root, "rules"), false));
            Scheduler = new RunScheduler(Store, Agents, selector, provider, Config, Notifier, Root);
        }
        internal Task<Run> Submit() => Scheduler.SubmitAsync("text", "title", "Implement change", "r", Repo.Path);
        internal void Start() { stop = new(); loop = Scheduler.RunLoopAsync(stop.Token); }
        internal async Task StartAndWait(long id, RunState state)
        {
            Start();
            try { await Notifier.WaitForRunStateAsync(id, state); }
            catch (TimeoutException ex)
            {
                var run = await Store.GetRunAsync(id);
                throw new TimeoutException($"No {state} notification for run {id} within {Notifier.WaitTimeout}. " +
                    $"Stored state after timeout: {run?.State}; failure: {run?.FailureReason}", ex);
            }
        }
        internal async Task Close()
        {
            if (stop is not null) { stop.Cancel(); await loop!.WaitAsync(TimeSpan.FromSeconds(10)); stop.Dispose(); stop = null; }
            await Store.DisposeAsync();
        }
        public async ValueTask DisposeAsync() { await Close(); if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }

    internal sealed class CandidateWorkspace : IWorkspaceProvider, IWorkspaceCandidateValidator, IWorkspaceCommittedSnapshot, IWorkspaceRepairCommitter
    {
        internal FakeWorkspaceProvider Inner = new();
        internal bool Dirty;
        internal Action? AfterCommit;
        internal Action<int>? OnValidate;
        private int validationCalls;
        public Task ValidateCandidateAsync(Workspace w, string sha, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            OnValidate?.Invoke(++validationCalls);
            if (Dirty || sha != Inner.CommitSha) throw new WorkspaceException("dirty or moved candidate");
            return Task.CompletedTask;
        }
        public Task<string> DiffAtCommitAsync(Workspace w, string sha, CancellationToken ct) => Task.FromResult("snapshot diff");
        public Task<IReadOnlyList<string>> ChangedFilesAtCommitAsync(Workspace w, string sha, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["a.cs"]);
        public Task<Workspace> CreateAsync(string r, string b, string p, string n, CancellationToken ct) => Inner.CreateAsync(r,b,p,n,ct);
        public Task<Workspace> OpenAsync(string r, string b, string p, string n, CancellationToken ct) => Inner.OpenAsync(r,b,p,n,ct);
        public Task VerifyAsync(Workspace w, CancellationToken ct) => Inner.VerifyAsync(w,ct);
        public Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace w, CancellationToken ct) => Inner.ChangedFilesAsync(w,ct);
        public Task<string?> VerificationCandidateAsync(Workspace w, CancellationToken ct) => Inner.VerificationCandidateAsync(w, ct);
        internal string? Head;
        public Task VerifyRepairHeadAsync(Workspace w, string parent, CancellationToken ct) =>
            Head == parent ? Task.CompletedTask : throw new WorkspaceException("Final-suite repair parent changed.");
        public async Task<string> CommitRepairAsync(Workspace w, string parent, string m, CancellationToken ct)
        {
            await VerifyRepairHeadAsync(w, parent, ct);
            return await CommitAllAsync(w,m,ct);
        }
        public async Task<string> CommitAllAsync(Workspace w, string m, CancellationToken ct) { var sha = await Inner.CommitAllAsync(w,m,ct); Head = sha; AfterCommit?.Invoke(); return sha; }
        public Task<string> DiffAsync(Workspace w, CancellationToken ct) => Inner.DiffAsync(w,ct);
        public Task<string> DiffFromBaseAsync(Workspace w, CancellationToken ct) => Inner.DiffFromBaseAsync(w,ct);
        public Task ResetAsync(Workspace w, CancellationToken ct) => Inner.ResetAsync(w,ct);
        public Task RemoveAsync(string r, string p, string? b, CancellationToken ct) => Inner.RemoveAsync(r,p,b,ct);
    }
}
