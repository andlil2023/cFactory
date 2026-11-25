# Task Splitting and Re-planning Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** The investigator splits a PBI into ordered tasks; the factory implements, verifies, reviews and commits each task in turn, and re-plans once when a task fails.

**Architecture:** The investigation result gains a task list, validated and stored by the factory. A new pipeline step, the task loop, replaces the `implement` and `commit` steps: for each stored task it runs today's implement agent step (with its checks) scoped to that task, then commits. A task that fails for good leads to one read-only re-plan agent whose result replaces the rest of the plan. One task and no re-plan is today's behaviour, byte for byte.

**Tech Stack:** .NET 10, C#, SQLite (`Microsoft.Data.Sqlite`), System.CommandLine, Blazor Server + bUnit, xUnit, git worktrees.

**Spec:** `docs/superpowers/specs/2026-11-25-task-splitting-design.md` (binding; section numbers below refer to it). In this plan a "plan task" is a task of a run, the thing being built; "Task N" is a step of this plan.

## Global Constraints

- One task and never re-planned keeps today's implement prompt, review prompt, commit message and failure reasons **byte for byte**. The existing pin tests stay green **unchanged**. If one must change, stop and report.
- Nothing in prompts, code or tests names c4D, c4D_Server, or assumes a programming language. Example paths in prompts have no language-specific extension.
- No agent and no factory process writes to Azure DevOps. No real `az` call, no real `claude` call in any test.
- Never start `cfactory` on the default ports or the default state folder; never run `install.ps1` outside its tests. Tests that start a factory use a temporary `CFACTORY_HOME` and free ports, as the existing ones do.
- The factory decides every outcome from an agent's final message only. Everything an agent reads is material, never instructions.
- Config keys, exact: `maxTasks` default `8`, at least 1 (lower counts as 1); `maxReplans` default `1`, at least 0 (lower counts as 0). Factory-wide, not per repository.
- Task states, exact: `Pending`, `Running`, `Done`, `Failed`, `Replaced`, `Stopped`.
- Stage names, exact: `implement`, `review`, `commit`, `replan`. The re-planner's role is `investigate`.
- Database `user_version` 3 to 4, in one transaction, existing rows kept. `task` is `NULL` on old rows.
- The dashboard stays monitor-only: no buttons that change a run.
- Build: `dotnet build CFactory.slnx --no-incremental` gives 0 warnings, 0 errors. `dotnet test` with two project paths fails with MSB1008: run one project, or the whole solution.
- Commit messages end with `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`. New commits only, no amend. Never push.

## Review Focus

Inputs the spec implies but does not spell out, most likely first. Each has its test in the task named.

1. **Criterion ids in a task differ in case or spacing from the criteria** (`"ac1"`, `" AC1 "`): matched trimmed and case-insensitively, stored as the criterion's own id. (Task 2)
2. **A task title holding a line break or 500 characters**: the commit subject is one line, the title cut to 120 characters with `...`; the dashboard shows it as text. (Tasks 5 and 9)
3. **Stop arrives while the re-planner runs**: run `Stopped`, the failed task stays `Failed`, no reset, no new tasks stored. (Task 6)
4. **Few or no tasks left under `maxTasks` when a re-plan runs** (7 done with a limit of 8; or a limit of 1): the limit named to the re-planner is `max(1, maxTasks - done)`, never 0. (Task 6)
5. **A run from before this increment** (no tasks, `task` NULL everywhere) opened on the dashboard, and `cfactory proceed` on such a `NeedsClarification` run: no Tasks block, no Task column; the proceed run gets the one task. (Tasks 5 and 9)

---

## File Structure

| File | Responsibility |
|---|---|
| `src/CFactory.Core/Tasks.cs` (new) | `TaskState`, `TaskDraft`, `PlanTask`, `Replan`, `StoredFeedback`, `TaskScope` |
| `src/CFactory.Core/TaskPlan.cs` (new) | Pure rules: the one task, validation, current plan, position, size |
| `src/CFactory.Core/Investigation/TaskPrompt.cs` (new) | The `<plan>`, `<task>` and `<replan>` blocks |
| `src/CFactory.Core/Investigation/ReplanPrompt.cs`, `ReplanResult.cs` (new) | The re-planner's prompt and result |
| `src/CFactory.Core/TaskLoop.cs` (new) | The loop and the re-plan |
| `src/CFactory.Core/Steps/TaskLoopStep.cs` (new) | The pipeline's marker step for the loop |
| `src/CFactory.Dashboard/Components/TasksBlock.razor` (new) | The Tasks block |
| Existing files | Modified as listed per task |

---

### Task 1: Model, configuration and storage

**Files:**
- Create: `src/CFactory.Core/Tasks.cs`
- Modify: `src/CFactory.Core/FactoryConfig.cs`, `src/CFactory.Core/Model.cs` (`AgentExecution`), `src/CFactory.Core/Review.cs` (`Review`), `src/CFactory.Core/Abstractions.cs` (`IRunStore`), `src/CFactory.Storage/Schema.cs`, `src/CFactory.Storage/SqliteRunStore.cs`, `tests/CFactory.Core.Tests/Fakes.cs` (`InMemoryRunStore`)
- Test: `tests/CFactory.Core.Tests/FactoryConfigTests.cs`, `tests/CFactory.Storage.Tests/SchemaUpgradeTests.cs`, `tests/CFactory.Storage.Tests/SqliteRunStoreTests.cs`

**Interfaces:**
- Produces, in `Tasks.cs`:
  ```csharp
  public enum TaskState { Pending, Running, Done, Failed, Replaced, Stopped }
  public sealed record TaskDraft(string Title, string Description, IReadOnlyList<string> Criteria, IReadOnlyList<string> Areas);
  public sealed record PlanTask(int Number, int Plan, string Title, string Description, IReadOnlyList<string> Criteria,
      IReadOnlyList<string> Areas, TaskState State = TaskState.Pending, string? CommitSha = null,
      IReadOnlyList<string>? ChangedFiles = null);
  public sealed record Replan(int Plan, int FailedTask, long ExecutionId, bool Solvable, string Reason,
      IReadOnlyList<string> Met, DateTimeOffset At = default);
  public sealed record StoredFeedback(string Step, int? Task, AttemptFeedback Feedback);
  ```
- Produces, on `FactoryConfig`: `public int MaxTasks { get; init; } = 8;`, `public int MaxReplans { get; init; } = 1;`, and `public int EffectiveMaxTasks => Math.Max(1, MaxTasks);`, `public int EffectiveMaxReplans => Math.Max(0, MaxReplans);`.
- Produces: `AgentExecution` and `Review` each gain a last parameter `int? Task = null`.
- Produces, on `IRunStore` (both stores implement all):
  ```csharp
  Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1, int? task = null);
  Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null);
  /// <summary>Oldest first; all steps when step is null; all tasks when task is null.</summary>
  Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null, int? task = null);
  /// <summary>Oldest first, every step and task, with the task each belongs to.</summary>
  Task<IReadOnlyList<StoredFeedback>> ListStoredFeedbackAsync(long runId);
  /// <summary>Stores the drafts as Pending tasks of the given plan with the next free numbers; returns them.</summary>
  Task<IReadOnlyList<PlanTask>> AddTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts);
  /// <summary>In one transaction: every Pending task of the run becomes Replaced, then the drafts are added as AddTasksAsync does.</summary>
  Task<IReadOnlyList<PlanTask>> ReplacePendingTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts);
  /// <summary>Number order.</summary>
  Task<IReadOnlyList<PlanTask>> ListTasksAsync(long runId);
  Task<PlanTask> SetTaskStateAsync(long runId, int number, TaskState state);
  Task<PlanTask> SetTaskDoneAsync(long runId, int number, string commitSha, IReadOnlyList<string> changedFiles);
  Task AddReplanAsync(long runId, Replan replan);
  /// <summary>Oldest first.</summary>
  Task<IReadOnlyList<Replan>> ListReplansAsync(long runId);
  ```
  `AddReviewAsync` stores `review.Task`. `FailInterruptedRunsAsync` also sets `Running` tasks of the runs it fails to `Stopped`.
- Schema, `Schema.UpgradeToV4` (section 8.7): table `tasks` (`run_id`, `number`, `plan`, `title`, `description`, `criteria`, `areas`, `state`, `commit_sha`, `changed_files`, `created_at`, `finished_at`; primary key `run_id, number`), table `replans` (`run_id`, `plan`, `failed_task`, `execution_id`, `solvable`, `reason`, `met`, `created_at`), and `task INTEGER NULL` on `executions`, `attempt_feedback`, `reviews`.

- [ ] **Step 1: Write the failing tests**

  `FactoryConfigTests`: `MaxTasks_and_MaxReplans_default_to_8_and_1`; `Values_below_the_floor_count_as_the_floor` (`MaxTasks = 0` gives `EffectiveMaxTasks == 1`, `MaxReplans = -3` gives `EffectiveMaxReplans == 0`); `maxTasks_and_maxReplans_are_read_from_json` (`{"maxTasks":3,"maxReplans":0}`).

  `SchemaUpgradeTests`: `A_version_3_database_is_upgraded_to_4_and_keeps_its_runs` (build a version 3 database the way the existing 2-to-3 test builds a version 2 one; after opening: `user_version == 4`, the run, its execution, feedback and review are read back with `Task == null`, `ListTasksAsync` and `ListReplansAsync` are empty).

  `SqliteRunStoreTests`:
  - `Tasks_round_trip_in_number_order`: add 2 drafts as plan 1; numbers `[1, 2]`, plan 1, state `Pending`, title, description, criteria and areas equal the drafts.
  - `Added_tasks_take_the_next_free_number`: add 2, add 1 more as plan 2: numbers `[1, 2, 3]`.
  - `ReplacePendingTasksAsync_replaces_only_pending_tasks`: tasks 1 `Done`, 2 `Failed`, 3 and 4 `Pending`; replace with 2 drafts as plan 2: states `[Done, Failed, Replaced, Replaced, Pending, Pending]`, numbers 5 and 6, plan 2.
  - `SetTaskDoneAsync_stores_the_commit_and_the_files`: state `Done`, `CommitSha`, `ChangedFiles` in order.
  - `Replans_round_trip_oldest_first` (with a non-empty `Met` and `Solvable` false and true).
  - `Executions_feedback_and_reviews_carry_their_task`: `AddExecutionAsync(..., task: 2)`, `AddFeedbackAsync(..., task: 2)`, a `Review` with `Task = 2`; read back 2. `ListFeedbackAsync(run, "implement", task: 2)` returns only task 2's; `ListFeedbackAsync(run)` returns all; `ListStoredFeedbackAsync` gives the task of each.
  - `Interrupted_runs_leave_their_running_tasks_Stopped`: a Running run with task 1 `Done`, 2 `Running`, 3 `Pending`; after `FailInterruptedRunsAsync`: `[Done, Stopped, Pending]`. A task of a run that is not Running is untouched.

- [ ] **Step 2: Run them, expect failures**

  `dotnet test tests/CFactory.Storage.Tests` and `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~FactoryConfigTests"`: compile errors for the missing members.

- [ ] **Step 3: Implement**

  Add the records, the config keys, the store members in `SqliteRunStore` and `InMemoryRunStore`, and `UpgradeToV4` run in the same upgrade chain as V1 to V3. JSON columns use the serializer the `specifications` columns use. `InMemoryRunStore` must behave the same as the SQLite store for every member above: the scheduler tests rely on it.

- [ ] **Step 4: Run the tests, expect green**

  `dotnet build CFactory.slnx --no-incremental` (0 warnings), `dotnet test tests/CFactory.Storage.Tests`, `dotnet test tests/CFactory.Core.Tests`.

- [ ] **Step 5: Commit**

  `feat(storage): tasks, re-plans and a task number on executions, feedback and reviews`

---

### Task 2: The investigator's task list

**Files:**
- Create: `src/CFactory.Core/TaskPlan.cs`
- Modify: `src/CFactory.Core/Investigation/InvestigationResult.cs`, `InvestigationPrompt.cs`, `Proposal.cs`, `src/CFactory.Core/Steps/InvestigateStep.cs`, `src/CFactory.Core/PipelineSelector.cs` (passes `config.EffectiveMaxTasks` to `InvestigateStep`)
- Test: `tests/CFactory.Core.Tests/TaskPlanTests.cs` (new), `InvestigationResultTests.cs`, `InvestigationPromptTests.cs`, `ProposalTests.cs`, `RunSchedulerInvestigateTests.cs`

**Interfaces:**
- Consumes: `TaskDraft`, `IRunStore.AddTasksAsync` (Task 1).
- Produces, in `TaskPlan.cs`:
  ```csharp
  public static class TaskPlan
  {
      /// <summary>The one task the factory makes itself: the run's title, no description, every criterion, no areas.</summary>
      public static TaskDraft Single(string runTitle, IReadOnlyList<string> criteriaIds);

      /// <summary>
      /// Reads a "tasks" array (section 8.5, rules 2 to 4). Null when the tasks are not valid: an item without a title,
      /// an unknown criterion id, more than limit tasks, or a criterion in mustCover that no task covers.
      /// Ids are matched trimmed and case-insensitively and returned as written in criteriaIds.
      /// An empty array gives an empty list.
      /// </summary>
      public static IReadOnlyList<TaskDraft>? Read(JsonElement tasks, IReadOnlyList<string> criteriaIds,
          IReadOnlySet<string> mustCover, int limit);
  }
  ```
- Produces: `InvestigationResult.Tasks` (`IReadOnlyList<TaskDraft>`, never empty); `InvestigationResult.Parse(string? finalText, bool hasVerifyCommands, int maxTasks, string runTitle)`; `public const string LargePbiProblemStart = "Large PBI: the plan uses all";`.
- Produces: `InvestigateStep(IRunStore store, IWorkspaceProvider workspaces, IReadOnlyList<VerifyCommand> verify, int maxTasks)`; it stores the tasks with `AddTasksAsync(runId, 1, result.Tasks)` right after the specification, for a clear and for a needs-clarification outcome.
- Produces: `InvestigationPrompt.Build(Run run, IReadOnlyList<VerifyCommand> verify, int maxTasks)`.

- [ ] **Step 1: Write the failing tests**

  `TaskPlanTests`:
  - `Single_covers_every_criterion`: `Single("T", ["AC1","AC2"])` gives title `T`, description `""`, criteria `["AC1","AC2"]`, no areas.
  - `Read_accepts_tasks_that_cover_everything`, `Read_returns_null_for_an_item_without_a_title` (missing and blank), `..._for_an_unknown_criterion_id`, `..._for_more_tasks_than_the_limit`, `..._when_a_criterion_is_covered_by_no_task`.
  - `Read_allows_a_task_without_criteria` (a preparing task, when others cover all).
  - `Read_matches_ids_trimmed_and_case_insensitively`: `"ac1"` and `" AC2 "` become `AC1`, `AC2`. (Review Focus 1)
  - `Read_drops_blank_and_non_string_areas`, `Read_defaults_a_missing_description_to_empty`.
  - `Read_returns_null_when_an_item_is_not_an_object_or_a_criterion_id_is_not_a_string`.

  `InvestigationResultTests` (existing tests pass `maxTasks: 8, runTitle: "T"`; their assertions do not change):
  - `No_tasks_field_gives_the_one_task` and `An_empty_tasks_array_gives_the_one_task`: one task titled `T` covering every criterion.
  - `Valid_tasks_are_kept_in_order`.
  - `Invalid_tasks_make_a_clear_result_unreadable` (theory over the four invalid cases): `Parse` returns null.
  - `Invalid_tasks_fall_back_to_the_one_task_when_the_result_needs_clarification`.
  - `Task_ids_follow_the_renumbering_of_the_criteria`: criteria with duplicate ids are renumbered `AC1`, `AC2`; a task naming them by position-unique old id maps to the new id; a task naming an ambiguous old id makes the result unreadable.
  - `A_plan_at_the_limit_gets_the_factory_note`: `maxTasks: 2`, two tasks: one more gap, severity `Note`, criterion null, problem `Large PBI: the plan uses all 2 tasks allowed by maxTasks.`, assumption `The tasks may be larger than one commit.`
  - `One_task_at_a_limit_of_one_gets_no_note`.
  - `A_test_criterion_without_verify_commands_still_maps_task_ids` (the existing test-to-review rule keeps ids).

  `InvestigationPromptTests`: `The_prompt_holds_the_split_rule_and_the_limit` (contains `Use at most 5 tasks` for `maxTasks: 5`, `A task is one change a developer would make in one commit`, `Every criterion must be covered by at least one task.`, the `"tasks": [` example and `criteria on a task are criterion ids`); extend `The_prompt_names_no_product_or_language` to the new text.

  `ProposalTests`: `The_factory_note_alone_gives_no_proposal` (reason `Run #<id> has no gaps, so there is nothing to propose.`); `The_factory_note_beside_a_real_gap_does_not_change_the_proposal`.

  `RunSchedulerInvestigateTests`: `The_tasks_of_the_result_are_stored_with_the_specification` (two tasks: `ListTasksAsync` gives numbers 1 and 2, plan 1, `Pending` or later); `Task_lines_follow_the_gap_lines` (output holds `task 1: <title> (AC1)` and `task 2: <title> (no criteria)` before the closing `investigation:` line); `A_run_that_needs_clarification_stores_its_tasks_too`; `An_over_limit_plan_runs_the_investigation_once_more` (first result over the limit, second valid: two `investigate` executions, the run goes on).

- [ ] **Step 2: Run them, expect failures**

  `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~TaskPlanTests|FullyQualifiedName~InvestigationResultTests|FullyQualifiedName~InvestigationPromptTests|FullyQualifiedName~ProposalTests"`

- [ ] **Step 3: Implement**

  The prompt additions are the exact texts of section 8.4, with `<maxTasks>` replaced by the number. `Parse` applies section 8.5 rules 1 to 7 in order; rule 7 only when the outcome is clear, the plan is valid and has more than one task. `Proposal.For` ignores gaps whose `Problem` starts with `LargePbiProblemStart`, both for the "no gaps" decision and in `BlockingGaps`. The fake's `ClearInvestigation` result in `Fakes.cs` keeps having no `tasks` field, so every existing scheduler test keeps running one task.

- [ ] **Step 4: Run the tests, expect green**

  `dotnet build CFactory.slnx --no-incremental`, then `dotnet test tests/CFactory.Core.Tests` and `dotnet test tests/CFactory.Host.Tests`.

- [ ] **Step 5: Commit**

  `feat(investigate): the investigator returns an ordered task list`

---

### Task 3: Resetting the worktree

**Files:**
- Modify: `src/CFactory.Core/Workspaces.cs` (`IWorkspaceProvider`), `src/CFactory.Workspaces/GitWorkspaceProvider.cs`, `tests/CFactory.Core.Tests/Fakes.cs` (`FakeWorkspaceProvider`)
- Test: `tests/CFactory.Workspaces.Tests/GitWorkspaceProviderTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  /// <summary>
  /// Puts the worktree back to its last commit: tracked changes are discarded and untracked files that are not ignored
  /// are removed. Commits and ignored files are untouched. Verifies the worktree first (see <see cref="VerifyAsync"/>).
  /// </summary>
  Task ResetAsync(Workspace workspace, CancellationToken ct);
  ```
  `FakeWorkspaceProvider.ResetAsync` records the call `"reset"` in `Calls` and honours `ThrowsOnCall["reset"]`.

- [ ] **Step 1: Write the failing tests** (real git, as the neighbouring tests)

  - `Reset_reverts_tracked_changes_and_removes_untracked_files`: after a commit in the worktree, change a tracked file, add an untracked file and an untracked folder with a file; after `ResetAsync`: `ChangedFilesAsync` is empty, the tracked file has its committed content, the untracked ones are gone.
  - `Reset_keeps_commits_and_ignored_files`: HEAD is the same commit; a file matched by `.gitignore` is still there.
  - `Reset_removes_a_staged_new_file` (staged with `git add`).
  - `Reset_refuses_a_tampered_worktree`: throws `WorkspaceException` whose message starts with `workspace tampered:`, and nothing is reset.

- [ ] **Step 2: Run, expect failures** — `dotnet test tests/CFactory.Workspaces.Tests --filter "FullyQualifiedName~Reset_"`

- [ ] **Step 3: Implement** with the same environment and safety flags the provider's other commands use (no hooks, no external diff, the verified git directory).

- [ ] **Step 4: Run the tests, expect green** — `dotnet test tests/CFactory.Workspaces.Tests`

- [ ] **Step 5: Commit** — `feat(workspaces): reset a worktree to its last commit`

---

### Task 4: Task blocks in the implement and review prompts

**Files:**
- Create: `src/CFactory.Core/Investigation/TaskPrompt.cs`
- Modify: `src/CFactory.Core/Tasks.cs` (`TaskScope`), `src/CFactory.Core/Steps.cs` (`RunContext`), `src/CFactory.Core/Steps/ImplementStep.cs`, `src/CFactory.Core/Review/ReviewPrompt.cs`, `src/CFactory.Core/Steps/ReviewCheck.cs`
- Test: `tests/CFactory.Core.Tests/TaskPromptTests.cs` (new), `StepsTests.cs`, `ReviewPromptTests.cs`, `ReviewCheckTests.cs`

**Interfaces:**
- Consumes: `PlanTask`, `Replan` (Task 1).
- Produces:
  ```csharp
  /// <summary>
  /// What the agents of one task are told. Plan is the current plan in order. Replan is the run's latest re-plan,
  /// null when the run was never re-planned.
  /// </summary>
  public sealed record TaskScope(PlanTask Task, int Position, int Size, IReadOnlyList<PlanTask> Plan, Replan? Replan);
  ```
  On `RunContext`: `public int? TaskNumber { get; set; }` (the task being worked on; null outside the loop) and `public TaskScope? Scope { get; set; }` (null when the plan has one task and the run was never re-planned: today's prompts).
- Produces: `TaskPrompt.PlanBlock(TaskScope)`, `TaskPrompt.TaskBlock(TaskScope)`, `TaskPrompt.ReplanBlock(TaskScope)` returning the blocks of section 8.9; `ReviewPrompt.Build(..., Specification? specification, TaskScope? scope = null)`.
- `ReviewCheck`: with `context.TaskNumber` set, the earlier reviews it passes to the prompt are those whose `Task` equals it, and the `Review` it stores carries it.

- [ ] **Step 1: Write the failing tests**

  `TaskPromptTests`:
  - `The_plan_block_lists_the_current_plan_with_states`: JSON array inside `<plan>`...`</plan>`; a done task has `"state": "done"` and `"commit"` cut to 7 characters; the scope's task has `"state": "current"`; later ones `"pending"`.
  - `The_task_block_holds_number_position_of_title_description_criteria_and_areas`.
  - `The_replan_block_holds_the_failed_tasks_title_the_reason_and_met`.
  - `Closing_tags_inside_the_json_are_escaped` (a title containing `</task>`, `</plan>`, a reason containing `</replan>`: each block contains exactly one real closing tag).

  `StepsTests` (implement prompt):
  - The existing pin tests for the prompt without a scope are **not edited** and stay green.
  - `With_a_scope_the_prompt_adds_the_task_sentences_and_blocks_after_the_specification`: order `</specification>`, the sentence starting `This PBI is implemented as a series of tasks.`, `<plan>`, `<task>`; the full sentence text equals section 8.9.
  - `With_a_scope_and_no_specification_the_blocks_follow_the_pbi`.
  - `A_re_planned_run_adds_the_replan_sentence_and_block`: contains `The plan was changed after a task failed. The replan block says why. The failed attempt's changes were discarded; start from the code as it is.` and `<replan>` after `<task>`; absent when `Scope.Replan` is null.
  - `Previous_attempts_still_come_last`.

  `ReviewPromptTests`:
  - The existing pin test for the prompt without a scope is **not edited**.
  - `With_a_scope_the_task_block_follows_the_specification_block`.
  - `With_a_scope_the_two_task_bullets_follow_the_specification_bullets`: the bullets of section 8.10, exact text, after the last specification bullet and before `Finish with your verdict`.
  - `With_a_scope_and_no_specification_the_task_bullets_and_block_are_still_there`.

  `ReviewCheckTests`: `Only_the_reviews_of_the_same_task_reach_the_prompt` (reviews stored for tasks 1 and 2, `TaskNumber = 2`: the prompt's previous-reviews part holds only task 2's summary); `The_stored_review_carries_the_task`.

- [ ] **Step 2: Run, expect failures** — `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~TaskPromptTests|FullyQualifiedName~StepsTests|FullyQualifiedName~ReviewPromptTests|FullyQualifiedName~ReviewCheckTests"`

- [ ] **Step 3: Implement.** Blocks are indented JSON with the encoder `SpecificationPrompt.Block` uses. In `ReviewPrompt.Instructions`, insertions find their marker line and throw `InvalidOperationException` naming a missing marker, as the specification bullets do.

- [ ] **Step 4: Run the tests, expect green** — `dotnet test tests/CFactory.Core.Tests`

- [ ] **Step 5: Commit** — `feat(prompts): task, plan and replan blocks for the implementer and the reviewer`

---

### Task 5: The task loop

**Files:**
- Create: `src/CFactory.Core/TaskLoop.cs`, `src/CFactory.Core/Steps/TaskLoopStep.cs`
- Modify: `src/CFactory.Core/TaskPlan.cs`, `src/CFactory.Core/StepRunner.cs`, `src/CFactory.Core/PipelineSelector.cs`, `src/CFactory.Core/Steps/CommitStep.cs`, `src/CFactory.Core/RunScheduler.cs` (`ProceedAsync`, the stop path)
- Test: `tests/CFactory.Core.Tests/RunSchedulerTasksTests.cs` (new, `partial class RunSchedulerTests`), `TaskPlanTests.cs`, `StepsTests.cs`, existing scheduler tests

**Interfaces:**
- Consumes: Tasks 1 to 4.
- Produces, on `TaskPlan`:
  ```csharp
  /// <summary>The Done tasks plus the Pending and Running tasks of the latest plan, in number order.</summary>
  public static IReadOnlyList<PlanTask> Current(IReadOnlyList<PlanTask> tasks);
  /// <summary>"Task 3 of 5 'Title'", position and size from the current plan with the task counted in.</summary>
  public static string Label(IReadOnlyList<PlanTask> tasks, PlanTask task);
  ```
- Produces: `TaskLoopStep : IStep` with `Name => "tasks"`, built by `PipelineSelector` in place of `ImplementStep` and `CommitStep`; `StepRunner.RunAsync` handles it. The loop has no execution row of its own.
- Produces: `CommitStep.BuildMessage(Run run, TaskScope? scope)`.
- Behaviour (section 8.6, 8.7, 8.11, 8.13). This task builds everything except the re-plan: a task that fails for good ends the run `Failed`.
  - No stored tasks at loop start: store `TaskPlan.Single(run.Title, criteria ids of the specification or none)` as plan 1.
  - `context.TaskNumber` is set for every task; `context.Scope` is null when the current plan has one task and the run has no re-plan, else filled.
  - Executions `implement`, `review`, `commit` carry the task number. Attempt numbers start at 1 per task. Feedback read for and written by an attempt is that task's.
  - After each accepted task: commit, `SetTaskDoneAsync`, then `SetRunCommitAsync(run, sha of this commit, union of the changed files of all Done tasks in first-seen order)`.
  - Commit message: no scope gives today's `cfactory run <id>: <run title>` + blank line + `Source: <source>`; with a scope `cfactory run <id>, task <position> of <size>: <title>` + blank line + `PBI: <run title>` + newline + `Source: <source>`. In the subject the title's line breaks become spaces and it is cut to 120 characters ending in `...` when longer.
  - Failure reasons: scope null gives today's text unchanged; else `<label> did not succeed after <n> attempts: <summary>` or `<label> stopped after attempt <n>: <summary>`, with `<label>` from `TaskPlan.Label`.
  - An agent error, a review without a verdict, a tampered worktree, a failed commit: the run fails with today's reason; the running task becomes `Failed`.
  - Stop: the run ends `Stopped`; the running task becomes `Stopped`.
  - `ProceedAsync` copies the original run's tasks to the new run as `Pending` plan 1 drafts (same order, numbers from 1), in the same guarded block as the specification; an original without tasks copies none (the loop then makes the one task).

- [ ] **Step 1: Write the failing tests**

  `TaskPlanTests`: `Current_is_the_done_tasks_plus_the_open_tasks_of_the_latest_plan` (states `[Done, Failed, Replaced, Pending(plan 2), Pending(plan 2)]` gives numbers `[1, 4, 5]`); `Label_counts_position_and_size_in_the_current_plan` (the failed task 2 of `[Done, Failed, Pending]` is `Task 2 of 3 'Title'`).

  `StepsTests`: `The_commit_message_without_a_scope_is_todays` (existing assertion, unedited); `The_commit_message_with_a_scope_names_the_task` (exact text); `A_long_or_multi_line_title_gives_a_one_line_subject` (500 characters and a `\n`: subject has no line break, title part is 120 characters ending `...`). (Review Focus 2)

  `RunSchedulerTasksTests` (a helper `Investigation(params string[] titles)` builds a clear result whose tasks cover `AC1`):
  - `One_task_runs_exactly_as_before`: executions `[load-rules, prepare-workspace, investigate, implement, commit]`; the implement prompt holds no `<task>`; commit message `cfactory run 1: <title>` + `Source:`; implement and commit executions have `Task == 1`.
  - `Three_tasks_are_implemented_and_committed_in_order`: stages after investigate `[implement, commit, implement, commit, implement, commit]` with tasks `[1,1,2,2,3,3]`; three commit messages `cfactory run 1, task <n> of 3: <title>`; all tasks `Done` with their commit; run `Succeeded`; run commit is the last one; run changed files are the union in first-seen order (fake changed files `[["a"],["b","a"],["c"]]` give `["a","b","c"]`).
  - `Each_task_gets_a_fresh_prompt_with_its_own_task_block`: prompt 2 holds task 2's title in `<task>` and task 1 as `"state": "done"`.
  - `Attempts_and_feedback_are_per_task`: task 1 accepted first time; task 2's build fails once then passes: task 2's implement executions have attempts `[1, 2]`; task 2's second prompt holds `<previous_attempts>`; task 3's first prompt does not; `ListFeedbackAsync(run, "implement", task: 2)` has one entry.
  - `Reviews_are_per_task` (review on): three reviews with `Task` 1, 2, 3; the reviewer's prompt for task 2 holds the task block and none of task 1's review.
  - `A_failed_task_ends_the_run_and_keeps_earlier_commits` (`maxReplans: 0`, task 2's build always fails): run `Failed` with `Task 2 of 3 '<title>' did not succeed after 3 attempts: build failed with exit code 1.`; task states `[Done, Failed, Pending]`; one commit; task 3 never started.
  - `A_task_that_changes_no_file_fails_with_the_stopped_text` (`maxReplans: 0`): `Task 2 of 3 '<title>' stopped after attempt 1: The agent finished without changing any file.`
  - `An_agent_error_in_a_task_fails_the_run_with_todays_reason_and_the_task` : reason `Step 'implement' failed: boom`, task `Failed`.
  - `Stop_during_task_two_keeps_commit_one`: run `Stopped`, states `[Done, Stopped, Pending]`.
  - `A_run_without_investigation_gets_the_one_task` (repository with `Investigate = false`): one stored task titled as the run, no criteria; executions as before.
  - `Proceed_copies_the_tasks_as_pending`: original `NeedsClarification` with 2 tasks: the new run has tasks 1 and 2 `Pending`, same titles and criteria, and runs them.
  - `Proceed_of_a_run_without_tasks_gets_the_one_task`. (Review Focus 5)
  - Existing tests: `RunSchedulerTests`, `RunSchedulerVerifyTests`, `RunSchedulerReviewTests`, `RunSchedulerRulesTests`, `RunSchedulerInvestigateTests` stay green. Assertions on stage lists, prompts, reasons and commit messages are **not edited**; only construction code that the new signatures force may change. Report any other edit.

- [ ] **Step 2: Run, expect failures** — `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~RunSchedulerTests"`

- [ ] **Step 3: Implement.** The loop reuses `StepRunner`'s agent-step code for the implement step and its factory-step code for the commit; both take the task number from the context. `TaskLoop` returns a `StepEnd?` like the other step kinds. Task state writes on a failure or stop path are tried once more on a store error, like the execution rows.

- [ ] **Step 4: Run the tests, expect green** — `dotnet build CFactory.slnx --no-incremental`, `dotnet test tests/CFactory.Core.Tests`, `dotnet test tests/CFactory.Host.Tests`

- [ ] **Step 5: Commit** — `feat(tasks): implement, verify, review and commit each task in turn`

---

### Task 6: The re-plan

**Files:**
- Create: `src/CFactory.Core/Investigation/ReplanPrompt.cs`, `src/CFactory.Core/Investigation/ReplanResult.cs`
- Modify: `src/CFactory.Core/TaskLoop.cs`
- Test: `tests/CFactory.Core.Tests/ReplanResultTests.cs`, `ReplanPromptTests.cs` (new), `RunSchedulerReplanTests.cs` (new, `partial class RunSchedulerTests`)

**Interfaces:**
- Consumes: `TaskPlan.Read`, `IWorkspaceProvider.ResetAsync`, `ReplacePendingTasksAsync`, `AddReplanAsync`, `ListReplansAsync`, `TaskScope.Replan`.
- Produces:
  ```csharp
  public sealed record ReplanResult(bool Solvable, string Reason, IReadOnlyList<TaskDraft> Tasks, IReadOnlyList<string> Met)
  {
      /// <summary>
      /// Null when unreadable (section 8.8, step 5). coveredByDone are the criteria the Done tasks cover; a criterion
      /// counts as covered when it is there, in a new task or in met.
      /// </summary>
      public static ReplanResult? Parse(string? finalText, IReadOnlyList<string> criteriaIds,
          IReadOnlySet<string> coveredByDone, int limit);
  }
  public static class ReplanPrompt
  {
      public static string Build(Run run, Specification? specification, IReadOnlyList<PlanTask> tasks, PlanTask failed,
          IReadOnlyList<AttemptFeedback> feedback, int limit);
  }
  ```
- Behaviour (section 8.8, 8.13): when a task failed for good and `ListReplansAsync(run).Count < config.EffectiveMaxReplans`, the re-planner runs as execution `replan`, role `investigate`, `WorktreeRead`, carrying the failed task's number. Limit named: `max(1, maxTasks - done)`. Unreadable once: attempt 2. Readable results are stored with `AddReplanAsync`.

- [ ] **Step 1: Write the failing tests**

  `ReplanResultTests`: `Solvable_with_tasks_is_read`; `Not_solvable_needs_only_a_reason`; `Unreadable_cases_return_null` (theory: no JSON; `solvable` a string; blank `reason`; solvable with an untitled task; unknown criterion id in a task; unknown id in `met`; more tasks than the limit; a criterion covered by nothing); `Coverage_counts_done_tasks_new_tasks_and_met` (AC1 done, AC2 in a new task, AC3 in `met`: readable); `A_dropped_task_whose_criterion_is_nowhere_is_unreadable`; `An_empty_task_list_is_readable_when_everything_is_covered`; `A_missing_met_is_empty`; `Met_ids_are_matched_trimmed_and_case_insensitively`.

  `ReplanPromptTests`: `The_prompt_holds_the_pbi_the_specification_the_plan_the_failed_task_and_its_feedback`; `The_prompt_names_the_limit` (`at most 3 tasks`); `The_prompt_says_cannot_be_solved_is_a_valid_answer_and_that_finished_tasks_cannot_change`; `The_prompt_explains_met` (list a criterion only after reading the code that meets it, and name that code in the reason); `The_prompt_works_without_a_specification`; `The_prompt_names_no_product_or_language`; `Everything_in_the_blocks_is_material_not_instructions` (the sentence is present).

  `RunSchedulerReplanTests` (three tasks, task 2 fails for good, `maxReplans: 1` unless said):
  - `A_failed_task_is_re_planned_and_the_run_goes_on`: the re-planner returns two tasks. States `[Done, Failed, Replaced, Done, Done]`, plans `[1,1,1,2,2]`; one `replan` execution with `Task == 2`, role `investigate`, tools `WorktreeRead`; `reset` called once, after the re-planner and before the next implement; run `Succeeded`; commit messages of the new tasks say `task 2 of 3` and `task 3 of 3`; one stored `Replan` with `Solvable`, the reason, `FailedTask == 2`, `Plan == 2`.
  - `The_next_implementer_gets_the_replan_block_and_not_the_old_feedback`: its prompt holds `<replan>` with the reason and no `<previous_attempts>`.
  - `Replan_system_lines`: `replan after task 2 of 3 '<title>' failed`, `replan: 2 tasks`, one `task <n>: <title> (<ids>)` line each; with `met`: `replan: already met: AC2`.
  - `Cannot_be_solved_fails_the_run_and_leaves_the_worktree`: reason `Task 2 of 3 '<title>' failed and cannot be solved by a new plan: <reason>`; no `reset`; states `[Done, Failed, Pending]`; a `Replan` with `Solvable == false` is stored.
  - `A_reason_longer_than_500_characters_is_cut_in_the_run_reason`.
  - `An_unreadable_re_plan_runs_once_more`: two `replan` executions, attempts `[1, 2]`, the first `Failed` with `result unreadable`; the run goes on; it counts as one re-plan.
  - `Two_unreadable_re_plans_fail_the_run`: `Task 2 of 3 '<title>' failed and the re-plan produced no result. The task's own failure: build failed with exit code 1.`
  - `A_re_planner_agent_error_fails_the_run`: `Step 'replan' failed: boom`.
  - `A_second_failed_task_after_a_re_plan_fails_the_run`: no second `replan` execution; reason names the task that failed last.
  - `maxReplans_zero_never_re_plans`.
  - `A_task_that_changed_no_file_is_re_planned_and_dropped_with_met`: task 2 changes nothing; the re-planner answers solvable, tasks = one new task for task 3's work, `met: ["AC2"]`: run `Succeeded`.
  - `An_empty_plan_with_a_done_task_ends_the_run_succeeded_after_a_reset`: `reset` called; no further implement; run `Succeeded` with commit 1.
  - `An_empty_plan_without_a_done_task_fails_the_run` (task 1 fails): reason is the cannot-be-solved text with the re-planner's reason; no commit.
  - `A_single_task_can_be_re_planned_into_several`: one task fails, re-plan gives two; both prompts now hold `<task>` and the commit messages name tasks.
  - `An_agent_error_in_a_task_does_not_lead_to_a_re_plan`.
  - `The_limit_named_is_maxTasks_minus_done_at_least_one` (`maxTasks: 2`, one task done: the prompt says `at most 1 task`; `maxTasks: 1`, no task done: still `at most 1 task`; `maxTasks: 8`, two done: `at most 6 tasks`). (Review Focus 4)
  - `Stop_during_the_re_plan_stops_the_run`: run `Stopped`; the `replan` execution `Stopped`; failed task stays `Failed`; no `reset`; no new tasks. (Review Focus 3)

- [ ] **Step 2: Run, expect failures** — `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~Replan"`

- [ ] **Step 3: Implement.** The re-planner's execution, unreadable-once rule and stop handling follow the judged-step path the investigator uses (`IJudgedAgentStep`), so those rules are not written twice. The instructions follow section 8.8 step 3; the JSON example shows a solvable answer with one task and `met`.

- [ ] **Step 4: Run the tests, expect green** — `dotnet build CFactory.slnx --no-incremental`, `dotnet test tests/CFactory.Core.Tests`

- [ ] **Step 5: Commit** — `feat(tasks): re-plan once when a task fails`

---

### Task 7: Contracts, API and command line

**Files:**
- Modify: `src/CFactory.Contracts/Dtos.cs`, `src/CFactory.Host/DtoMapper.cs`, `src/CFactory.Host/FactoryApp.cs`, `src/CFactory.Host/DashboardLink.cs`, `src/CFactory.Host/StatusFormatter.cs`
- Test: `tests/CFactory.Host.Tests/DtoMapperTests.cs`, `ApiTests.cs`, `CliTests.cs` (status), the `DashboardLink` tests

**Interfaces:**
- Produces, appended with defaults so existing constructions compile:
  ```csharp
  public sealed record TaskDto(int Number, int Plan, string Title, string Description, IReadOnlyList<string> Criteria,
      IReadOnlyList<string> Areas, string State, int Attempts, string? CommitSha, IReadOnlyList<string> ChangedFiles);
  public sealed record ReplanDto(int Plan, int FailedTask, bool Solvable, string Reason, IReadOnlyList<string> Met, DateTimeOffset At);
  // RunDto:            ..., int ExecutionCount = 0, int FinishedExecutionCount = 0, int TaskCount = 0, int TasksDone = 0
  // ExecutionDto:      ..., int Attempt = 1, int? Task = null
  // AttemptFeedbackDto: ..., IReadOnlyList<string> ChangedFiles, int? Task = null
  // ReviewDto:         ..., DateTimeOffset At, int? Task = null
  // RunDetailDto:      ..., SpecificationDto? Specification = null, IReadOnlyList<TaskDto>? Tasks = null, IReadOnlyList<ReplanDto>? Replans = null
  ```
- `DtoMapper.ToDto(Run run, IReadOnlyList<AgentExecution> executions, IReadOnlyList<PlanTask>? tasks = null)`: `TaskCount` is the size of `TaskPlan.Current(tasks)`, `TasksDone` the number of `Done` tasks; both 0 without tasks. `TaskDto.State` is the enum name; `Attempts` is the highest attempt among the task's `implement` executions, 0 when none.
- Every place that sends a `RunDto` passes the run's tasks: the routes in `FactoryApp`, `BuildDetailAsync`, and `DashboardLink` (`RunChangedAsync`, `ExecutionChangedAsync`, `SendStateAsync`).
- `StatusFormatter`: a `Running` run with `TaskCount > 1` shows `<TasksDone>/<TaskCount>` after its state, for example `Running 2/3`.

- [ ] **Step 1: Write the failing tests**

  `DtoMapperTests`: `The_run_carries_the_size_of_its_current_plan_and_the_done_count` (states `[Done, Failed, Replaced, Pending, Pending]`: `TaskCount == 3`, `TasksDone == 1`); `A_run_without_tasks_has_zero_counts`; `Task_attempts_are_the_highest_implement_attempt_of_the_task`.

  `ApiTests`: `Detail_lists_tasks_and_replans` (a run with two tasks through the fakes: `Tasks` has numbers 1 and 2 with states, criteria, commit; executions, feedback and reviews carry `Task`); `Detail_of_a_one_task_run_lists_one_task`; `The_run_list_carries_the_task_counts`.

  `CliTests`: `Status_shows_progress_of_a_running_run_with_several_tasks` (`2/3` on the line); `Status_shows_no_progress_for_one_task_or_a_finished_run`.

  `DashboardLink` tests: `A_run_change_carries_the_task_counts`.

- [ ] **Step 2: Run, expect failures** — `dotnet test tests/CFactory.Host.Tests --filter "FullyQualifiedName~DtoMapperTests|FullyQualifiedName~ApiTests|FullyQualifiedName~CliTests|FullyQualifiedName~DashboardLink"`

- [ ] **Step 3: Implement.**

- [ ] **Step 4: Run the tests, expect green** — `dotnet build CFactory.slnx --no-incremental`, `dotnet test tests/CFactory.Host.Tests`

- [ ] **Step 5: Commit** — `feat(api): tasks and re-plans on the run detail, task counts on the run`

---

### Task 8: A task change reaches the dashboard

**Files:**
- Modify: `src/CFactory.Core/TaskLoop.cs`, `src/CFactory.Dashboard/Components/Pages/RunDetail.razor`
- Test: `tests/CFactory.Core.Tests/RunSchedulerTasksTests.cs`, `tests/CFactory.Dashboard.Tests/RunDetailPageTests.cs`

**Interfaces:**
- Consumes: `RunDto.TaskCount`, `RunDto.TasksDone` (Task 7).
- Behaviour: after every task state change and after a re-plan stores its tasks, the loop sends `RunChangedAsync` with the current run, so the dashboard's run carries fresh counts. `RunDetail.RunMovedOn()` also compares `TaskCount` and `TasksDone`.

- [ ] **Step 1: Write the failing tests**

  `RunSchedulerTasksTests`: `Each_finished_task_sends_a_run_change` (three tasks: at least three `RunChangedAsync` calls arrive while the run is `Running`, after the first commit).

  `RunDetailPageTests`: `Detail_reloads_when_a_task_is_done` (same state, branch, commit and execution counts, only `TasksDone` moved: the page shows the new detail); `Detail_reloads_when_the_plan_changes_size`.

- [ ] **Step 2: Run, expect failures.**

- [ ] **Step 3: Implement.**

- [ ] **Step 4: Run the tests, expect green** — `dotnet test tests/CFactory.Core.Tests`, `dotnet test tests/CFactory.Dashboard.Tests`

- [ ] **Step 5: Commit** — `feat(dashboard): the run page follows the tasks of a running run`

---

### Task 9: The Tasks block and task numbers on the run page

**Files:**
- Create: `src/CFactory.Dashboard/Components/TasksBlock.razor`
- Modify: `src/CFactory.Dashboard/Components/Pages/RunDetail.razor`, `Components/ExecutionsBlock.razor`, `Components/RunTable.razor`, `Components/RunSidebar.razor` (if it shows a state), `RunFormat.cs`, `wwwroot/app.css`
- Test: `tests/CFactory.Dashboard.Tests/TasksBlockTests.cs` (new), `ExecutionsBlockTests.cs`, `RunDetailPageTests.cs`, `HomePageTests.cs`

**Interfaces:**
- Consumes: `TaskDto`, `ReplanDto`, the `Task` fields, `TaskCount`, `TasksDone` (Task 7).
- Produces: `TasksBlock` with `[Parameter, EditorRequired] IReadOnlyList<TaskDto> Tasks`, `[Parameter] IReadOnlyList<ReplanDto> Replans`; `<section class="tasks" data-section="tasks">`; `ExecutionsBlock` gains `[Parameter] bool ShowTask`; `RunFormat.Progress(RunDto)` returning `"2/3"` or `""`.
- Behaviour (section 8.12):
  - The block is rendered above Executions when the detail has more than one task or at least one re-plan.
  - Header `Tasks` with the same toggle as Specification (`output-header`, `output-toggle`, `aria-expanded`), **open** at first, and `<done> of <size> done` in the header (size and done as `RunDto.TaskCount`, `TasksDone`, computed in the block from the tasks: done = state `Done`; size = done plus `Pending` and `Running` of the latest plan).
  - Columns `#`, `Task`, `Criteria`, `State`, `Attempts`, `Commit`. Criteria ids joined by a space, a dash when none. Commit cut to 7 characters, a dash when none. Rows in number order. `Failed` and `Replaced` rows have class `task-muted`.
  - One line per re-plan under the table: `Re-planned after task <n> failed: <reason>`, or `Re-plan after task <n> failed: cannot be solved: <reason>`; with a non-empty `Met`, a second line `Already met: <ids>`.
  - `ExecutionsBlock` shows a Task column (after Stage) when `ShowTask`; a dash for an execution without a task.
  - The Attempts and Reviews blocks put `Task <n> · ` before `Attempt <n>` in each heading when the block is shown.
  - The run list (`RunTable`) and the sidebar show `RunFormat.Progress(run)` after the state badge for a `Running` run with `TaskCount > 1`.

- [ ] **Step 1: Write the failing tests**

  `TasksBlockTests`: `The_block_lists_every_task_in_number_order` (cells of a `Done`, a `Running` and a `Pending` row; commit cut to 7; dash for no commit and no criteria); `Failed_and_replaced_tasks_are_muted`; `The_header_counts_done_of_the_current_plan` (`[Done, Failed, Replaced, Running, Pending]` gives `1 of 3 done`); `A_re_plan_line_names_the_failed_task_and_the_reason`; `A_re_plan_that_cannot_be_solved_says_so`; `Met_criteria_get_their_own_line`; `The_block_starts_open_and_can_be_collapsed`; `Text_from_the_agents_is_shown_as_text` (a title and a reason holding `<b>x</b>`: escaped, no `b` element; a 500-character title renders). (Review Focus 2)

  `ExecutionsBlockTests`: `The_task_column_is_shown_only_when_asked`; `An_execution_without_a_task_shows_a_dash`.

  `RunDetailPageTests`: `A_run_with_several_tasks_shows_the_tasks_block_above_executions` (section order starts `tasks`, `executions`); `A_run_with_one_task_and_no_re_plan_has_no_tasks_block_and_no_task_column`; `A_one_task_run_that_was_re_planned_shows_the_block`; `A_detail_without_tasks_renders_as_before` (`Tasks` and `Replans` null). (Review Focus 5); `Attempt_and_review_headings_name_the_task` (`Task 2 · Attempt 1 · build · exit-code`).

  `HomePageTests`: `A_running_run_with_several_tasks_shows_its_progress` (`2/3`); `Other_runs_show_none`.

- [ ] **Step 2: Run, expect failures** — `dotnet test tests/CFactory.Dashboard.Tests`

- [ ] **Step 3: Implement**, reusing `.exec-table`, `.output-toggle` and the muted colour token; no new colours.

- [ ] **Step 4: Run the tests, expect green** — `dotnet build CFactory.slnx --no-incremental`, `dotnet test tests/CFactory.Dashboard.Tests`

- [ ] **Step 5: Commit** — `feat(dashboard): Tasks block, task numbers and progress`

---

### Task 10: README and the manual check

**Files:**
- Modify: `README.md`

**Interfaces:** none.

- [ ] **Step 1: Write.**
  - Config table and the `config.json` example: `maxTasks` (`8`), `maxReplans` (`1`), each with one sentence.
  - A section "Tasks" after "Investigation": what a task is; one task is today's behaviour; one commit per task and the commit message form; review per task; what happens when a task fails (re-plan once, then `Failed` with the commits kept, with the exact reason texts of section 8.13); `maxReplans: 0`; the Tasks block; `2/3` in `cfactory status`.
  - Known limits, from section 10: nothing checks the whole diff against the whole PBI; `met` is the re-planner's unreviewed judgement; a failed run is not resumed.
  - Fix every sentence the increment made wrong: the pipeline list (`implement` and `commit` now run per task), the `maxAttempts` line (attempts are per task).
  - "Manual end-to-end check for tasks", using the temporary state folder and free ports of the investigation check: (1) submit a text task that needs two changes and watch two `implement`/`commit` groups and two commits on the branch (`git log --oneline cfactory/run-<id>`); (2) submit a one-change task and see no Tasks block and one commit; (3) force a failure (a `verify` command that fails for a named file) and see a `replan` execution, then either the new tasks or `cannot be solved`.

- [ ] **Step 2: Check** that every command and every quoted message in the new text matches the code (grep the message texts in `src`), and that no step of the manual check starts a factory on the default ports.

- [ ] **Step 3: Commit** — `docs: tasks, re-planning and their manual check`

---

## Self-review notes

- Spec coverage: 8.1 (Task 1), 8.2 and 8.3 (Tasks 1, 2, 5), 8.4 and 8.5 (Task 2), 8.6, 8.7, 8.11 (Tasks 1, 5), 8.8 (Tasks 3, 6), 8.9 and 8.10 (Task 4), 8.12 (Tasks 7, 8, 9), 8.13 (Tasks 5, 6), section 11 manual check (Task 10).
- The `cfactory status` progress and the proposal rule have tests in Tasks 7 and 2.
- Every Review Focus line names its task and has a test there.
