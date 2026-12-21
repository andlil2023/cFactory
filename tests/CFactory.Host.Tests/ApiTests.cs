using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public class ApiTests
{
    private static readonly SubmitRequest Valid = new("text", "Add a logout button", "Add a logout button. AC: back to login.");

    private static async Task<RunDto> SubmitAsync(TestFactory factory, SubmitRequest? request = null)
    {
        var response = await factory.Http.PostAsJsonAsync("/api/runs", request ?? Valid);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RunDto>())!;
    }

    private static Task<RunDto> WaitForStateAsync(TestFactory factory, long id, string state) =>
        Poll.UntilAsync(async () => (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!.Run,
            run => run.State == state);

    private static readonly Dictionary<string, RepoConfig> Repos = new() { ["cfactory"] = new RepoConfig { Path = @"C:\repos\cfactory" } };

    private static SubmitRequest ForRepo(string repo) => Valid with { Repo = repo };

    private static async Task<RunDetailDto> DetailAsync(TestFactory factory, long id) =>
        (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!;

    [Fact]
    public async Task Submit_with_a_known_repository_queues_a_repository_run()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var response = await factory.Http.PostAsJsonAsync("/api/runs", ForRepo("CFactory"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<RunDto>())!;

        Assert.Equal("cfactory", (await DetailAsync(factory, created.Id)).Run.Repo);
    }

    [Fact]
    public async Task Submit_with_an_unknown_repository_is_refused_and_nothing_is_queued()
    {
        var repos = new Dictionary<string, RepoConfig> { ["a"] = new() { Path = "x" }, ["b"] = new() { Path = "y" } };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: repos);
        var response = await factory.Http.PostAsJsonAsync("/api/runs", ForRepo("zzz"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Unknown repository 'zzz'. Configured repositories: a, b.", await response.Content.ReadAsStringAsync());
        Assert.Empty((await factory.Http.GetFromJsonAsync<List<RunDto>>("/api/runs"))!);
    }

    [Fact]
    public async Task Submit_with_an_unknown_repository_when_none_are_configured_says_none()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.PostAsJsonAsync("/api/runs", ForRepo("zzz"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Unknown repository 'zzz'. Configured repositories: none.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_repository_run_ends_with_branch_commit_and_changed_files_in_its_detail()
    {
        var workspaces = new CFactory.Core.Tests.FakeWorkspaceProvider { ChangedFiles = [["src/a.cs", "b.txt"]] };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), workspaces, Repos);
        var created = await SubmitAsync(factory, ForRepo("cfactory"));
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var detail = await DetailAsync(factory, created.Id);
        Assert.Equal($"cfactory/run-{created.Id}", detail.Run.Branch);
        Assert.Equal(workspaces.CommitSha, detail.Run.CommitSha);
        Assert.Equal(["src/a.cs", "b.txt"], detail.ChangedFiles);
        Assert.False(string.IsNullOrEmpty(detail.WorktreePath));
        Assert.Equal("sonnet", detail.Run.Model);
        Assert.Contains(detail.Executions, e => e.Role == "factory");
    }

    [Fact]
    public async Task Detail_lists_feedback_records()
    {
        var workspaces = new CFactory.Core.Tests.FakeWorkspaceProvider { ChangedFiles = [[]] };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), workspaces, Repos);
        var created = await SubmitAsync(factory, ForRepo("cfactory"));
        await WaitForStateAsync(factory, created.Id, "Failed");

        var detail = await DetailAsync(factory, created.Id);
        var feedback = Assert.Single(detail.Feedback!);
        Assert.Equal("implement", feedback.Step);
        Assert.Equal("no-changes", feedback.Reason);
        Assert.Equal(1, feedback.Attempt);
        Assert.DoesNotContain(2, detail.Executions.Select(e => e.Attempt));
    }

    [Fact]
    public async Task Run_detail_carries_the_reviews()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await factory.Store.AddReviewAsync(run.Id, new Review(1, 7, false, "bad", ["a"],
            [new ReviewFinding(RuleSeverity.Must, "a", "x.cs", 3, "p", "f")]));

        var review = Assert.Single((await DetailAsync(factory, run.Id)).Reviews!);
        Assert.Equal("rejected", review.Outcome);
        Assert.Equal(7, review.ExecutionId);
        Assert.Equal("must", review.Findings[0].Severity);
        Assert.Equal("x.cs", review.Findings[0].File);
    }

    private static readonly TaskDraft DraftOne = new("First", "do one", ["c1"], ["src"]);
    private static readonly TaskDraft DraftTwo = new("Second", "do two", ["c2"], []);

    [Fact]
    public async Task Detail_lists_tasks_and_replans()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await factory.Store.AddTasksAsync(run.Id, 1, [DraftOne, DraftTwo]);
        await factory.Store.SetTaskDoneAsync(run.Id, 1, "abc123", ["a.cs"]);
        var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "sonnet", 2, 2);
        await factory.Store.AddFeedbackAsync(run.Id, "implement", new AttemptFeedback(1, "verify", "failed", "s", "d", []), 2);
        await factory.Store.AddReviewAsync(run.Id, new Review(1, execution.Id, true, "ok", [], [], default, 2));
        await factory.Store.AddReplanAsync(run.Id, new Replan(1, 1, execution.Id, true, "why", ["AC1"]));

        var detail = await DetailAsync(factory, run.Id);

        Assert.Equal([1, 2], detail.Tasks!.Select(t => t.Number));
        Assert.Equal(["Done", "Pending"], detail.Tasks!.Select(t => t.State));
        Assert.Equal(["c1"], detail.Tasks![0].Criteria);
        Assert.Equal("abc123", detail.Tasks![0].CommitSha);
        Assert.Equal(["a.cs"], detail.Tasks![0].ChangedFiles);
        Assert.Equal(2, detail.Tasks![1].Attempts);
        Assert.Equal(2, Assert.Single(detail.Executions).Task);
        Assert.Equal(2, Assert.Single(detail.Feedback!).Task);
        Assert.Equal(2, Assert.Single(detail.Reviews!).Task);
        var replan = Assert.Single(detail.Replans!);
        Assert.Equal((1, 1, true, "why"), (replan.Plan, replan.FailedTask, replan.Solvable, replan.Reason));
        Assert.Equal(["AC1"], replan.Met);
        Assert.Equal((2, 1), (detail.Run.TaskCount, detail.Run.TasksDone));
    }

    [Fact]
    public async Task Detail_of_a_one_task_run_lists_one_task()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await factory.Store.AddTasksAsync(run.Id, 1, [DraftOne]);

        var detail = await DetailAsync(factory, run.Id);

        Assert.Equal("First", Assert.Single(detail.Tasks!).Title);
        Assert.Equal(1, detail.Run.TaskCount);
    }

    [Fact]
    public async Task The_run_list_carries_the_task_counts()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await factory.Store.AddTasksAsync(run.Id, 1, [DraftOne, DraftTwo]);
        await factory.Store.SetTaskDoneAsync(run.Id, 1, "abc123", []);

        var listed = Assert.Single((await factory.Http.GetFromJsonAsync<List<RunDto>>("/api/runs"))!);

        Assert.Equal((2, 1), (listed.TaskCount, listed.TasksDone));
    }

    [Fact]
    public async Task Clean_removes_the_worktree_of_a_finished_run()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var created = await SubmitAsync(factory, ForRepo("cfactory"));
        await WaitForStateAsync(factory, created.Id, "Succeeded");
        var before = await DetailAsync(factory, created.Id);

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/clean", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal([(Repos["cfactory"].Path, before.WorktreePath!, (string?)before.Run.Branch)], factory.Workspaces.Removed);
        Assert.Equal($"cfactory/run-{created.Id}", before.Run.Branch);
        var after = await DetailAsync(factory, created.Id);
        Assert.Null(after.WorktreePath);
        Assert.Equal(before.Run.Branch, after.Run.Branch);
    }

    [Fact]
    public async Task Clean_is_refused_for_a_running_run()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner, repos: Repos);
        var created = await SubmitAsync(factory, ForRepo("cfactory"));
        await runner.Started;

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/clean", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains($"Run #{created.Id} is still Running.", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("remove", factory.Workspaces.Calls);
    }

    [Fact]
    public async Task Clean_is_refused_for_a_run_without_a_worktree()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/clean", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains($"Run #{created.Id} has no worktree.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Clean_of_an_unknown_run_is_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.PostAsync("/api/runs/999/clean", null)).StatusCode);
    }

    [Fact]
    public async Task Clean_reports_a_workspace_failure_as_500_and_keeps_the_worktree_recorded()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        factory.Workspaces.Throws["remove"] = new WorkspaceException("not a worktree");
        var created = await SubmitAsync(factory, ForRepo("cfactory"));
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/clean", null);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("not a worktree", await response.Content.ReadAsStringAsync());
        Assert.NotNull((await DetailAsync(factory, created.Id)).WorktreePath);
    }

    internal const string AzJson = """{"pullRequestId": 42, "repository": {"webUrl": "https://dev.azure.com/o/p/_git/r"}}""";
    internal const string PrUrl = "https://dev.azure.com/o/p/_git/r/pullrequest/42";

    /// <summary>A succeeded repository run with a branch, put in the store directly.</summary>
    internal static async Task<Run> SeedSucceededRepoRunAsync(TestFactory factory, string source = "pbi:7")
    {
        var run = await factory.SeedRunAsync(RunState.Succeeded, source, "Add logout", PbiSnapshot.Create("body"), "cfactory",
            Repos["cfactory"].Path);
        // The branch carries the run id, known only after the insert; setting it does not change the state.
        return await factory.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", @"C:\w");
    }

    private static async Task<(string Body, HttpStatusCode Status)> PostPrAsync(TestFactory factory, long id)
    {
        var response = await factory.Http.PostAsync($"/api/runs/{id}/pull-request", null);
        return (await response.Content.ReadAsStringAsync(), response.StatusCode);
    }

    [Fact]
    public async Task Pull_request_pushes_creates_a_draft_and_shows_in_the_detail()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: new ScriptedAz(commands, AzJson));
        var run = await SeedSucceededRepoRunAsync(factory);

        var (_, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.OK, status);
        var detail = await DetailAsync(factory, run.Id);
        Assert.Equal((42, PrUrl), (detail.Run.PullRequestId, detail.Run.PullRequestUrl));
        Assert.Equal(new[] { "git remote get-url --push --all origin", $"git push origin cfactory/run-{run.Id}" }, commands.CommandLines.Take(2).ToArray());
        var az = commands.Requests[2];
        Assert.Contains("--draft", az.Args);
        Assert.Equal("7", az.Args[az.Args.ToList().IndexOf("--work-items") + 1]);
        Assert.Contains("cFactory run #" + run.Id + " for PBI 7", az.Args[az.Args.ToList().IndexOf("--description") + 1]);
    }

    [Fact]
    public async Task Pull_request_of_an_unknown_run_is_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        Assert.Equal(HttpStatusCode.NotFound, (await PostPrAsync(factory, 999)).Status);
    }

    [Fact]
    public async Task Pull_request_is_refused_for_a_run_that_is_not_succeeded_and_runs_nothing()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: commands, startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path);

        var (body, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("not Succeeded", body);
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Pull_request_is_refused_for_a_run_without_repository()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: commands);
        var run = await factory.SeedRunAsync(RunState.Succeeded);

        var (body, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("no repository or branch", body);
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Pull_request_is_refused_without_origin_and_nothing_is_pushed()
    {
        var commands = new FakeCommandRunner().On("git remote get-url --push --all origin", FakeCommand.Fail(2, "no such remote"));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: commands);
        var run = await SeedSucceededRepoRunAsync(factory);

        var (body, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("no git remote 'origin'", body);
        Assert.DoesNotContain(commands.CommandLines, l => l.StartsWith("git push") || l.StartsWith("az"));
    }

    [Fact]
    public async Task Pull_request_is_refused_when_one_exists_and_shows_its_url()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: commands);
        var run = await SeedSucceededRepoRunAsync(factory);
        await factory.Store.SetRunPullRequestAsync(run.Id, 5, "https://x/pullrequest/5");

        var (body, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("https://x/pullrequest/5", body);
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Pull_request_push_failure_returns_the_output_and_stores_nothing()
    {
        var commands = new FakeCommandRunner()
            .On("git remote get-url --push --all origin", FakeCommand.Pass("https://dev.azure.com/o/p/_git/r"))
            .On("git push origin cfactory/run-1", FakeCommand.Fail(1, "remote: access denied"));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: commands);
        var run = await SeedSucceededRepoRunAsync(factory);

        var (body, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("remote: access denied", body);
        Assert.Null((await DetailAsync(factory, run.Id)).Run.PullRequestId);
    }

    [Fact]
    public async Task Pull_request_az_failure_can_be_retried()
    {
        var commands = new FakeCommandRunner();
        var az = new ScriptedAz(commands, ("ERROR: not logged in", 1), (AzJson, 0));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: az);
        var run = await SeedSucceededRepoRunAsync(factory);

        var (body, status) = await PostPrAsync(factory, run.Id);
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("not logged in", body);
        Assert.Null((await DetailAsync(factory, run.Id)).Run.PullRequestId);

        Assert.Equal(HttpStatusCode.OK, (await PostPrAsync(factory, run.Id)).Status);
        Assert.Equal(42, (await DetailAsync(factory, run.Id)).Run.PullRequestId);
        Assert.Equal(2, commands.CommandLines.Count(l => l.StartsWith("git push")));
    }

    [Fact]
    public async Task Pull_request_az_that_is_not_installed_is_a_failure_and_stores_nothing()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos,
            commands: new ScriptedAz(commands, "", 0, throws: true));
        var run = await SeedSucceededRepoRunAsync(factory);

        var (body, status) = await PostPrAsync(factory, run.Id);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("not found", body);
        Assert.Null((await DetailAsync(factory, run.Id)).Run.PullRequestId);
    }

    /// <summary>A run that ended needing clarification, with its stored specification, put in the store directly.</summary>
    internal static async Task<Run> SeedNeedsClarificationAsync(TestFactory factory)
    {
        var run = await factory.SeedRunAsync(RunState.NeedsClarification, "text", "Add a logout button", PbiSnapshot.Create("body"),
            "cfactory", @"C:\repos\cfactory", failureReason: "Needs clarification: 1 blocking gap.");
        await factory.Store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)],
            [new Gap(GapSeverity.Blocking, "AC1", "Which button?", null)], []));
        return run;
    }

    [Fact]
    public async Task Proceed_answers_201_404_and_409_with_the_reason()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var original = await SeedNeedsClarificationAsync(factory);

        var created = await factory.Http.PostAsync($"/api/runs/{original.Id}/proceed", null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var dto = (await created.Content.ReadFromJsonAsync<RunDto>())!;
        Assert.NotEqual(original.Id, dto.Id);
        Assert.Equal($"/api/runs/{dto.Id}", created.Headers.Location!.OriginalString);
        Assert.Equal("cfactory", (await DetailAsync(factory, dto.Id)).Run.Repo);
        Assert.Equal(original.Id, (await factory.Store.GetRunAsync(dto.Id))!.ProceedsFrom);

        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.PostAsync("/api/runs/999/proceed", null)).StatusCode);

        var done = await WaitForStateAsync(factory, dto.Id, "Succeeded");
        var conflict = await factory.Http.PostAsync($"/api/runs/{done.Id}/proceed", null);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains($"Run #{done.Id} is Succeeded. Only a run that needs clarification can be proceeded.",
            await conflict.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Run_details_carry_the_specification_and_the_run_it_proceeds_from()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var run = await factory.Store.AddRunAsync("pbi:42", "T", PbiSnapshot.Create("body"), "cfactory", @"C:\repos\cfactory", proceedsFrom: 5);
        await factory.Store.AddSpecificationAsync(run.Id, new Specification(11, SpecificationOutcome.NeedsClarification, "Summary.",
            [new Criterion("AC1", "Logout works.", "orig", CriterionCheck.Test, "A unit test.")],
            [new Gap(GapSeverity.Blocking, "AC1", "Which button?", "The top one.", true)],
            [new ExpectedArea("src/Login.cs", "Holds it.")]));
        var plain = await factory.Store.AddRunAsync("text", "P", PbiSnapshot.Create("b"));

        var detail = await DetailAsync(factory, run.Id);

        Assert.Equal(5, detail.Run.ProceedsFrom);
        var spec = detail.Specification!;
        Assert.Equal((11L, "needs-clarification", "Summary.", true), (spec.ExecutionId, spec.Outcome, spec.Summary, spec.HasProposal));
        Assert.NotEqual(default, spec.At);
        Assert.Equal(new CriterionDto("AC1", "Logout works.", "orig", "test", "A unit test."), Assert.Single(spec.Criteria));
        Assert.Equal(new GapDto("blocking", "AC1", "Which button?", "The top one.", true), Assert.Single(spec.Gaps));
        Assert.Equal(new AreaDto("src/Login.cs", "Holds it."), Assert.Single(spec.Areas));

        var none = await DetailAsync(factory, plain.Id);
        Assert.Null(none.Specification);
        Assert.Null(none.Run.ProceedsFrom);
    }

    [Fact]
    public async Task Run_details_carry_an_evidence_object_with_these_json_names()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var run = await factory.Store.AddRunAsync("pbi:43", "T", PbiSnapshot.Create("body"), "cfactory", @"C:\repos\cfactory");
        await factory.Store.AddSpecificationAsync(run.Id, new Specification(11, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Test, null)], [], []));
        await factory.Store.AddReviewAsync(run.Id, new Review(1, 5, true, "ok", [], [],
            Criteria: [new CriterionResult("AC1", true, "fine", [new CriterionEvidence("t.cs", 7, "Logout_works")])]));
        await factory.Store.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("test", true, 0, TimeSpan.FromSeconds(2))]);

        var json = await factory.Http.GetStringAsync($"/api/runs/{run.Id}");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var evidence = doc.RootElement.GetProperty("evidence");
        var row = evidence.GetProperty("criteria")[0];
        Assert.Equal("met", row.GetProperty("status").GetString());
        Assert.Equal("test", row.GetProperty("check").GetString());
        Assert.Equal("t.cs", row.GetProperty("evidence")[0].GetProperty("file").GetString());
        Assert.Equal(7, row.GetProperty("evidence")[0].GetProperty("line").GetInt32());
        var verify = evidence.GetProperty("verify")[0];
        Assert.Equal("test", verify.GetProperty("name").GetString());
        Assert.True(verify.GetProperty("passed").GetBoolean());
        Assert.Equal(0, verify.GetProperty("exitCode").GetInt32());
        Assert.Equal(2000, verify.GetProperty("durationMs").GetInt64());
    }

    [Fact]
    public async Task Has_proposal_is_false_when_the_specification_gives_none()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var run = await SeedNeedsClarificationAsync(factory);

        Assert.False((await DetailAsync(factory, run.Id)).Specification!.HasProposal);
    }

    [Fact]
    public async Task A_review_finding_carries_its_criterion()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await factory.Store.AddReviewAsync(run.Id, new Review(1, 7, false, "bad", [],
            [new ReviewFinding(RuleSeverity.Must, null, "x.cs", 3, "p", "f", "AC2")]));

        var finding = Assert.Single(Assert.Single((await DetailAsync(factory, run.Id)).Reviews!).Findings);

        Assert.Equal("AC2", finding.Criterion);
    }

    [Fact]
    public async Task Proposal_answers_200_404_and_409_with_the_reason()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var run = await factory.Store.AddRunAsync("pbi:1234", "T", PbiSnapshot.Create("The PBI text."), "cfactory", @"C:\repos\cfactory");
        await factory.Store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)],
            [new Gap(GapSeverity.Note, null, "A note.", null)], []));

        var ok = await factory.Http.GetAsync($"/api/runs/{run.Id}/proposal");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var proposal = (await ok.Content.ReadFromJsonAsync<ProposalDto>())!;
        Assert.Equal((1234, "The PBI text."), (proposal.PbiId, proposal.SnapshotText));
        Assert.Equal(["Logout works."], proposal.Criteria);
        Assert.Empty(proposal.BlockingGaps);
        Assert.True((await DetailAsync(factory, run.Id)).Specification!.HasProposal);

        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.GetAsync("/api/runs/999/proposal")).StatusCode);

        var text = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var conflict = await factory.Http.GetAsync($"/api/runs/{text.Id}/proposal");
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains($"Run #{text.Id} is not a PBI run, so there is no PBI to update.", await conflict.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Request_with_Origin_is_forbidden_and_factory_stays_up()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/shutdown");
        request.Headers.Add("Origin", "http://evil.example");
        var response = await factory.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var health = await factory.Http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task Request_with_foreign_Host_is_forbidden()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/runs");
        request.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await factory.Http.SendAsync(request)).StatusCode);

        var wrongPort = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        wrongPort.Headers.Host = "127.0.0.1:1";
        Assert.Equal(HttpStatusCode.Forbidden, (await factory.Http.SendAsync(wrongPort)).StatusCode);
    }

    [Fact]
    public async Task Localhost_Host_header_is_allowed()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Host = $"localhost:{factory.Config.ApiPort}";
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Health_ok()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"status\":\"ok\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Submit_returns_201_and_run_becomes_succeeded()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        Assert.Equal("Add a logout button", created.Title);
        Assert.Equal("text", created.Source);

        var run = await WaitForStateAsync(factory, created.Id, "Succeeded");
        Assert.Equal("Succeeded", run.State);
        Assert.Equal("haiku", run.Model);
        Assert.Equal(11, run.InputTokens);
        Assert.Equal(22, run.OutputTokens);

        var list = await factory.Http.GetFromJsonAsync<List<RunDto>>("/api/runs");
        Assert.Equal([created.Id], list!.Select(r => r.Id));
    }

    [Theory]
    [InlineData("", "text")]
    [InlineData("  ", "text")]
    [InlineData("title", "")]
    public async Task Submit_empty_title_or_text_400(string title, string text)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", title, text));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_unknown_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.GetAsync("/api/runs/999");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Detail_includes_snapshot_text_executions_and_output()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var detail = (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{created.Id}"))!;
        Assert.Equal(Valid.SnapshotText, detail.SnapshotText);
        Assert.Equal(created.SnapshotSha256, detail.Run.SnapshotSha256);
        var execution = Assert.Single(detail.Executions);
        Assert.Equal("summarise", execution.Stage);
        Assert.Equal("Succeeded", execution.State);
        Assert.Equal(2, detail.Output.Count);
        Assert.All(detail.Output, o => Assert.Equal(execution.Id, o.ExecutionId));
        Assert.Equal("system", detail.Output[0].Kind);
        Assert.Equal("summarise", detail.Output[0].Text);
        Assert.Equal("text", detail.Output[1].Kind);
        Assert.Equal("Summary: logout button", detail.Output[1].Text);
    }

    [Fact]
    public async Task Stop_running_returns_200_and_state_stopped()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        var created = await SubmitAsync(factory);
        await runner.Started;

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/stop", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var run = await WaitForStateAsync(factory, created.Id, "Stopped");
        Assert.Equal("Stopped", run.State);
    }

    [Fact]
    public async Task Stop_finished_409()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        await WaitForStateAsync(factory, created.Id, "Succeeded");

        var response = await factory.Http.PostAsync($"/api/runs/{created.Id}/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Stop_unknown_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.PostAsync("/api/runs/999/stop", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Stop_ReviewFailed_run_returns_200_and_state_stopped()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var run = await factory.SeedRunAsync(RunState.ReviewFailed, "text", "title", PbiSnapshot.Create("text"),
            failureReason: "review panel round 1: acceptance failed");

        var response = await factory.Http.PostAsync($"/api/runs/{run.Id}/stop", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RunState.Stopped, (await factory.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Fix_and_accept_on_a_run_that_is_not_ReviewFailed_give_409_with_the_refusal_message()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var run = await factory.SeedRunAsync(RunState.Failed, "text", "title", PbiSnapshot.Create("text"), failureReason: "boom");

        var fix = await factory.Http.PostAsJsonAsync($"/api/runs/{run.Id}/fix", new FixRequest([], null, true));
        Assert.Equal(HttpStatusCode.Conflict, fix.StatusCode);
        Assert.Contains($"Run #{run.Id} is Failed. Only a run whose review failed can be sent back.", await fix.Content.ReadAsStringAsync());

        var accept = await factory.Http.PostAsJsonAsync($"/api/runs/{run.Id}/accept", new AcceptRequest("ok"));
        Assert.Equal(HttpStatusCode.Conflict, accept.StatusCode);
        Assert.Contains($"Run #{run.Id} is Failed. Only a run whose review failed can be accepted.", await accept.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Fix_and_accept_on_an_unknown_run_give_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var fix = await factory.Http.PostAsJsonAsync("/api/runs/999/fix", new FixRequest([], null, true));
        Assert.Equal(HttpStatusCode.NotFound, fix.StatusCode);
        var accept = await factory.Http.PostAsJsonAsync("/api/runs/999/accept", new AcceptRequest());
        Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);
    }

    [Fact]
    public async Task Retry_queues_a_failed_repository_run_with_and_without_a_note()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos);
        var first = await SeedFailedRepoRunAsync(factory);
        var withNote = await factory.Http.PostAsJsonAsync($"/api/runs/{first.Id}/retry", new RetryRequest("try again"));
        Assert.Equal(HttpStatusCode.OK, withNote.StatusCode);
        Assert.Equal(first.Id, (await withNote.Content.ReadFromJsonAsync<RunDto>())!.Id);
        Assert.NotEqual(RunState.Failed, (await factory.Store.GetRunAsync(first.Id))!.State);
        var executions = await factory.Store.ListExecutionsAsync(first.Id);
        var retry = Assert.Single(executions, e => e.Stage == "retry" && e.Role == "factory");
        var lines = await factory.Store.ListOutputAsync(retry.Id);
        Assert.Contains(lines, l => l.Text == "retry: from the start. Note: try again");

        var second = await SeedFailedRepoRunAsync(factory);
        var without = await factory.Http.PostAsync($"/api/runs/{second.Id}/retry", null);
        Assert.Equal(HttpStatusCode.OK, without.StatusCode);
        Assert.NotEqual(RunState.Failed, (await factory.Store.GetRunAsync(second.Id))!.State);
    }

    [Fact]
    public async Task Retry_gives_404_for_an_unknown_run_and_409_for_a_run_that_cannot_be_retried()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var unknown = await factory.Http.PostAsJsonAsync("/api/runs/999/retry", new RetryRequest());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var done = await SeedSucceededRepoRunAsync(factory);
        var refused = await factory.Http.PostAsJsonAsync($"/api/runs/{done.Id}/retry", new RetryRequest());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains($"Run #{done.Id} is Succeeded. Only a failed or stopped run can be retried.", await refused.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("clean")]
    [InlineData(null)]
    public async Task Retry_forwards_explicit_mode_and_source_and_maps_candidate_and_refusal(string? mode)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var (run, source) = await SeedRecoveryTaskAsync(factory);
        var detail = await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{run.Id}");
        Assert.Equal(new RecoveryCandidateDto(source, true), detail!.Recovery);
        var response = await factory.Http.PostAsJsonAsync($"/api/runs/{run.Id}/retry", new RetryRequest("recovery note", mode, source));
        if (mode == "resume")
        {
            // This test provider deliberately lacks checkpoints. If mode/source were dropped,
            // the old retry path would reset and succeed instead of returning this refusal.
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("does not support validated checkpoints", await response.Content.ReadAsStringAsync());
            Assert.DoesNotContain("reset", factory.Workspaces.Calls);
            Assert.Equal(RunState.Failed, (await factory.Store.GetRunAsync(run.Id))!.State);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(RunState.Queued, (await factory.Store.GetRunAsync(run.Id))!.State);
            Assert.Contains("recovery note", (await factory.Store.ListTasksAsync(run.Id)).Last().Description);
            Assert.Equal(["retry"], await InterventionKindsAsync(factory, run.Id));
            Assert.Contains("reset", factory.Workspaces.Calls);
        }
    }

    [Fact]
    public async Task Handoff_checkpoint_publishes_candidate_and_requires_explicit_handoff_or_clean()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var (run, source) = await SeedRecoveryTaskAsync(factory, TaskCheckpoint.HandoffKind);
        var detail = await DetailAsync(factory, run.Id);
        Assert.Equal(new RecoveryCandidateDto(source, false, new("tree", "content")), detail.Recovery);

        var url = $"/api/runs/{run.Id}/retry";
        async Task RefusedAsync(RetryRequest request, string reason)
        {
            var refused = await factory.Http.PostAsJsonAsync(url, request);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains(reason, await refused.Content.ReadAsStringAsync());
        }

        await RefusedAsync(new(), "handoff");
        await RefusedAsync(new(Source: source), "handoff");
        await RefusedAsync(new(Mode: "resume", Source: source), "handoff");
        await RefusedAsync(new(Mode: "handoff"), "execution ID");
        await RefusedAsync(new(Mode: "handoff", Source: source, Model: "strong"), "model override");
        // The fake workspace cannot validate the candidate. A handoff request must never fall back to reset.
        await RefusedAsync(new(Mode: "handoff", Source: source), "does not support validated checkpoints");
        Assert.DoesNotContain("reset", factory.Workspaces.Calls);
        Assert.Empty(await InterventionKindsAsync(factory, run.Id));

        var clean = await factory.Http.PostAsJsonAsync(url, new RetryRequest(Mode: "clean", Source: source));
        Assert.Equal(HttpStatusCode.OK, clean.StatusCode);
        Assert.Contains("reset", factory.Workspaces.Calls);
        Assert.Equal(["retry"], await InterventionKindsAsync(factory, run.Id));
    }

    internal static async Task<(Run Run, RecoverySourceDto Source)> SeedRecoveryTaskAsync(TestFactory factory,
        string failureKind = "provider-interruption")
    {
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "cfactory", repoPath: @"C:\repos\cfactory",
            branch: "cfactory/recovery", worktreePath: Path.Combine(factory.Directory, "retained"), failureReason: "interrupted");
        var task = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 1, [new("failed", "work", [], [])]));
        await factory.Store.SetTaskStateAsync(run.Id, task.Number, TaskState.Failed);
        var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", task: task.Number);
        await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, "interrupted");
        await ((ITaskRecoveryStore)factory.Store).SaveTaskCheckpointAsync(new(run.Id, 1, task.Number, execution.Id,
            new(run.RepoPath!, run.WorktreePath!, "gitdir", run.Branch!, "head", "tree", "content"), failureKind, "interrupted"));
        return (run, new(1, task.Number, execution.Id));
    }

    internal static async Task<Run> SeedFailedRepoRunAsync(TestFactory factory)
    {
        return await factory.SeedRunAsync(RunState.Failed, "text", "Failed", PbiSnapshot.Create("body"), "cfactory",
            @"C:\repos\cfactory", failureReason: "boom");
    }

    internal static async Task<IReadOnlyList<string>> InterventionKindsAsync(TestFactory factory, long id) =>
        [.. (await factory.Store.ListInterventionsAsync(id)).Select(i => i.Kind)];

    internal static async Task<Run> SeedPausedTextRunAsync(TestFactory factory)
    {
        return await factory.SeedRunAsync(RunState.Paused, "text", "Paused", PbiSnapshot.Create("body"),
            resumeAt: DateTimeOffset.UtcNow.AddHours(1));
    }

    internal static async Task<Run> SeedReviewFailedTextRunAsync(TestFactory factory)
    {
        return await factory.SeedRunAsync(RunState.ReviewFailed, "text", "Review failed", PbiSnapshot.Create("body"),
            failureReason: "review panel round 1: acceptance failed");
    }

    /// <summary>A repository run in ReviewFailed with one blocking finding, so that a fix can be sent back.</summary>
    internal static async Task<Run> SeedReviewFailedForFixAsync(TestFactory factory)
    {
        var run = await factory.SeedRunAsync(RunState.ReviewFailed, "text", "Review failed", PbiSnapshot.Create("body"), "cfactory",
            Repos["cfactory"].Path, failureReason: "review panel round 1: acceptance failed");
        var execution = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "sonnet", 1, null);
        await factory.Store.AddReviewAsync(run.Id, new Review(1, execution.Id, false, "bad", [],
            [new ReviewFinding(RuleSeverity.Must, "a", "x.cs", 3, "p", "f")])
        { Reviewer = "correctness", Round = 1, Status = ReviewStatus.Fail });
        return run;
    }

    [Fact]
    public async Task Each_action_through_the_api_records_exactly_one_intervention_and_proceed_records_both_runs()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos);

        var running = await SubmitAsync(factory);
        var stop = await factory.Http.PostAsync($"/api/runs/{running.Id}/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.Equal(["stop"], await InterventionKindsAsync(factory, running.Id));

        var paused = await SeedPausedTextRunAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.PostAsync($"/api/runs/{paused.Id}/resume", null)).StatusCode);
        Assert.Equal(["resume"], await InterventionKindsAsync(factory, paused.Id));

        var failed = await SeedFailedRepoRunAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.PostAsJsonAsync($"/api/runs/{failed.Id}/retry", new RetryRequest("again"))).StatusCode);
        Assert.Equal(["retry"], await InterventionKindsAsync(factory, failed.Id));
        Assert.Equal("again", Assert.Single(await factory.Store.ListInterventionsAsync(failed.Id)).Note);

        var toAccept = await SeedReviewFailedTextRunAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.PostAsJsonAsync($"/api/runs/{toAccept.Id}/accept", new AcceptRequest("ok"))).StatusCode);
        Assert.Equal(["accept"], await InterventionKindsAsync(factory, toAccept.Id));

        var toFix = await SeedReviewFailedForFixAsync(factory);
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.PostAsJsonAsync($"/api/runs/{toFix.Id}/fix", new FixRequest([], null, true))).StatusCode);
        Assert.Equal(["fix"], await InterventionKindsAsync(factory, toFix.Id));

        var original = await SeedNeedsClarificationAsync(factory);
        var proceeded = await factory.Http.PostAsync($"/api/runs/{original.Id}/proceed", null);
        Assert.Equal(HttpStatusCode.Created, proceeded.StatusCode);
        var created = (await proceeded.Content.ReadFromJsonAsync<RunDto>())!;
        Assert.Equal(["proceed"], await InterventionKindsAsync(factory, created.Id));
        Assert.Equal(["proceed"], await InterventionKindsAsync(factory, original.Id));
    }

    [Fact]
    public async Task Refused_and_not_found_actions_through_the_api_record_no_intervention()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var done = await SeedSucceededRepoRunAsync(factory);

        Assert.Equal(HttpStatusCode.Conflict, (await factory.Http.PostAsJsonAsync($"/api/runs/{done.Id}/retry", new RetryRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await factory.Http.PostAsync($"/api/runs/{done.Id}/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await factory.Http.PostAsync($"/api/runs/{done.Id}/resume", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await factory.Http.PostAsync($"/api/runs/{done.Id}/proceed", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await factory.Http.PostAsJsonAsync($"/api/runs/{done.Id}/fix", new FixRequest([], null, true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await factory.Http.PostAsJsonAsync($"/api/runs/{done.Id}/accept", new AcceptRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.PostAsync("/api/runs/999/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.PostAsync("/api/runs/999/resume", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.PostAsync("/api/runs/999/proceed", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Http.PostAsJsonAsync("/api/runs/999/retry", new RetryRequest())).StatusCode);

        Assert.Empty(await factory.Store.ListInterventionsAsync(done.Id));
        Assert.Empty(await factory.Store.ListInterventionsAsync(999));
    }

    [Fact]
    public async Task Clean_and_pull_request_through_the_api_record_no_intervention()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, commands: new ScriptedAz(commands, AzJson));
        var run = await SeedSucceededRepoRunAsync(factory);

        Assert.Equal(HttpStatusCode.OK, (await PostPrAsync(factory, run.Id)).Status);
        Assert.Equal(HttpStatusCode.OK, (await factory.Http.PostAsync($"/api/runs/{run.Id}/clean", null)).StatusCode);

        Assert.Empty(await factory.Store.ListInterventionsAsync(run.Id));
    }

    [Fact]
    public async Task Shutdown_records_no_intervention_for_the_runs_it_stops()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        var created = await SubmitAsync(factory);
        await runner.Started;

        var stopped = new TaskCompletionSource();
        factory.App.Lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
        Assert.Equal(HttpStatusCode.Accepted, (await factory.Http.PostAsync("/api/shutdown", null)).StatusCode);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await factory.App.StopAsync();

        await using var store = new CFactory.Storage.SqliteRunStore(Path.Combine(factory.Directory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        Assert.Equal(RunState.Stopped, (await store.GetRunAsync(created.Id))!.State);
        Assert.Empty(await store.ListInterventionsAsync(created.Id));
    }

    [Fact]
    public async Task Shutdown_returns_202_stops_running_agents_and_exits()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        var created = await SubmitAsync(factory);
        await runner.Started;

        var stopped = new TaskCompletionSource();
        factory.App.Lifetime.ApplicationStopping.Register(() => stopped.TrySetResult());
        var response = await factory.Http.PostAsync("/api/shutdown", null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        // StartAsync-hosted apps only signal the stop; a real `start` waits on it and stops the host.
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await factory.App.StopAsync();

        // The factory is down; read the stored state straight from the database.
        await using var store = new CFactory.Storage.SqliteRunStore(Path.Combine(factory.Directory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        Assert.Equal(CFactory.Core.RunState.Stopped, (await store.GetRunAsync(created.Id))!.State);
    }

    [Fact]
    public async Task Listens_on_loopback_only()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        Assert.Equal([$"http://127.0.0.1:{factory.Config.ApiPort}"], factory.App.Urls);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public async Task No_route_modifies_snapshot(string method)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var created = await SubmitAsync(factory);
        var request = new HttpRequestMessage(new HttpMethod(method), $"/api/runs/{created.Id}")
        {
            Content = JsonContent.Create(new SubmitRequest("text", "x", "changed")),
        };
        var response = await factory.Http.SendAsync(request);
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, response.StatusCode.ToString());

        var detail = (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{created.Id}"))!;
        Assert.Equal(Valid.SnapshotText, detail.SnapshotText);
    }
}
