using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public class DtoMapperTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Run NewRun() =>
        new(7, "text", "title", PbiSnapshot.Create("text"), RunState.Running, null, T0, T0, null);

    private static AgentExecution Exec(long id, ExecutionState state) =>
        new(id, 7, "implement", "implement", "sonnet", state, T0, state == ExecutionState.Running ? null : T0, 0, 0, null);

    [Fact]
    public void The_run_carries_how_many_executions_it_has_and_how_many_ended()
    {
        var mapper = new DtoMapper();

        var none = mapper.ToDto(NewRun(), []);
        var started = mapper.ToDto(NewRun(), [Exec(1, ExecutionState.Succeeded), Exec(2, ExecutionState.Failed), Exec(3, ExecutionState.Running)]);

        Assert.Equal((0, 0), (none.ExecutionCount, none.FinishedExecutionCount));
        Assert.Equal((3, 2), (started.ExecutionCount, started.FinishedExecutionCount));
    }

    private static PlanTask Task(int number, TaskState state) => new(number, 1, $"t{number}", "d", ["c"], [], state);

    [Fact]
    public void Already_satisfied_task_exposes_structured_evidence_not_raw_storage_marker()
    {
        var evidence = new SatisfactionEvidence("AC1", "src/a.cs", 3, "behavior", "test", "tests/a.cs", 7, "suite");
        var task = Task(1, TaskState.Done) with { Explanation = SatisfactionRecord.Encode(new SatisfactionRecord(12, "abc", [evidence], [evidence])) };
        var dto = new DtoMapper().ToDto(task, []);
        Assert.Null(dto.Explanation);
        Assert.Equal("abc", dto.AlreadySatisfied!.Candidate);
        Assert.Equal("tests/a.cs", Assert.Single(dto.AlreadySatisfied.IndependentEvidence).VerificationFile);
    }

    [Fact]
    public void The_run_carries_the_size_of_its_current_plan_and_the_done_count()
    {
        var tasks = new[]
        {
            Task(1, TaskState.Done), Task(2, TaskState.Failed), Task(3, TaskState.Replaced),
            Task(4, TaskState.Pending), Task(5, TaskState.Pending),
        };

        var dto = new DtoMapper().ToDto(NewRun(), [], tasks);

        Assert.Equal(TaskPlan.Current(tasks).Count, dto.TaskCount);
        Assert.Equal(3, dto.TaskCount);
        Assert.Equal(1, dto.TasksDone);
    }

    [Fact]
    public void HasWorktree_follows_the_worktree_path()
    {
        var mapper = new DtoMapper();

        Assert.True(mapper.ToDto(NewRun() with { WorktreePath = @"C:\wt\7" }, []).HasWorktree);
        Assert.False(mapper.ToDto(NewRun(), []).HasWorktree);
        Assert.False(mapper.ToDto(NewRun() with { WorktreePath = "" }, []).HasWorktree);
    }

    [Fact]
    public void The_pull_request_id_and_url_are_mapped()
    {
        var mapper = new DtoMapper();
        var with = mapper.ToDto(NewRun() with { PullRequestId = 5, PullRequestUrl = "https://x/pullrequest/5" }, []);
        var without = mapper.ToDto(NewRun(), []);

        Assert.Equal(5, with.PullRequestId);
        Assert.Equal("https://x/pullrequest/5", with.PullRequestUrl);
        Assert.Null(without.PullRequestId);
        Assert.Null(without.PullRequestUrl);
    }

    [Fact]
    public void The_resume_time_is_mapped()
    {
        var mapper = new DtoMapper();
        var paused = mapper.ToDto(NewRun() with { State = RunState.Paused, ResumeAt = T0.AddHours(1) }, []);

        Assert.Equal("Paused", paused.State);
        Assert.Equal(T0.AddHours(1), paused.ResumeAt);
        Assert.Null(mapper.ToDto(NewRun(), []).ResumeAt);
    }

    [Fact]
    public void A_run_without_tasks_has_zero_counts()
    {
        var dto = new DtoMapper().ToDto(NewRun(), []);

        Assert.Equal((0, 0), (dto.TaskCount, dto.TasksDone));
    }

    [Fact]
    public async Task A_final_review_carries_its_criterion_results_and_no_task()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));
        await store.AddReviewAsync(run.Id, new Review(1, 5, false, "no", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.txt", 2, "p", "f")],
            Criteria: [new CriterionResult("AC1", true, "ok"), new CriterionResult("AC2", false, "missing")]));

        var detail = await new DtoMapper().BuildDetailAsync(store, run.Id);

        var review = Assert.Single(detail!.Reviews!);
        Assert.Null(review.Task);
        Assert.Equal("rejected", review.Outcome);
        Assert.Equal([("AC1", true, "ok"), ("AC2", false, "missing")], review.Criteria.Select(c => (c.Id, c.Met, c.Reason)));
        Assert.Single(review.Findings);
    }

    private static async Task<(InMemoryRunStore Store, Run Run)> SeedSpecAsync()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));
        await store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "One", null, CriterionCheck.Test, null),
             new Criterion("AC2", "Two", null, CriterionCheck.Review, null),
             new Criterion("AC3", "Three", null, CriterionCheck.Manual, null)], [], []));
        return (store, run);
    }

    [Fact]
    public async Task Evidence_has_one_row_per_criterion_with_status_from_the_final_review()
    {
        var (store, run) = await SeedSpecAsync();
        await store.AddReviewAsync(run.Id, new Review(1, 5, false, "no", [], [],
            Criteria: [new CriterionResult("AC1", true, "ok", [new CriterionEvidence("a.cs", 3, "T1")]),
                       new CriterionResult("AC2", false, "missing")]));
        await store.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("build", false, 1, TimeSpan.FromMilliseconds(1500)),
            new VerifyResult("test", false, null, TimeSpan.FromSeconds(3))]);

        var evidence = (await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence!;

        Assert.Equal([("AC1", "One", "test", "met", "ok"), ("AC2", "Two", "review", "not met", "missing"),
            ("AC3", "Three", "manual", "manual", "")],
            evidence.Criteria.Select(c => (c.Id, c.Text, c.Check, c.Status, c.Reason)));
        Assert.Equal(new EvidenceEntryDto("a.cs", 3, "T1"), Assert.Single(evidence.Criteria[0].Evidence));
        Assert.Empty(evidence.Criteria[1].Evidence);
        Assert.Equal([new VerifyResultDto("build", false, 1, 1500), new VerifyResultDto("test", false, null, 3000)], evidence.Verify);
    }

    [Fact]
    public async Task Evidence_is_not_judged_without_a_final_review_and_ignores_task_reviews()
    {
        var (store, run) = await SeedSpecAsync();
        await store.AddReviewAsync(run.Id, new Review(1, 5, true, "ok", [], [], Task: 1));

        var evidence = (await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence!;

        Assert.Equal(["not judged", "not judged", "manual"], evidence.Criteria.Select(c => c.Status));
        Assert.Empty(evidence.Verify);
    }

    [Fact]
    public async Task Evidence_is_null_for_a_run_without_a_specification()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));

        Assert.Null((await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence);
    }

    [Fact]
    public void Task_attempts_are_the_highest_implement_attempt_of_the_task()
    {
        var mapper = new DtoMapper();
        AgentExecution Make(long id, string stage, int attempt, int? task) =>
            new(id, 7, stage, stage, "sonnet", ExecutionState.Succeeded, T0, T0, 0, 0, null, attempt, task);
        var executions = new[]
        {
            Make(1, "implement", 1, 1), Make(2, "implement", 3, 1), Make(3, "implement", 2, 1),
            Make(4, "review", 5, 1), Make(5, "implement", 4, 3),
        };

        var first = mapper.ToDto(Task(1, TaskState.Done), executions);
        var second = mapper.ToDto(Task(2, TaskState.Pending), executions);

        Assert.Equal(3, first.Attempts);
        Assert.Equal("Done", first.State);
        Assert.Equal(0, second.Attempts);
        Assert.Equal("Pending", second.State);
    }
}
