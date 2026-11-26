# Review Panel Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the single final reviewer with a review panel. The panel has several focused reviewers, each in
a fresh session with its own model and a pass/fail result. When the panel fails, the run waits in `ReviewFailed`
until the developer sends findings back for a fix round or accepts. Every round goes into the evidence report.

**Architecture:**
- Each reviewer is an `IJudgedAgentStep` (`ReviewerStep`) with its own model.
- A new `ReviewPanelStep` runs the reviewers of one round in parallel through `StepRunner.RunJudgedStepAsync`.
- The panel reads the round's outcome from the stored reviews and ends the run in `ReviewFailed` when any reviewer
  failed.
- Send back appends a Pending fix task and queues the run. The pipeline then re-enters: `InvestigateStep` skips, the
  worktree is reused, and the task loop picks only the fix task.

**Tech Stack:** .NET / C#, xUnit, SQLite (Microsoft.Data.Sqlite), Blazor Server + SignalR, System.CommandLine.

**Spec:** `docs/superpowers/specs/2026-11-26-review-panel-design.md`

## Global Constraints

- Reviewer names: unique ignoring case, matching `^[a-z0-9-]+$`.
- Built-in reviewers: `acceptance`, `code-quality`, `test-coverage`, `edge-cases`, `ui`.
- `mode`: only `manual` is accepted. Any other value is a config error.
- `maxReviewRounds`: default 3, at least 1.
- No `reviewers` list in `config.json` gives exactly one reviewer: `acceptance`.
- `RepoConfig.Review = false` turns off both the per-task `ReviewCheck` and the panel.
- Reviewer model: `reviewer.Model ?? config.ModelFor("review")`.
- Tool profile for every reviewer: `ToolProfile.WorktreeRead`.
- The factory decides pass/fail; the agent's own `"approved"` is ignored. Pass = no `Must` finding (and, for `acceptance`, every non-dismissed criterion met).
- Item references:
  - a finding: `<reviewId>:<index>`;
  - an unmet criterion: `<reviewId>:criterion:<criterionId>`;
  - an errored reviewer: `<reviewId>:error`.
- `ReviewFailed`:
  - does not set `finished_at`;
  - does not count against `maxActiveRuns`;
  - does not block queued runs;
  - is listed with the active runs;
  - survives a restart.
- Send back moves the run to `Queued`, never straight to `Running`.
- PR description stays ≤ 4000 characters (`PullRequestDescription.MaxLength`).
- Execution stage per reviewer per round: `review:<name>#<round>`.
  - Deviation from the spec's `review:<name>`: `StepRunner.FirstAttemptAsync` counts attempts per stage, so the round must be in the stage name.

## Review Focus

- A run whose spec has **no criteria**: `acceptance` is skipped and counts as a pass. A panel with no other
  reviewer configured therefore succeeds without executions. Test in Task 5.
- **All reviewers disabled for a repo** (`reviewers: []`): the panel is a no-op and the run succeeds. Test in
  Task 5.
- **Factory restart while ReviewFailed**: `FailInterruptedRunsAsync` must leave it alone. After the restart, send
  back still works because the context is rebuilt from the store. Test in Task 6.
- **Send back on a run whose repo was removed from config**: refused with a clear message, the same way
  `ProceedAsync` refuses. Test in Task 6.
- **A reference to another run's review id**, or a malformed reference: refused, and nothing is stored. Test in
  Task 6.

---

### Task 1: Reviewer configuration

**Files:**
- Create: `src/CFactory.Core/Review/ReviewerConfig.cs`
- Modify: `src/CFactory.Core/FactoryConfig.cs`
- Modify: `src/CFactory.Host/ConfigLoader.cs`
- Test: `tests/CFactory.Core.Tests/FactoryConfigTests.cs`
- Test: `tests/CFactory.Host.Tests/ConfigLoaderTests.cs` (existing file; create it if absent)

**Interfaces:**
- Produces:
  - `public sealed record ReviewerConfig { string Name; string? Model; string? PromptFile; bool Enabled = true; string Mode = "manual"; }`
  - `public static class Reviewers`, with:
    - `const string Acceptance = "acceptance"`;
    - `static readonly IReadOnlyList<string> BuiltIn`;
    - `static bool IsBuiltIn(string name)`.
  - `FactoryConfig` gains:
    - `List<ReviewerConfig>? Reviewers`;
    - `int MaxReviewRounds = 3`, and `[JsonIgnore] int EffectiveMaxReviewRounds => Math.Max(1, MaxReviewRounds)`;
    - `string? ReviewersPath`;
    - `string ResolveReviewersPath(string stateDirectory)`: `ReviewersPath` when non-empty, else `<state>\reviewers`;
    - `IReadOnlyList<ReviewerConfig> ReviewersFor(RepoConfig repo)`: the reviewers the repo runs, in config order. It returns `[]` when `repo.Review` is false.
    - `string ModelFor(ReviewerConfig reviewer)`.
  - `RepoConfig` gains `List<string>? Reviewers`.

- [ ] **Step 1: Write failing tests** in `FactoryConfigTests`:
  - `No_reviewers_list_gives_only_acceptance`: `new FactoryConfig().ReviewersFor(new RepoConfig())` gives one entry, with `Name == "acceptance"`, `Model == null` and `Enabled == true`.
  - `Repo_reviewers_list_selects_by_name_ignoring_case`: global list `[acceptance, code-quality, edge-cases]`, repo `["Edge-Cases"]` gives `[edge-cases]`.
  - `Disabled_reviewer_stays_off_even_when_named_by_repo`.
  - `Review_off_gives_no_reviewers`.
  - `ModelFor_reviewer_falls_back_to_review_role`: `Models["review"]="opus"`, reviewer without a model gives `"opus"`.
  - `ResolveReviewersPath_defaults_next_to_state`.
  - `MaxReviewRounds_defaults_to_3_and_is_at_least_1`.

  In `ConfigLoaderTests`, one test per problem, asserting the `ConfigInvalidException` message contains the quoted text:
  - mode `"auto"`: `reviewers.code-quality.mode must be "manual".`;
  - a duplicate name ignoring case: `reviewers contains "Code-Quality" twice.`;
  - a bad name `"Code Quality"`: `reviewers.Code Quality.name must match [a-z0-9-]+.`;
  - a custom reviewer without `promptFile`: `reviewers.security.promptFile is required for a custom reviewer.`;
  - a repo naming an unknown reviewer: `repos.app.reviewers names unknown reviewer "nope".`;
  - `reviewersPath` relative: `reviewersPath must be an absolute path.`

- [ ] **Step 2: Run** `dotnet test tests/CFactory.Core.Tests --filter FactoryConfigTests` and `dotnet test tests/CFactory.Host.Tests --filter ConfigLoaderTests`. Expected: FAIL (does not compile).
- [ ] **Step 3: Implement** the types above, and `ValidateReviewers(FactoryConfig)` in `ConfigLoader.Validate`, called after the repo loop.
- [ ] **Step 4: Run** the same commands. Expected: PASS.
- [ ] **Step 5: Commit** with message `Add reviewer configuration`.

### Task 2: Model and storage for the panel

**Files:**
- Modify:
  - `src/CFactory.Core/Model.cs`
  - `src/CFactory.Core/RunTransitions.cs`
  - `src/CFactory.Core/Review.cs`
  - `src/CFactory.Core/Tasks.cs`
  - `src/CFactory.Core/Abstractions.cs`
  - `src/CFactory.Storage/Schema.cs`
  - `src/CFactory.Storage/SqliteRunStore.cs`
  - `tests/CFactory.Core.Tests/Fakes.cs` (`InMemoryRunStore`)
- Test:
  - `tests/CFactory.Core.Tests/RunTransitionsTests.cs`
  - `tests/CFactory.Storage.Tests/` (a new file `ReviewPanelStorageTests.cs`)

**Interfaces:**
- Produces:
  - `RunState.ReviewFailed`, appended last in the enum.
  - New transitions:
    - `(Running, ReviewFailed)`;
    - `(ReviewFailed, Queued)`;
    - `(ReviewFailed, Succeeded)`;
    - `(ReviewFailed, Stopped)`.
  - `Review` gains these init properties:
    - `long Id` (set by the store);
    - `string? Reviewer`;
    - `int? Round`;
    - `string? Model`;
    - `ReviewStatus? Status`.
  - `public enum ReviewStatus { Pass, Fail, Error }`.
  - `public enum ReviewAction { SendBack, Accept }`.
  - `public sealed record ReviewDecision(int Round, ReviewAction Action, IReadOnlyList<string> Selected, IReadOnlyList<string> Dismissed, string? Note, DateTimeOffset At = default)`.
  - `TaskDraft` and `PlanTask` gain `int? FixRound = null`. `PlanTask` also gains `string? Explanation = null`.
  - `IRunStore` gains:
    - `Task<long> AddReviewAsync(long runId, Review review)`. This changes the return type from `Task` to `Task<long>`, the new id.
    - `Task AddReviewDecisionAsync(long runId, ReviewDecision decision)`.
    - `Task<IReadOnlyList<ReviewDecision>> ListReviewDecisionsAsync(long runId)`, oldest first.
    - `Task<PlanTask> SetTaskExplanationAsync(long runId, int number, string explanation)`.
  - Schema `UpgradeToV9`:
    - `reviews` gets `reviewer TEXT NULL`, `round INTEGER NULL`, `model TEXT NULL` and `status TEXT NULL`.
    - `tasks` gets `fix_round INTEGER NULL` and `explanation TEXT NULL`.
    - New table `review_decisions(id INTEGER PRIMARY KEY AUTOINCREMENT, run_id INTEGER NOT NULL REFERENCES runs(id), round INTEGER NOT NULL, action TEXT NOT NULL, selected TEXT NOT NULL, dismissed TEXT NOT NULL, note TEXT NULL, created_at TEXT NOT NULL)`, plus an index on `run_id`.
    - Wired as `if (current < 9) ...` in `SqliteRunStore`.
  - `SetRunStateAsync`'s `finished_at` CASE stays as it is. `ReviewFailed` is deliberately not in the list. Accept moves the run to `Succeeded` and stop moves it to `Stopped`, and both of those set `finished_at`.

- [ ] **Step 1: Write failing tests:**
  - `RunTransitionsTests`: the four new transitions are allowed. `(ReviewFailed, Running)` and `(ReviewFailed, Failed)` are not.
  - Storage:
    - `Review_round_trip_keeps_reviewer_round_model_status_and_id`: two adds return increasing ids, and the list returns them.
    - `Old_review_rows_read_back_with_null_reviewer_and_round`.
    - `Decisions_round_trip_oldest_first`.
    - `Fix_round_and_explanation_round_trip_on_tasks`.
    - `ReviewFailed_does_not_set_finished_at_but_accept_does`.
    - `FailInterruptedRunsAsync_leaves_ReviewFailed_runs_alone`.
    - `Migration_from_v8_keeps_existing_reviews`.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Storage.Tests` and `dotnet test tests/CFactory.Core.Tests --filter RunTransitionsTests`. Expected: FAIL.
- [ ] **Step 3: Implement** the model, the migration, the SQLite store and `InMemoryRunStore`. Callers of the old `Task AddReviewAsync` keep compiling by discarding the returned id.
- [ ] **Step 4: Run** `dotnet test` (whole solution). Expected: PASS.
- [ ] **Step 5: Commit** with message `Store reviewer, round, status and review decisions`.

### Task 3: Reviewer prompts and verdicts

**Files:**
- Create:
  - `src/CFactory.Core/Review/ReviewerFocus.cs` (embedded defaults and file loading)
  - `src/CFactory.Core/Review/ReviewerPrompt.cs`
  - `src/CFactory.Core/Review/PanelVerdict.cs`
- Modify: `src/CFactory.Core/Review/FinalReviewVerdict.cs`
- Test:
  - `tests/CFactory.Core.Tests/ReviewerFocusTests.cs`
  - `tests/CFactory.Core.Tests/ReviewerPromptTests.cs`
  - `tests/CFactory.Core.Tests/PanelVerdictTests.cs`
  - `tests/CFactory.Core.Tests/FinalReviewVerdictTests.cs`

**Interfaces:**
- Consumes: `ReviewerConfig`, `Reviewers.BuiltIn` (Task 1); `ReviewDecision`, `Review` (Task 2).
- Produces:
  - `static string ReviewerFocus.Load(ReviewerConfig reviewer, string reviewersPath)`:
    - when `PromptFile` is set, it reads `Path.Combine(reviewersPath, PromptFile)`. A missing file throws `InvalidOperationException("Reviewer '<name>': focus file <path> not found.")`;
    - otherwise it returns the embedded default for a built-in name.
    - Each default states its focus, and what it leaves to the other reviewers.
    - The `ui` default says it judges UI code only (markup, layout, bindings, accessibility, visual states) and does not run the application.
  - `static string ReviewerPrompt.Build(string focus, string frame, ReviewDecision? previous, IReadOnlyList<Review> previousRound)`:
    - `frame` is today's `FinalReviewPrompt.Build(...)` output, which keeps the diff, rules, spec, tasks and verify results.
    - The prompt is the focus under the heading `## Your focus`, then the frame.
    - From round 2 on, it adds `## Previous round`. That section lists the selected items under `Sent back to the implementer:` and the dismissed items under `Dismissed by the developer (do not raise again unless the fix made them worse):`, each resolved to its text.
    - It ends with the output contract: `{"summary": "...", "findings": [...]}` for non-acceptance reviewers. `acceptance` keeps the `FinalReviewPrompt` contract unchanged.
  - `sealed record PanelVerdict(string Summary, IReadOnlyList<ReviewFinding> Findings)`:
    - `bool Passed => Findings.All(f => f.Severity != RuleSeverity.Must)`;
    - `static PanelVerdict? Parse(string? finalText, IReadOnlyList<Rule> given)`. It reuses `FinalJson.LastObject` and `ReviewVerdict.ReadFinding`, and returns null when the JSON is unreadable.
  - `FinalReviewVerdict.Approved` becomes `ApprovedIgnoring(IReadOnlySet<string> dismissedCriteria)`: unmet criteria whose id is in the set (ignoring case) do not count. `Approved` stays, as `ApprovedIgnoring(empty)`.

- [ ] **Step 1: Write failing tests:**
  - `Each_built_in_reviewer_has_a_default_focus`.
  - `Prompt_file_overrides_built_in`.
  - `Missing_prompt_file_throws_naming_reviewer`.
  - `Round_one_prompt_has_focus_then_frame_and_no_previous_round`.
  - `Round_two_prompt_lists_sent_back_and_dismissed_items_by_text`.
  - `PanelVerdict_passes_with_only_should_findings`.
  - `PanelVerdict_fails_on_a_must_finding_even_when_agent_says_approved`.
  - `PanelVerdict_unreadable_returns_null`.
  - `ApprovedIgnoring_skips_dismissed_criteria_case_insensitive`.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Core.Tests --filter "ReviewerFocusTests|ReviewerPromptTests|PanelVerdictTests|FinalReviewVerdictTests"`. Expected: FAIL.
- [ ] **Step 3: Implement.** Write the five default focus texts as short markdown, at most 25 lines each.
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** with message `Add reviewer focus prompts and panel verdict`.

### Task 4: Per-reviewer model in StepRunner, and ReviewerStep

**Files:**
- Modify:
  - `src/CFactory.Core/Steps.cs`: `IJudgedAgentStep` gains `string? Model => null;`
  - `src/CFactory.Core/StepRunner.cs`: `RunJudgedStepAsync` uses `step.Model ?? config.ModelFor(step.Role)`
- Create: `src/CFactory.Core/Steps/ReviewerStep.cs`
- Test: `tests/CFactory.Core.Tests/StepsTests.cs`

**Interfaces:**
- Consumes: Tasks 1 to 3.
- Produces: `internal sealed class ReviewerStep(IRunStore store, ReviewerConfig reviewer, string model, int round, string prompt, IReadOnlyList<Rule> rules, IReadOnlySet<string> dismissedCriteria) : IJudgedAgentStep`.
  - `Name` is `$"review:{reviewer.Name}#{round}"`.
  - `Role` is `"review"`, `Tools` is `WorktreeRead`, and `Model` is `model`.
  - `Unreadable` is `$"reviewer {reviewer.Name} produced no verdict"`.
  - `JudgeAsync` parses with `PanelVerdict`, or with `FinalReviewVerdict` for `acceptance`. A null parse returns null, and the judged path then reruns once.
  - A readable verdict stores a `Review` with these fields:
    - `Reviewer = name`, `Round = round`, `Model = model`, `Task = null`;
    - `Status = Pass` or `Fail`, from the factory's verdict;
    - `Approved = (Status == Pass)`;
    - `Criteria` for `acceptance`.
  - It always returns `StepResult.Ok`, so pass or fail is read from the store.
  - It writes the line `"<stage>: pass|fail (<n> blocking, <m> advisory)"`.

- [ ] **Step 1: Write failing tests:**
  - `Judged_step_uses_its_own_model_over_role_model`: a step with `Model = "opus"` and config `review = sonnet` gives an execution and a request with model `opus`.
  - `ReviewerStep_stores_fail_on_must_finding_and_returns_ok`.
  - `ReviewerStep_acceptance_ignores_dismissed_unmet_criterion`.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Core.Tests --filter StepsTests`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** with message `Add ReviewerStep with its own model`.

### Task 5: ReviewPanelStep in the pipeline

**Files:**
- Create: `src/CFactory.Core/Steps/ReviewPanelStep.cs`
- Modify:
  - `src/CFactory.Core/StepRunner.cs`: a new `ReviewPanelStep panel => await RunPanelAsync(panel, context, ct)` arm
  - `src/CFactory.Core/PipelineSelector.cs`: `ReviewPanelStep` replaces `FinalReviewStep`
  - `src/CFactory.Core/RunScheduler.cs`
- Delete: `src/CFactory.Core/Steps/FinalReviewStep.cs`. Its gathering logic moves into `ReviewPanelStep`.
- Test:
  - `tests/CFactory.Core.Tests/RunSchedulerFinalReviewTests.cs`: rename to `RunSchedulerReviewPanelTests.cs`, and update its stage assertions from `"final-review"` to `"review:acceptance#1"`
  - a new `tests/CFactory.Core.Tests/RunSchedulerReviewPanelRoundsTests.cs`

**Interfaces:**
- Consumes: `FactoryConfig.ReviewersFor`, `ResolveReviewersPath`, `ReviewerStep`, `ReviewerFocus`, `ReviewerPrompt`, `IRunStore` decisions and reviews.
- Produces:
  - `public sealed class ReviewPanelStep(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config, RepoConfig repo, string reviewersPath) : IStep` with `Name = "review-panel"`.
  - `internal static int ReviewPanelStep.CurrentRound(IReadOnlyList<ReviewDecision> decisions)` returns `1 + decisions.Count(d => d.Action == ReviewAction.SendBack)`.
  - `internal static IReadOnlyList<string> ReviewPanelStep.Selected(int round, IReadOnlyList<ReviewerConfig> configured, ReviewDecision? previous, IReadOnlyList<Review> reviews, bool hasCriteria)`:
    - round 1: every configured reviewer;
    - later rounds: the reviewers owning a selected reference of `previous`;
    - plus `acceptance` when `previous` selected any finding or criterion (that is, a fix task ran) and `acceptance` is configured;
    - minus `acceptance` when `!hasCriteria`;
    - minus reviewers that already have a stored review for `round`, so a resume after a usage limit continues the round.
  - `StepRunner.RunPanelAsync`:
    1. Builds one `ReviewerStep` per selected reviewer.
    2. Runs them with `Task.WhenAll(steps.Select(s => RunJudgedStepAsync(s, context, ct)))`. This lets running reviewers finish before an exception surfaces.
    3. For each reviewer whose result was a `StepEnd` (unreadable twice, or an agent error), stores a `Review` with `Status = Error`, the end's reason as `Summary`, `ExecutionId` = that stage's last execution, and empty findings.
    4. After `WhenAll`, rethrows `UsageLimitException` or `OperationCanceledException` if any reviewer threw one. The error rows are stored before rethrowing.
    5. Returns null when every review of the round is `Pass`. Otherwise it returns `new StepEnd(RunState.ReviewFailed, $"review panel round {round}: {names} failed")`, where `names` lists the failed and errored reviewers comma-separated in config order.
  - The scheduler's `ExecuteStepsAsync` needs no change beyond passing `end.State` through, because `SetStateAsync` already takes the state. Check that the `keepContext` logic drops the context for `ReviewFailed`.
  - `ExecutionDto` and the dashboard already show the stage name, so no change is needed there.

- [ ] **Step 1: Write failing tests** (scheduler harness, `Harness(review: true)` with `reviewers` set on its config):
  - `Two_reviewers_run_in_parallel_with_their_own_models`: both executions exist, with models `opus` and `sonnet`, and the run Succeeded.
  - `One_failing_reviewer_ends_run_ReviewFailed_and_keeps_worktree`: the failure reason is `review panel round 1: code-quality failed`, and `WorktreePath` is not null.
  - `Unreadable_twice_gives_error_row_and_ReviewFailed`.
  - `Acceptance_is_skipped_without_criteria_and_counts_as_pass`.
  - `Empty_repo_reviewer_list_succeeds_without_panel_executions`.
  - `Usage_limit_mid_round_lets_running_reviewers_finish_and_resume_runs_only_missing_ones`: reviewer A is limited and B finishes. After resume, only A runs, in round 1.
  - `ReviewFailed_run_does_not_block_a_queued_run`: a second queued run starts while the first is ReviewFailed, with `maxActiveRuns = 1`.
  - Unit tests for `Selected`: an overruled reviewer is not rerun; `acceptance` is rerun after a fix; an error-only selection does not add `acceptance`.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Core.Tests --filter "RunSchedulerTests|ReviewPanel"`. Expected: FAIL.
- [ ] **Step 3: Implement.** The `_rules`, `diff` and `replanMet` gathering is today's `FinalReviewStep.ShouldRunAsync`, moved into the panel. The frame is built once per round and shared by all reviewers.
- [ ] **Step 4: Run** `dotnet test tests/CFactory.Core.Tests`. Expected: PASS. Every old final-review test passes with its stage names updated.
- [ ] **Step 5: Commit** with message `Run the review panel as the final step`.

### Task 6: Send back, accept and the fix task

**Files:**
- Create: `src/CFactory.Core/Review/ReviewItemRef.cs`
- Modify:
  - `src/CFactory.Core/RunScheduler.cs`: `FixAsync`, `AcceptAsync`, and `StopAsync` for `ReviewFailed`
  - `src/CFactory.Core/Steps.cs`: `RunContext.FixRound`
  - `src/CFactory.Core/TaskLoop.cs`
  - `src/CFactory.Core/Steps/NoChangesCheck.cs`
  - `src/CFactory.Core/Steps/CommitStep.cs`
  - `src/CFactory.Core/Steps/ImplementStep.cs`: fix task prompt
- Test: `tests/CFactory.Core.Tests/RunSchedulerReviewPanelFixTests.cs`, `tests/CFactory.Core.Tests/ReviewItemRefTests.cs`

**Interfaces:**
- Produces:
  - `public sealed record ReviewItemRef(long ReviewId, ReviewItemKind Kind, int? Index, string? CriterionId)`:
    - `enum ReviewItemKind { Finding, Criterion, Error }`;
    - `static ReviewItemRef? Parse(string text)`: null when malformed;
    - `ToString()` gives the canonical form.
  - `RunScheduler.FixAsync(long runId, IReadOnlyList<string> refs, bool all, string? note)` returns `Task<Run?>`. When `all` is true, `refs` must be empty and every blocking item of the round is selected. It returns null when the run does not exist. It throws `ProceedRefusedException` with these exact messages:
    - `Run #<id> is <State>. Only a run whose review failed can be sent back.`
    - `Repository '<repo>' is no longer configured.`
    - `Select at least one item to send back, or accept the run.`
    - `Reference '<ref>' is not a blocking item of round <n>.`: also used for a malformed reference, another run's review, a non-`Must` finding, or a met criterion.
    - `Round <n> is the last review round (maxReviewRounds <max>). Accept or stop the run.`
  - `FixAsync` on success:
    1. Stores `ReviewDecision(round, SendBack, selected, dismissed = every other blocking item of the round, note)`.
    2. If any finding or criterion was selected, appends a task with `AddTasksAsync(runId, plan: <latest plan>, [new TaskDraft($"Fix review findings (round {round})", <description>, <all criteria ids>, [], FixRound: round)])`. The description lists each selected item's reviewer, file:line, problem and fix, then the note.
    3. Sets the run `Queued`, notifies, and wakes the scheduler.
  - `RunScheduler.AcceptAsync(long runId, string? note)` returns `Task<Run?>`. It refuses unless the run is `ReviewFailed`. It stores `ReviewDecision(round, Accept, [], <all blocking items>, note)` and sets the run `Succeeded`.
  - `StopAsync` handles `ReviewFailed`: the run goes to `Stopped`.
  - `RunContext.FixRound` (`int?`) is set by `TaskLoop` from `PlanTask.FixRound` and cleared in its `finally`.
  - `TaskLoop`: a fix task rejected for good is never re-planned. It returns `RejectedForGood` straight away.
  - `NoChangesCheck` gains an `IRunStore store` constructor parameter (update `PipelineSelector`). When `context.FixRound` is set and nothing changed, it calls `store.SetTaskExplanationAsync(runId, task, Details(output))` and returns null (accepted).
  - `CommitStep`: when `context.FixRound` is set and `ChangedFilesAsync` is empty, it calls `SetTaskDoneAsync(run.Id, task, run.CommitSha ?? "", [])`, writes `"Fix task changed nothing; no commit"` and returns Ok.

- [ ] **Step 1: Write failing tests:**
  - Ref parsing and round-trip for all three kinds, and null for `"12"`, `"x:1"`, `"12:criterion:"`.
  - `Send_back_adds_one_pending_fix_task_and_queues_the_run`.
  - `Fix_round_runs_only_the_fix_task_then_round_2_with_failed_reviewers_and_acceptance`: no `investigate` execution, and no rerun of done tasks.
  - `Overruled_reviewer_is_not_rerun_and_run_succeeds`.
  - `Error_only_send_back_adds_no_fix_task_and_reruns_that_reviewer`.
  - `Fix_task_without_changes_stores_explanation_and_goes_to_panel`.
  - `Fix_task_rejected_for_good_fails_run_without_replan`.
  - `Send_back_refused_at_max_rounds` (exact message).
  - `Send_back_refused_for_empty_selection` (exact message).
  - `Send_back_refused_for_foreign_or_malformed_ref_and_stores_nothing`.
  - `Send_back_refused_when_repo_no_longer_configured`.
  - `Send_back_waits_while_another_run_is_Paused`.
  - `Accept_records_open_items_and_note_and_succeeds`.
  - `Stop_on_ReviewFailed_stops`.
  - `ReviewFailed_survives_restart_and_can_be_sent_back`.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Core.Tests --filter "ReviewPanelFix|ReviewItemRef"`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `dotnet test tests/CFactory.Core.Tests`. Expected: PASS.
- [ ] **Step 5: Commit** with message `Send review findings back for a fix round, or accept`.

### Task 7: API, CLI and dashboard actions

**Files:**
- Modify:
  - `src/CFactory.Contracts/Dtos.cs`: `FixRequest(IReadOnlyList<string> Findings, string? Note, bool All = false)`, `AcceptRequest(string? Note)`
  - `src/CFactory.Contracts/HubContract.cs`: `FixRun`, `AcceptRun`
  - `src/CFactory.Host/RunActions.cs`: `FixAsync`, `AcceptAsync`
  - `src/CFactory.Host/FactoryApp.cs`: `POST /runs/{id}/fix` and `POST /runs/{id}/accept`
  - `src/CFactory.Host/FactoryClient.cs`: `FixRunAsync`, `AcceptRunAsync`
  - `src/CFactory.Host/Commands.cs`: `fix` and `accept` commands
  - the factory-side hub handler that serves `ResumeRun` today: add the two new methods the same way
  - `src/CFactory.Dashboard/IRunDetailSource.cs` and `FactoryStateStore.cs`: `IRunActionSource.FixRunAsync(long, IReadOnlyList<string>, bool all, string?)`, `AcceptRunAsync(long, string?)`
- Test: `tests/CFactory.Host.Tests` (RunActions, endpoints, CLI parsing), `tests/CFactory.Dashboard.Tests` (action source)

**Interfaces:**
- CLI commands:
  - `cfactory fix <run> [--all] [--finding <ref>]... [--note <text>]`. `--all` selects every blocking item of the latest round, including criteria and errors. The client sends `All = true`, and the scheduler resolves the items. Giving neither `--all` nor `--finding` is an error: `Give --all or at least one --finding.`
  - `cfactory accept <run> [--note <text>]`.
- `RunActions` maps `ProceedRefusedException` to `Refused` and null to `NotFound`, as `ProceedAsync` does.

- [ ] **Step 1: Write failing tests:**
  - an endpoint returns 409 with the refusal message;
  - `fix` with `--finding 12:0 --finding 12:criterion:AC2` posts both references;
  - `fix` without a selection prints the error and exits 1;
  - `accept --note` posts the note.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Host.Tests` and `dotnet test tests/CFactory.Dashboard.Tests`. Expected: FAIL.
- [ ] **Step 3: Implement**, following the `resume` and `proceed` wiring end to end.
- [ ] **Step 4: Run** the same commands. Expected: PASS.
- [ ] **Step 5: Commit** with message `Add fix and accept to API, CLI and dashboard source`.

### Task 8: Evidence, PR description and status

**Files:**
- Modify:
  - `src/CFactory.Contracts/Dtos.cs`
  - `src/CFactory.Host/DtoMapper.cs`
  - `src/CFactory.Host/PullRequestDescription.cs`
  - `src/CFactory.Host/StatusFormatter.cs`
- Test: `tests/CFactory.Host.Tests` (DtoMapper, PullRequestDescription and StatusFormatter tests)

**Interfaces:**
- Produces:
  - `ReviewerFindingDto(string Ref, string Severity, string? File, int? Line, string Problem, string? Fix, string Decision)`. `Decision` is one of `"sent-back" | "dismissed" | "accepted-open" | ""`.
  - `ReviewerResultDto(string Name, string? Model, int Round, string Status, string Summary, long ExecutionId, IReadOnlyList<ReviewerFindingDto> Findings, IReadOnlyList<string> UnmetCriteria)`. `Status` is one of `"pass" | "fail" | "error" | "passed-by-decision"`.
    - A `passed-by-decision` entry is added for the next round when a failed reviewer was fully dismissed by a send back.
  - `ReviewDecisionDto(int Round, string Action, IReadOnlyList<string> Selected, IReadOnlyList<string> Dismissed, string? Note, DateTimeOffset At)`.
  - `EvidenceDto` gains `IReadOnlyList<ReviewerResultDto> Reviewers`, `IReadOnlyList<ReviewDecisionDto> Decisions` and `int MaxReviewRounds`. These have defaults, so existing constructors compile.
  - `BuildEvidenceAsync`:
    - The criteria table is filled from the latest `acceptance` review, including legacy rows. A whole-run review (`Task == null`) with `Reviewer == null` is shown as `acceptance`, round 1, with `pass` or `fail` from `Approved`.
    - The `Reviewers` list is ordered by round, then by config order.
  - `TaskDto` shows `FixRound` and `Explanation`.
  - PR description: a `## Reviewers` section after `## Evidence`. It is a table with the columns `| Reviewer | Model | Rounds | Result | Blocking | Advisory |`, using the final round per reviewer. When the run was accepted with open items, it adds the line `Accepted with <n> open findings: <note>`.
    - Truncation keeps this section ahead of `## Tasks`.
  - `StatusFormatter`: the state `ReviewFailed` prints as `review failed`. Under the run, one line per reviewer of the latest round: `  <name> <model> <status> (<b> blocking, <a> advisory)`.

- [ ] **Step 1: Write failing tests:**
  - `Evidence_lists_every_round_per_reviewer_with_decisions`.
  - `Legacy_final_review_maps_to_acceptance_round_1`.
  - `Overruled_reviewer_shows_passed_by_decision`.
  - `PR_description_has_reviewers_table_and_stays_under_4000_with_10_reviewers_and_3_rounds`.
  - `PR_description_mentions_accepted_open_findings_and_note`.
  - `Status_shows_review_failed_and_reviewer_lines`.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Host.Tests`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** with message `Show review panel results in evidence, PR and status`.

### Task 9: Dashboard review panel block, and docs

**Files:**
- Create: `src/CFactory.Dashboard/Components/ReviewPanelBlock.razor`
- Modify:
  - `src/CFactory.Dashboard/Components/Pages/RunDetail.razor`: place the block after `EvidenceBlock`
  - `src/CFactory.Dashboard/FactoryStateStore.cs`: `Active` includes `"ReviewFailed"`
  - `src/CFactory.Dashboard/Components/StateBadge.razor`
  - `README.md`
- Test: `tests/CFactory.Dashboard.Tests` (bUnit, if the project uses it; otherwise test `FactoryStateStore` and any helper logic)

**Interfaces:**
- Consumes: `EvidenceDto.Reviewers`, `Decisions` and `MaxReviewRounds` (Task 8); `IRunActionSource.FixRunAsync` and `AcceptRunAsync` (Task 7).
- The layout follows the spec's text sketch in section 7.9:
  - the latest round's rows have badges and expand to their findings;
  - earlier rounds are collapsed;
  - for a `ReviewFailed` run there are checkboxes on blocking items (findings, unmet criteria, errors), a note field, and the buttons `Send back selected`, `Send back all blocking` and `Accept anyway`;
  - send back is disabled when the round equals `MaxReviewRounds`, with the hint `Last round: accept or stop.`
- The README gets a "Review panel" section with:
  - the config example from spec 7.1;
  - the reviewers folder;
  - `cfactory fix` and `cfactory accept`;
  - the review failed state.

- [ ] **Step 1: Write failing tests:**
  - `Active_includes_ReviewFailed_runs`;
  - the block renders a pass/fail/error badge per reviewer;
  - `Send back selected` calls `FixRunAsync` with the checked references and the note;
  - send back is disabled at the last round.
- [ ] **Step 2: Run** `dotnet test tests/CFactory.Dashboard.Tests`. Expected: FAIL.
- [ ] **Step 3: Implement** the block, the badge and the README section.
- [ ] **Step 4: Run** `dotnet test`, the whole solution. Expected: PASS.
- [ ] **Step 5: Commit** with message `Add review panel block to the dashboard and document it`.
