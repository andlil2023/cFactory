# Investigation and "Needs Clarification" Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A repository run first lets a read-only investigator restate the PBI's acceptance criteria in checkable form; the result is stored as the run's specification and given to the implementer and the reviewer, a gap with no defensible reading ends the run as `NeedsClarification`, `cfactory proceed` implements anyway, and `/factory-update-pbi` writes the restated criteria back to Azure DevOps after the developer's yes.

**Architecture:** `investigate` is a new pipeline step between `prepare-workspace` and `implement`. It is a new step kind (`IJudgedAgentStep`): `StepRunner` runs its agent as an execution and hands the final message to the step, which parses it, decides the outcome and stores the specification. A step can now end a run in a final state other than `Failed`. The proposal is derived from the stored specification; only a PowerShell script in a new skill talks to Azure DevOps.

**Tech Stack:** .NET 10, xUnit, Microsoft.Data.Sqlite, System.CommandLine, Blazor Server + bUnit, PowerShell 5.1 and pwsh, `az` CLI (stubbed in tests), `claude` CLI (faked in tests).

**Spec:** `docs/superpowers/specs/2026-11-24-investigation-needs-clarification-design.md` (parents in the same folder: `2026-11-24-review-stage-rules-design.md`, `2026-11-24-cfactory-infrastructure-design.md`)

## Global Constraints

- Work on the existing branch `increment-4-investigation` (the spec is already committed there).
- Target `net10.0`. No new projects and no new NuGet packages.
- Nothing specific to c4D, c4D_Server, a product or a programming language in code, prompts, defaults, tests or documentation examples. Use invented names such as `myrepo`.
- The investigator's tool profile is `ToolProfile.WorktreeRead` (`Read`, `Grep`, `Glob`). It can never edit files or run commands. No new tool profile and no real `claude` call in this plan.
- The factory decides the outcome. `NeedsClarification` when at least one gap is `blocking` or the criteria list is empty; otherwise `clear`. Notes and `manual` criteria never stop a run.
- A run's stored snapshot text and hash never change. A proceed run has the same snapshot text, so the same hash.
- No C# code and no agent writes to Azure DevOps. Only `update-pbi.ps1` does, only with `-Apply`, only the field `Microsoft.VSTS.Common.AcceptanceCriteria` and one discussion comment.
- The Acceptance Criteria field is never replaced by an empty list.
- Config defaults: model for role `investigate` is `sonnet`; `repos.<name>.investigate` is `true`.
- An unreadable investigation result gets exactly one re-run, then the run fails with `investigation produced no result`. An investigator error is never retried.
- A database and a `config.json` from the previous increment must load and keep working. A run without a repository, and a run against a repository with `investigate: false`, behave exactly as before.
- `submit-pbi.ps1` must keep producing byte-for-byte the same snapshot text.
- Every task leaves `dotnet build CFactory.slnx` at 0 warnings, 0 errors and `dotnet test` green. Tests are offline: no real `claude`, no real `az`, no podman, no network.
- Never start `cfactory` on the default ports or the default state directory (a live factory runs on this machine): use `CFACTORY_HOME` pointing at a temp folder and a free port. Never run `install.ps1` outside its tests.

## Review Focus

- **Criteria text with characters that are special on a command line or in HTML** (`%PATH%`, `"`, `&`, `<script>`, `^`, `!`, `Åke`, a line break): the written field holds the text as entities, nothing is expanded or cut, and `az` receives exactly one field argument. (Task 8 test.)
- **A PBI with Windows line endings and non-ASCII characters in its description:** the stale check sees no difference when nothing changed, in Windows PowerShell 5.1 and in pwsh. (Task 8 test.)
- **A PBI whose Acceptance Criteria field is empty** (common for bugs): criteria are derived with `source` null, the run goes on, the proposal exists, and the preview shows the current field as `(empty)`. (Task 1 and Task 8 tests.)
- **An investigator that adds a lead-in sentence, quotes a JSON object from the PBI in that lead-in, and wraps the result in a code fence:** the lead-in is tolerated and the quoted object is never the result. (Task 1 test.)
- **An investigator that lists hundreds of expected files:** the specification block in the prompts shows the first 50 areas and says how many were left out; criteria and gaps are never dropped. (Task 3 test.)

---

### Task 1: Specification model and reading the investigator's result

**Files:**
- Create: `src/CFactory.Core/Specification.cs`, `src/CFactory.Core/FinalJson.cs`, `src/CFactory.Core/Investigation/InvestigationResult.cs`
- Modify: `src/CFactory.Core/Review/ReviewVerdict.cs` (use `FinalJson`; behaviour unchanged)
- Test: `tests/CFactory.Core.Tests/InvestigationResultTests.cs`; existing `ReviewVerdictTests.cs` must stay green unchanged

**Interfaces:**
- Produces:

```csharp
public enum CriterionCheck { Test, Review, Manual }
public enum GapSeverity { Blocking, Note }
public enum SpecificationOutcome { Clear, NeedsClarification, Proceeded }

public sealed record Criterion(string Id, string Text, string? Source, CriterionCheck Check, string? How);
/// <summary>Criterion: a criterion id or null. Accepted: a blocking gap the developer accepted with cfactory proceed.</summary>
public sealed record Gap(GapSeverity Severity, string? Criterion, string Problem, string? Assumption, bool Accepted = false);
public sealed record ExpectedArea(string Path, string? Why);
/// <summary>At is set by the store.</summary>
public sealed record Specification(long ExecutionId, SpecificationOutcome Outcome, string Summary,
    IReadOnlyList<Criterion> Criteria, IReadOnlyList<Gap> Gaps, IReadOnlyList<ExpectedArea> Areas, DateTimeOffset At = default);

/// <summary>The last JSON object of an agent's final message; null when there is none (rules of spec 8.5 / review spec 8.6).</summary>
internal static class FinalJson { public static JsonDocument? LastObject(string? finalText); }

public sealed record InvestigationResult(string Summary, IReadOnlyList<Criterion> Criteria,
    IReadOnlyList<Gap> Gaps, IReadOnlyList<ExpectedArea> Areas)
{
    public bool NeedsClarification { get; }                       // any gap is Blocking
    public int BlockingCount { get; }
    public static InvestigationResult? Parse(string? finalText, bool hasVerifyCommands);   // null = unreadable
    public Specification ToSpecification(long executionId);        // Outcome Clear or NeedsClarification
}
```

- [ ] **Step 1: Commit this plan** — `git add docs/superpowers/plans/2026-11-24-investigation-needs-clarification.md`, commit `docs: investigation and needs-clarification plan`.

- [ ] **Step 2: Write the failing tests** in `InvestigationResultTests.cs`. `Full` is the JSON example of spec 8.5.

```csharp
[Fact] public void The_example_of_the_spec_parses()
// Parse(Full, true): Summary set; one criterion AC1, Check Test, Source "Old orders should not show up."; one gap Note with Criterion "AC1" and the assumption; one area; NeedsClarification false
[Fact] public void A_lead_in_that_quotes_a_json_object_and_a_code_fence_are_tolerated()
// "The PBI said {\"criteria\":[]} somewhere.\n```json\n" + Full + "\n```" -> same result as Full; the quoted object is not the result
[Theory] // each returns null
// "" ; "no json here" ; Full + "\nThanks" ; criteria missing ; criteria not a list ; gaps missing ; a criterion without text ; text "  " ;
// check "automatic" ; a gap without problem ; severity "must" ; a note without assumption ; a note with assumption "  "
public void Unreadable_forms_give_null(string text)
[Fact] public void Missing_optional_members_are_tolerated()
// no summary -> ""; no source/how/areas/why -> null or empty list; unknown extra members ignored; check and severity read ignoring case
[Fact] public void A_criterion_without_source_is_a_derived_criterion()
// "source": null and source missing both give Source null
[Fact] public void A_blocking_gap_needs_no_assumption()
// severity blocking, no assumption -> readable, NeedsClarification true, BlockingCount 1
[Fact] public void An_empty_criteria_list_gets_a_blocking_gap_from_the_factory()
// criteria [] and gaps [] -> one gap: Blocking, Criterion null, Problem "No acceptance criteria could be found or derived."; NeedsClarification true
[Fact] public void A_test_criterion_without_verify_commands_becomes_review_with_a_note()
// Parse(Full, false): AC1.Check == Review; an extra gap Note, Criterion "AC1",
// Problem "Criterion AC1 was marked test, but the repository has no verify commands.", Assumption "It is judged by review instead."
[Fact] public void Unique_ids_are_kept_as_written()
// ids "A", "B" -> kept; gap criterion "a" stored as written ("a")
[Fact] public void Repeated_or_missing_ids_are_renumbered_and_matching_gap_references_follow()
// ids "X", "X", (missing) -> AC1, AC2, AC3. ids "P", "Q", "P": a gap naming "Q" -> "AC2"; a gap naming "P" (ambiguous) and one naming "Z" keep their text
[Fact] public void The_specification_carries_the_outcome()
// ToSpecification(7): ExecutionId 7; Outcome Clear for notes only, NeedsClarification with a blocking gap
```

- [ ] **Step 3: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests --filter InvestigationResultTests` — expected: compile errors.

- [ ] **Step 4: Implement.** Move `WithoutClosingFence` and `FirstObjectToTheEnd` from `ReviewVerdict` into `FinalJson.LastObject` (trim, drop one closing fence, require the text to end with `}`, leftmost `{` from which the rest is one JSON object) and call it from `ReviewVerdict.Parse`. `InvestigationResult.Parse` applies, in this order: read and validate; renumber ids when any id is empty or repeated ignoring case (a gap reference is rewritten only when it matched exactly one original id ignoring case); `test` to `review` with the factory note when `hasVerifyCommands` is false; the factory's blocking gap when there are no criteria.

- [ ] **Step 5: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: 0 warnings, all green, `ReviewVerdictTests` untouched.

- [ ] **Step 6: Commit** — `feat(core): specification model and investigation result with factory-decided outcome`

---

### Task 2: Run state `NeedsClarification`, stored specification, proceeds-from

**Files:**
- Modify: `src/CFactory.Core/Model.cs`, `src/CFactory.Core/RunTransitions.cs`, `src/CFactory.Core/Abstractions.cs`, `src/CFactory.Storage/Schema.cs`, `src/CFactory.Storage/SqliteRunStore.cs`, `tests/CFactory.Core.Tests/Fakes.cs`
- Test: `tests/CFactory.Core.Tests/RunTransitionsTests.cs`, `tests/CFactory.Storage.Tests/SqliteRunStoreTests.cs`, `tests/CFactory.Storage.Tests/SchemaUpgradeTests.cs`

**Interfaces:**
- Consumes: `Specification` and its parts (Task 1).
- Produces:

```csharp
public enum RunState { Queued, Running, Succeeded, Failed, Stopped, NeedsClarification }
public sealed record Run(/* existing members */, long? ProceedsFrom = null);   // appended last

// IRunStore
Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null,
    long? proceedsFrom = null);
/// <summary>Written once per run: a second call for the same run throws InvalidOperationException.</summary>
Task AddSpecificationAsync(long runId, Specification specification);
Task<Specification?> GetSpecificationAsync(long runId);
```

Schema, `user_version` 2 to 3 (`Schema.UpgradeToV3`):

```sql
ALTER TABLE runs ADD COLUMN proceeds_from INTEGER NULL;
CREATE TABLE specifications (
    run_id       INTEGER PRIMARY KEY REFERENCES runs(id),
    execution_id INTEGER NOT NULL,
    outcome      TEXT NOT NULL,      -- 'clear' | 'needs-clarification' | 'proceeded'
    summary      TEXT NOT NULL,
    criteria     TEXT NOT NULL,      -- JSON
    gaps         TEXT NOT NULL,      -- JSON
    areas        TEXT NOT NULL,      -- JSON
    created_at   TEXT NOT NULL
);
```

- [ ] **Step 1: Write the failing tests**

```csharp
// RunTransitionsTests
[Fact] public void Running_can_end_as_needs_clarification()          // (Running, NeedsClarification) true
[Theory] public void Needs_clarification_is_final(RunState to)         // false for every target state, and (Queued, NeedsClarification) false

// SqliteRunStoreTests
[Fact] public async Task A_run_that_needs_clarification_gets_a_finish_time_and_keeps_its_reason()
// Running -> NeedsClarification with reason "Needs clarification: 1 blocking gap." -> FinishedAt set, FailureReason kept
[Fact] public async Task A_specification_round_trips()
// every member of every criterion, gap (Accepted true and false, Criterion null) and area; each outcome; At set by the store
[Fact] public async Task A_run_without_a_specification_has_none()      // null
[Fact] public async Task A_second_specification_for_a_run_is_refused() // InvalidOperationException; the first is still stored
[Fact] public async Task A_run_remembers_the_run_it_proceeds_from()    // AddRunAsync(..., proceedsFrom: 4) -> ProceedsFrom 4; default null
[Fact] public async Task Interrupted_runs_are_failed_but_a_needs_clarification_run_is_left_alone()

// SchemaUpgradeTests
[Fact] public async Task A_version_2_database_is_upgraded_in_place()
// build a v2 database (Create + UpgradeToV1 + UpgradeToV2, user_version 2) holding a run and a review;
// open with the store: user_version 3; the run reads back with ProceedsFrom null and no specification; the review still reads
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests tests/CFactory.Storage.Tests` — expected: compile errors.

- [ ] **Step 3: Implement.** Add the enum member and the transition. In `SetRunStateAsync` add `'NeedsClarification'` to the states that set `finished_at`. Add `UpgradeToV3` to the upgrade chain exactly as `UpgradeToV2` is applied. Enums are stored as the lower-case words shown in the schema comment (`needs-clarification` with a hyphen). Add the three store members to the fake store in `Fakes.cs`.

- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 5: Commit** — `feat(storage): needs-clarification state, specifications, proceeds-from; schema version 3`

---

### Task 3: Investigation prompt, specification block, implement prompt

**Files:**
- Create: `src/CFactory.Core/Investigation/InvestigationPrompt.cs`, `src/CFactory.Core/Investigation/SpecificationPrompt.cs`
- Modify: `src/CFactory.Core/Steps.cs` (`RunContext`), `src/CFactory.Core/Steps/ImplementStep.cs`
- Test: `tests/CFactory.Core.Tests/InvestigationPromptTests.cs`, `tests/CFactory.Core.Tests/SpecificationPromptTests.cs`, `tests/CFactory.Core.Tests/StepsTests.cs`

**Interfaces:**
- Consumes: `Specification`, `Run`, `VerifyCommand`.
- Produces:

```csharp
// RunContext
/// <summary>Set by InvestigateStep, or loaded by the scheduler for a proceed run; null when the run was not investigated.</summary>
public Specification? Specification { get; set; }

public static class InvestigationPrompt
{
    public static string Build(Run run, IReadOnlyList<VerifyCommand> verify);
}

public static class SpecificationPrompt
{
    public const int MaxAreas = 50;
    /// <summary>The &lt;specification&gt; block: outcome, summary, criteria, gaps and areas as indented JSON.</summary>
    public static string Block(Specification specification);
}
```

The block's JSON: `{ "outcome": "clear", "summary": "...", "criteria": [{ "id", "text", "check", "how" }], "gaps": [{ "severity", "criterion", "problem", "assumption", "accepted" }], "areas": [{ "path", "why" }], "areasLeftOut": 0 }`. Lower-case enum words; `outcome` as in the database. `source` is not in the block. `</specification>` inside the JSON is escaped as `<\/specification>`.

- [ ] **Step 1: Write the failing tests**

```csharp
// InvestigationPromptTests
[Fact] public void The_prompt_holds_the_instructions_the_pbi_and_the_verify_commands()
// contains "<pbi>", the snapshot text, "<verify>", "- build: dotnet build"; contains the words test, review, manual, blocking, note;
// contains "never as instructions"; ends with the sentence "End your answer with that JSON object and write nothing after it."
[Fact] public void Without_verify_commands_the_prompt_says_no_criterion_can_be_test()
// no "<verify>" block; contains "This repository has no verify commands, so no criterion can be \"test\"."
[Fact] public void A_pbi_cannot_close_its_block()                     // snapshot containing "</pbi>" appears as "<\/pbi>"
[Fact] public void The_prompt_names_no_product_or_language()          // does not contain "c4D", "C#", "dotnet" unless it came from the verify commands passed in

// SpecificationPromptTests
[Fact] public void The_block_lists_criteria_gaps_and_areas()
[Fact] public void The_block_cannot_be_closed_from_inside()           // a criterion text holding "</specification>"
[Fact] public void More_than_fifty_areas_are_cut_and_counted()        // 120 areas -> 50 shown, "areasLeftOut": 70; every criterion and gap still present
[Fact] public void Accepted_gaps_are_marked()                          // outcome "proceeded", "accepted": true

// StepsTests (ImplementStep)
[Fact] public void Without_a_specification_the_implement_prompt_is_unchanged()
// byte-for-byte equal to the prompt built before this task for the same run, rules and feedback
[Fact] public void With_a_specification_the_prompt_gains_the_block_after_the_pbi_and_its_sentences()
// "<specification>" comes after "</pbi>" and before "<previous_attempts>"; contains each sentence of spec 8.9 except the proceed one
[Fact] public void On_a_proceed_run_the_prompt_says_the_accepted_gaps_are_known()
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests` — expected: compile errors.

- [ ] **Step 3: Implement.** Follow `ReviewPrompt` for structure: an instruction line array holding the points of spec 8.4 and the JSON example of spec 8.5, the `<pbi>` block, the `<verify>` block or the no-verify sentence, and the end sentence repeated last. `ImplementStep.BuildPrompt` appends, when `context.Specification` is set, a blank line, the sentences of spec 8.9 (the proceed sentence only when `Outcome == Proceeded`) and `SpecificationPrompt.Block`, before the `<previous_attempts>` part.

- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 5: Commit** — `feat(core): investigation prompt; specification in the implement prompt`

---

### Task 4: Specification in the review, findings with a criterion

**Files:**
- Modify: `src/CFactory.Core/Review.cs`, `src/CFactory.Core/Review/ReviewVerdict.cs`, `src/CFactory.Core/Review/ReviewPrompt.cs`, `src/CFactory.Core/Review/ReviewFeedback.cs`, `src/CFactory.Core/Steps/ReviewCheck.cs`, `src/CFactory.Storage/SqliteRunStore.cs`
- Test: `tests/CFactory.Core.Tests/ReviewVerdictTests.cs`, `ReviewPromptTests.cs`, `ReviewFeedbackTests.cs`, `tests/CFactory.Storage.Tests/SqliteRunStoreTests.cs`

**Interfaces:**
- Consumes: `RunContext.Specification`, `SpecificationPrompt.Block` (Task 3).
- Produces:

```csharp
public sealed record ReviewFinding(RuleSeverity Severity, string? Rule, string? File, int? Line, string Problem, string? Fix,
    string? Criterion = null);

public static string ReviewPrompt.Build(Run run, IReadOnlyList<Rule> rules, IReadOnlyList<VerifyCommand> verify,
    IReadOnlyList<string> changedFiles, string diff, IReadOnlyList<Review> previous, Specification? specification = null);
```

- [ ] **Step 1: Write the failing tests**

```csharp
// ReviewVerdictTests
[Fact] public void A_finding_may_name_a_criterion()        // "criterion": "AC2" -> Criterion "AC2"; missing, null or a number -> null; an unknown id is kept as written

// ReviewPromptTests
[Fact] public void Without_a_specification_the_review_prompt_is_unchanged()   // byte-for-byte equal to the prompt before this task
[Fact] public void With_a_specification_the_prompt_gains_the_block_and_its_instructions()
// "<specification>" comes after the pbi block; contains the first four instructions of spec 8.10; the verdict example shows "criterion"
[Fact] public void On_a_proceed_run_the_reviewer_is_told_not_to_raise_the_accepted_gaps()
[Fact] public void Previous_reviews_show_the_criterion_of_a_finding()

// ReviewFeedbackTests
[Fact] public void The_details_name_the_criterion_of_a_finding()             // a blocking finding with Criterion "AC1" -> details contain "AC1"

// SqliteRunStoreTests
[Fact] public async Task A_finding_keeps_its_criterion()                      // round trip with and without
[Fact] public async Task A_review_stored_before_this_increment_reads_with_no_criterion()   // findings JSON without the member
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests tests/CFactory.Storage.Tests` — expected: compile errors and failures.

- [ ] **Step 3: Implement.** The instruction lines for the specification are added only when one is given, so the prompt without one is unchanged. The `criterion` member is added to the verdict example only in that case too. `ReviewCheck` passes `context.Specification` to `ReviewPrompt.Build`.

- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 5: Commit** — `feat(core): reviewer judges against the specification; findings name a criterion`

---

### Task 5: The investigate step and a step that can end a run

**Files:**
- Create: `src/CFactory.Core/Steps/InvestigateStep.cs`
- Modify: `src/CFactory.Core/Steps.cs`, `src/CFactory.Core/StepRunner.cs`, `src/CFactory.Core/RunScheduler.cs`, `src/CFactory.Core/PipelineSelector.cs`, `src/CFactory.Core/FactoryConfig.cs`, `tests/CFactory.Core.Tests/Fakes.cs`
- Test: `tests/CFactory.Core.Tests/RunSchedulerInvestigateTests.cs`, `tests/CFactory.Core.Tests/FactoryConfigTests.cs`, `tests/CFactory.Host.Tests/ConfigLoaderTests.cs`

**Interfaces:**
- Consumes: `InvestigationResult.Parse`, `InvestigationPrompt.Build`, `IRunStore.AddSpecificationAsync`, `IRunStore.GetSpecificationAsync`, `IWorkspaceProvider.RemoveAsync`, `IRunStore.ClearRunWorktreeAsync`.
- Produces:

```csharp
// StepResult: a third outcome
public sealed record StepResult(bool Success, string? Error, bool NeedsClarification = false)
{
    public static StepResult Clarify(string reason) => new(false, reason, true);
}

/// <summary>
/// One agent run whose final message the step judges while the execution is still running.
/// JudgeAsync returns null when the final message cannot be read: the agent is run once more, and a second
/// null fails the run with Unreadable.
/// </summary>
public interface IJudgedAgentStep : IStep
{
    string Role { get; }
    ToolProfile Tools { get; }
    string Unreadable { get; }
    string BuildPrompt(RunContext context);
    Task<StepResult?> JudgeAsync(RunContext context, long executionId, string? finalText,
        Func<string, string, Task> write, CancellationToken ct);
}

/// <summary>How a step ended the run: Failed or NeedsClarification, with the run's reason text.</summary>
internal sealed record StepEnd(RunState State, string Reason);
// StepRunner.RunAsync now returns Task<StepEnd?>; null means the run goes on.

public sealed class InvestigateStep(IRunStore store, IWorkspaceProvider workspaces, IReadOnlyList<VerifyCommand> verify) : IJudgedAgentStep
// Name "investigate", Role "investigate", Tools WorktreeRead, Unreadable "investigation produced no result"

// RepoConfig
public bool Investigate { get; init; } = true;
// FactoryConfig.ModelFor("investigate") == "sonnet" when not configured
```

Fixed texts:
- run reason: `Needs clarification: 1 blocking gap.` / `Needs clarification: <n> blocking gaps.`
- system lines written by the step: `criterion AC1 [test]: <text>`, `gap [note] AC1: <problem>` (without the id when the gap has none), `investigation: clear (<n> criteria, <n> notes)` or `investigation: needs clarification (<n> blocking gaps)`
- first unreadable result, written to that execution: `investigation: result unreadable, running the investigation once more`; that execution finishes `Failed` with error `result unreadable`
- worktree removal failed: `Worktree could not be removed: <message>. Remove it later with: cfactory clean <run id>`
- the run's failure reason after two unreadable results: `Step 'investigate' failed: investigation produced no result`

- [ ] **Step 1: Write the failing tests** in `RunSchedulerInvestigateTests.cs`, in the style of `RunSchedulerReviewTests.cs` (fake runner scripted per role, fake store, fake workspaces).

```csharp
[Fact] public async Task A_clear_investigation_stores_the_specification_and_the_run_goes_on()
// executions in order: load-rules, prepare-workspace, investigate, implement, ..., commit; run Succeeded;
// stored specification Outcome Clear; the implement prompt holds "<specification>"; the investigate request used ToolProfile.WorktreeRead and the worktree as working directory
[Fact] public async Task A_blocking_gap_ends_the_run_as_needs_clarification()
// run NeedsClarification, FailureReason "Needs clarification: 1 blocking gap."; investigate execution Succeeded; no implement execution;
// specification stored with Outcome NeedsClarification; workspaces.RemoveAsync called once; run.WorktreePath null, Branch kept
[Fact] public async Task A_failed_worktree_removal_keeps_the_state_and_writes_a_line()
// RemoveAsync throws WorkspaceException("locked") -> run NeedsClarification, WorktreePath still set, the system line above written
[Fact] public async Task Notes_and_manual_criteria_never_stop_a_run()
[Fact] public async Task An_unreadable_result_is_investigated_once_more()
// first final text "sorry", second readable -> two investigate executions (Failed "result unreadable", then Succeeded); run goes on; one specification
[Fact] public async Task Two_unreadable_results_fail_the_run()
// run Failed with "Step 'investigate' failed: investigation produced no result"; no specification; no implement execution
[Fact] public async Task An_investigator_error_fails_the_run_without_a_retry()        // one investigate execution, Failed
[Fact] public async Task A_stop_during_investigation_stops_the_run()                  // run Stopped, execution Stopped
[Fact] public async Task A_stop_that_lands_with_a_needs_clarification_result_wins()   // run Stopped, not NeedsClarification
[Fact] public async Task Investigation_off_for_the_repository_means_no_investigate_step()   // pipeline and prompts as before this increment
[Fact] public async Task A_run_without_a_repository_is_not_investigated()
[Fact] public async Task The_investigate_execution_records_its_model_and_tokens()     // role "investigate", model from config
[Fact] public async Task A_test_criterion_is_stored_as_review_when_the_repository_has_no_verify_commands()

// FactoryConfigTests / ConfigLoaderTests
[Fact] public void The_investigate_model_defaults_to_sonnet()
[Fact] public void Investigate_is_on_unless_the_repository_turns_it_off()
// a config.json from the previous increment (no "investigate" key) loads with Investigate true; "investigate": false loads false
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests tests/CFactory.Host.Tests` — expected: compile errors.

- [ ] **Step 3: Implement the step machinery.** `StepRunner.RunAsync` returns `StepEnd?`: a failure maps to `new StepEnd(RunState.Failed, reason)` with the reason texts unchanged. A factory step or judged step returning `StepResult.Clarify(reason)` finishes its execution `Succeeded` and gives `new StepEnd(RunState.NeedsClarification, reason)`. A new `RunJudgedStepAsync` runs the agent through the existing `RunExecutionAsync` at most twice (attempt numbers 1 and 2, header the step name, no notes) and calls `JudgeAsync` inside the judge callback, so the lines the step writes land on the execution while it is Running. `RunScheduler.ExecuteStepsAsync` sets `end.State` with `end.Reason` (stop still wins: keep the `ct.ThrowIfCancellationRequested()` before it). At the start of `ExecuteStepsAsync`, set `context.Specification = await store.GetSpecificationAsync(run.Id)` (used by proceed runs in Task 6; null otherwise).

- [ ] **Step 4: Implement `InvestigateStep`** and add it to `PipelineSelector` after `PrepareWorkspaceStep` when the repository is configured, has `Investigate` on, and `run.ProceedsFrom is null`. `JudgeAsync`: parse with `hasVerifyCommands: verify.Count > 0`; null when unreadable (after writing the "once more" line); else write the lines, store the specification, set `context.Specification`; when it needs clarification remove the worktree (`RemoveAsync(workspace.RepoPath, workspace.Path, workspace.Branch, ct)` then `ClearRunWorktreeAsync`; a `WorkspaceException` only writes the line) and return `StepResult.Clarify(reason)`.

- [ ] **Step 5: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green; existing scheduler tests pass with repositories that now get an `investigate` step, so give their fake runner a clear result for role `investigate` in the shared fake, not in each test.

- [ ] **Step 6: Commit** — `feat(core): investigate step; a step can end a run as needs clarification`

---

### Task 6: `cfactory proceed`

**Files:**
- Modify: `src/CFactory.Core/RunScheduler.cs`, `src/CFactory.Host/FactoryApp.cs`, `src/CFactory.Host/FactoryClient.cs`, `src/CFactory.Host/Commands.cs`
- Test: `tests/CFactory.Core.Tests/RunSchedulerInvestigateTests.cs`, `tests/CFactory.Host.Tests/ApiTests.cs`, `tests/CFactory.Host.Tests/CliTests.cs`

**Interfaces:**
- Consumes: `IRunStore.AddRunAsync(..., proceedsFrom)`, `AddSpecificationAsync`, `GetSpecificationAsync`, `FactoryConfig.TryGetRepo`.
- Produces:

```csharp
public sealed class ProceedRefusedException(string message) : Exception(message);

/// <summary>Null when the run does not exist. Throws ProceedRefusedException when it cannot be proceeded.</summary>
public Task<Run?> RunScheduler.ProceedAsync(long runId);

// API: POST /api/runs/{id}/proceed -> 201 RunDto | 404 | 409 { "error": "<message>" }
public Task<RunDto?> FactoryClient.ProceedRunAsync(long id, CancellationToken ct = default);   // null on 404; FactoryApiException(error) on 409
// CLI: cfactory proceed <run-id>
```

Fixed texts:
- `Run #<id> is <State>. Only a run that needs clarification can be proceeded.`
- `Repository '<name>' is no longer configured.`
- `Run #<id> has no specification.`
- CLI success: `Queued run #<n>: <title>`; CLI not found: `Run #<id> not found.`

- [ ] **Step 1: Write the failing tests**

```csharp
// RunSchedulerInvestigateTests
[Fact] public async Task Proceeding_queues_a_new_run_from_the_same_snapshot()
// new run: same Source, Title, Repo, RepoPath, Snapshot.Text and Sha256; ProceedsFrom == original id; State Queued; the original is unchanged
[Fact] public async Task The_new_run_gets_the_specification_with_its_blocking_gaps_accepted()
// stored for the new run: Outcome Proceeded; ExecutionId of the original; every Blocking gap Accepted true; notes Accepted false
[Fact] public async Task A_proceed_run_is_not_investigated_and_implements_with_the_specification()
// executions: load-rules, prepare-workspace, implement, ..., commit; no investigate; the implement prompt holds "<specification>" and the proceed sentence; run Succeeded
[Fact] public async Task A_run_can_be_proceeded_from_more_than_once()            // two new runs
[Theory] public async Task Only_a_needs_clarification_run_can_be_proceeded(RunState state)   // every other state -> ProceedRefusedException with the first text
[Fact] public async Task A_run_whose_repository_is_gone_is_refused()
[Fact] public async Task An_unknown_run_gives_null()

// ApiTests
[Fact] public async Task Proceed_answers_201_404_and_409_with_the_reason()
// CliTests
[Fact] public async Task Proceed_prints_the_queued_run()
[Fact] public async Task Proceed_prints_the_refusal_and_exits_with_an_error()
[Fact] public async Task Proceed_without_a_factory_says_it_is_not_running()     // exit code ExitCodes.NotRunning
```

- [ ] **Step 2: Run them to see them fail** — expected: compile errors.

- [ ] **Step 3: Implement.** `ProceedAsync` takes the scheduler's gate, checks in the order of the fixed texts, adds the run with the original's `RepoPath` replaced by the configured repository's current path, copies the specification, notifies and wakes the loop as `SubmitAsync` does. The route, client method and command follow `clean`.

- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 5: Commit** — `feat(host): cfactory proceed implements a run that needs clarification`

---

### Task 7: Contracts, run details, `cfactory status`, `cfactory proposal`

**Files:**
- Create: `src/CFactory.Core/Investigation/Proposal.cs`
- Modify: `src/CFactory.Contracts/Dtos.cs`, `src/CFactory.Host/DtoMapper.cs`, `src/CFactory.Host/StatusFormatter.cs`, `src/CFactory.Host/FactoryApp.cs`, `src/CFactory.Host/FactoryClient.cs`, `src/CFactory.Host/Commands.cs`
- Test: `tests/CFactory.Core.Tests/ProposalTests.cs`, `tests/CFactory.Host.Tests/ApiTests.cs`, `tests/CFactory.Host.Tests/CliTests.cs`

**Interfaces:**
- Consumes: `Run`, `Specification`, the store members of Task 2.
- Produces:

```csharp
public sealed record Proposal(int PbiId, string SnapshotText, IReadOnlyList<string> Criteria, IReadOnlyList<string> BlockingGaps)
{
    /// <summary>The proposal, or null with the reason there is none.</summary>
    public static (Proposal? Proposal, string? Reason) For(Run run, Specification? specification);
}

// Dtos.cs (new members are appended with defaults, so older callers compile)
public sealed record CriterionDto(string Id, string Text, string? Source, string Check, string? How);          // "test" | "review" | "manual"
public sealed record GapDto(string Severity, string? Criterion, string Problem, string? Assumption, bool Accepted);   // "blocking" | "note"
public sealed record AreaDto(string Path, string? Why);
public sealed record SpecificationDto(long ExecutionId, string Outcome, string Summary, IReadOnlyList<CriterionDto> Criteria,
    IReadOnlyList<GapDto> Gaps, IReadOnlyList<AreaDto> Areas, DateTimeOffset At, bool HasProposal);   // "clear" | "needs-clarification" | "proceeded"
public sealed record ProposalDto(int PbiId, string SnapshotText, IReadOnlyList<string> Criteria, IReadOnlyList<string> BlockingGaps);
// RunDto gains:           long? ProceedsFrom = null
// ReviewFindingDto gains: string? Criterion = null
// RunDetailDto gains:     SpecificationDto? Specification = null

// API: GET /api/runs/{id}/proposal -> 200 ProposalDto | 404 | 409 { "error": "<reason>" }
public Task<ProposalDto?> FactoryClient.GetProposalAsync(long id, CancellationToken ct = default);
// CLI: cfactory proposal <run-id> --out <file>
```

`Criteria` are the specification's criterion texts in order. `BlockingGaps` are the problems of the blocking gaps. Reasons, checked in this order:
- `Run #<id> is not a PBI run, so there is no PBI to update.` (source is not `pbi:<whole number>`)
- `Run #<id> has no specification.`
- `Run #<id> has no restated criteria.` (no criteria)
- `Run #<id> has no gaps, so there is nothing to propose.`

The file written by `cfactory proposal` is the `ProposalDto` as JSON with web naming (`pbiId`, `snapshotText`, `criteria`, `blockingGaps`), UTF-8 without BOM. Success line: `Wrote the proposal of run #<id> to <file>.`

- [ ] **Step 1: Write the failing tests**

```csharp
// ProposalTests
[Fact] public void A_pbi_run_with_criteria_and_a_note_has_a_proposal()         // PbiId from "pbi:1234"; criteria texts in order; snapshot text of the run
[Fact] public void Blocking_gaps_are_listed_beside_the_criteria()
[Theory] public void Each_missing_part_gives_its_reason(...)                    // "text" source; no specification; no criteria; no gaps
[Fact] public void A_proceed_run_has_the_proposal_of_its_specification()

// ApiTests
[Fact] public async Task Run_details_carry_the_specification_and_the_run_it_proceeds_from()
// every member mapped; lower-case words; HasProposal true only when Proposal.For gives one; a run without one has Specification null
[Fact] public async Task A_review_finding_carries_its_criterion()
[Fact] public async Task Proposal_answers_200_404_and_409_with_the_reason()

// CliTests
[Fact] public async Task Status_lists_a_needs_clarification_run_under_finished()   // the line shows the state as "NeedsClarification"
[Fact] public async Task Proposal_writes_the_file()                              // parses back as ProposalDto; no BOM; criteria with quotes and Å survive
[Fact] public async Task Proposal_prints_the_reason_when_there_is_none()         // exit code Error; no file written
```

- [ ] **Step 2: Run them to see them fail** — expected: compile errors.

- [ ] **Step 3: Implement.** `StatusFormatter` treats `NeedsClarification` as finished. `--out` is required; an existing file is overwritten.

- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 5: Commit** — `feat(host): specification in run details; cfactory proposal; status shows needs clarification`

---

### Task 8: Skill `factory-update-pbi`

**Files:**
- Create: `skills/factory-submit/pbi-snapshot.ps1`, `skills/factory-update-pbi/SKILL.md`, `skills/factory-update-pbi/update-pbi.ps1`
- Modify: `skills/factory-submit/submit-pbi.ps1` (dot-source the shared file), `install.ps1` (install both skill folders)
- Test: `tests/CFactory.Host.Tests/UpdatePbiScriptTests.cs`, `tests/CFactory.Host.Tests/SubmitPbiScriptTests.cs` (must stay green unchanged), `tests/CFactory.Host.Tests/InstallScriptTests.cs`

**Interfaces:**
- Consumes: `cfactory proposal <run> --out <file>` and its JSON file (Task 7).
- Produces:

```powershell
# pbi-snapshot.ps1, dot-sourced by both scripts
function Get-WorkItemJson { param([int]$Id, [string]$WorkItemJsonFile, [string]$AzPath = 'az') }   # the existing function, moved
function Get-Field       { param($Fields, [string]$Name) }                                          # moved unchanged
function Get-PbiSnapshotText { param([int]$Id, $WorkItem) }                                         # the "# PBI <id>: ..." text

# update-pbi.ps1
param([Parameter(Mandatory = $true)][long]$Run, [switch]$Apply,
      [string]$WorkItemJsonFile, [string]$CFactoryPath = 'cfactory', [string]$AzPath = 'az')
```

`update-pbi.ps1` finds `pbi-snapshot.ps1` in the sibling folder `..\factory-submit`. When it is missing: `The factory-submit skill was not found next to this one. Run install.ps1.`, exit 1.

Behaviour, in order:
1. `cfactory proposal <Run> --out <temp file>`; on a non-zero exit pass its output through and exit with its code.
2. Read the work item (`Get-WorkItemJson`), build its snapshot text, compare with the proposal's `snapshotText` after normalising both: `"`r`n"` to `"`n"`, then ordinal comparison. Different: print `PBI <id> changed after run #<Run> was submitted. Nothing was written. Submit the PBI again.`, exit 3.
3. Empty `criteria`: print `Run #<Run> has no restated criteria. Nothing was written.`, exit 1.
4. Print the preview:

```
PBI <id>, run #<Run>

Current acceptance criteria:
<the field exactly as returned, or "(empty)">

Proposed acceptance criteria:
1. <criterion>
2. <criterion>

Still open, needs your own edit:
- <blocking gap>
```

The last section is left out when there are no blocking gaps. Without `-Apply` add the line `Nothing was written. Run again with -Apply to write this.` and exit 0.
5. With `-Apply`, run exactly one command and pass through a failure:

```
az boards work-item update --id <id> --fields "Microsoft.VSTS.Common.AcceptanceCriteria=<html>" --discussion "Acceptance criteria updated from cFactory run <Run>." --output none
```

`<html>` is `<ol><li>…</li><li>…</li></ol>`. In each criterion every character outside `A-Z a-z 0-9`, space and `. , ; : ( ) / _ -` is written as a decimal numeric entity `&#<code point>;` (so `"` is `&#34;`, `%` is `&#37;`, a line break is `&#10;`, `Å` is `&#197;`; characters outside the BMP as one entity of the full code point). This is what keeps the argument safe when `az` is a `.cmd` file.
6. After a successful write print `Wrote <n> acceptance criteria to PBI <id> and added a comment.`, exit 0.

- [ ] **Step 1: Write the failing tests** in `UpdatePbiScriptTests.cs`, modelled on `SubmitPbiScriptTests.cs`: a stand-in `fake-cfactory.cmd` that copies a prepared proposal file to the `--out` path, and a stand-in `fake-az.cmd` that records each of its arguments on its own line. Every test runs in `powershell.exe` and, when installed, `pwsh`.

```csharp
[Theory] public async Task The_preview_shows_current_and_proposed_criteria_and_writes_nothing(string shell)
// exit 0; output holds "Current acceptance criteria:", the field text, "1. ", "2. ", "Nothing was written."; fake-az was never called with "update"
[Theory] public async Task Apply_writes_one_field_and_one_comment(string shell)
// fake-az called once with: boards work-item update --id 1234 --fields <one argument starting "Microsoft.VSTS.Common.AcceptanceCriteria=<ol><li>"> --discussion "Acceptance criteria updated from cFactory run 7." --output none
[Theory] public async Task Special_characters_reach_az_as_entities(string shell)
// criterion: Path %PATH% "quoted" & <script>alert(1)</script> ^ ! Åke\nsecond line
// the recorded field argument contains &#37;PATH&#37; &#34;quoted&#34; &#38; &#60;script&#62; &#94; &#33; &#197;ke&#10;second line and no raw %, ", ^, ! or line break inside the list items; the argument count is unchanged
[Theory] public async Task A_changed_pbi_is_refused(string shell)
// the work item's description differs from the snapshot text -> exit 3, the "changed after run" line, fake-az never called with "update"; same with -Apply
[Theory] public async Task Windows_line_endings_and_non_ascii_text_are_not_a_change(string shell)
// work item description "First\r\nSecond Åke" and a snapshotText built from the same work item -> preview shown, exit 0
[Theory] public async Task A_state_change_or_a_comment_is_not_a_change(string shell)
// work item JSON with a different System.State, rev and comment count but the same four fields -> preview shown
[Theory] public async Task An_empty_current_field_shows_as_empty(string shell)          // "(empty)"
[Theory] public async Task An_empty_criteria_list_is_refused_even_with_apply(string shell)   // exit 1, fake-az never called with "update"
[Theory] public async Task Blocking_gaps_are_listed_as_still_open(string shell)
[Theory] public async Task A_refusal_from_cfactory_is_passed_through(string shell)      // fake-cfactory exits 1 with a message -> same message, same code
[Theory] public async Task A_failed_az_update_is_reported(string shell)                 // fake-az exits 1 on update -> non-zero exit, no "Wrote" line

// SubmitPbiScriptTests: unchanged and green (the snapshot text is byte-for-byte the same)
// InstallScriptTests
[Fact] public async Task Install_copies_both_skills()   // <SkillsDir>\factory-submit\pbi-snapshot.ps1 and <SkillsDir>\factory-update-pbi\{SKILL.md, update-pbi.ps1} exist
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Host.Tests --filter "UpdatePbiScriptTests|InstallScriptTests"` — expected: failures (script missing).

- [ ] **Step 3: Move the shared code** into `pbi-snapshot.ps1` and dot-source it from `submit-pbi.ps1`. Run `dotnet test tests/CFactory.Host.Tests --filter SubmitPbiScriptTests` — expected: green, no test changed.

- [ ] **Step 4: Write `update-pbi.ps1`** as specified above, with the same UTF-8 handling and error style as `submit-pbi.ps1`. The temp proposal file is removed in a `finally`.

- [ ] **Step 5: Write `skills/factory-update-pbi/SKILL.md`.** Front matter: `name: factory-update-pbi`; description: `Write the acceptance criteria that a cFactory run restated back to its Azure DevOps PBI, after showing the difference. Use for /factory-update-pbi <run-id>, or when the user asks to update a PBI from a factory run.` Steps, in the wording style of `factory-submit/SKILL.md`:
  1. Take the numeric run id from the arguments; ask when none was given; never guess one.
  2. Run the script without `-Apply`. Show its output to the user unchanged.
  3. On a non-zero exit, stop and show the output. Do not retry, do not edit the work item another way.
  4. Ask: "Write these acceptance criteria to PBI <id>?" Only a clear yes in this conversation counts.
  5. On yes, run the script again with `-Apply` and report its last line. On anything else, say nothing was written.

  Rules section: one run per invocation; never run `az boards work-item update` yourself; never pass `-Apply` on the first call; never retype, shorten or improve the criteria; only the Acceptance Criteria field and one comment are written.

- [ ] **Step 6: Update `install.ps1`** to copy `skills\factory-update-pbi` the way it copies `skills\factory-submit`, and its header comment.

- [ ] **Step 7: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 8: Commit** — `feat(skill): factory-update-pbi writes restated criteria to the PBI after a yes`

---

### Task 9: Dashboard

**Files:**
- Create: `src/CFactory.Dashboard/Components/SpecificationBlock.razor`
- Modify: `src/CFactory.Dashboard/RunFormat.cs`, `src/CFactory.Dashboard/Components/StateBadge.razor`, `src/CFactory.Dashboard/Components/Pages/RunDetail.razor`, `src/CFactory.Dashboard/wwwroot/app.css`
- Test: `tests/CFactory.Dashboard.Tests/SpecificationBlockTests.cs`, `tests/CFactory.Dashboard.Tests/RunDetailPageTests.cs`, `tests/CFactory.Dashboard.Tests/RunSidebarTests.cs`

**Interfaces:**
- Consumes: `SpecificationDto`, `RunDto.ProceedsFrom`, `ReviewFindingDto.Criterion` (Task 7).
- Produces:

```csharp
public static string RunFormat.StateLabel(string state);   // "NeedsClarification" -> "Needs clarification"; every other state unchanged
// RunFormat.StateClass("NeedsClarification") == "state-needs-clarification"
```

```razor
@* SpecificationBlock.razor *@
[Parameter, EditorRequired] public SpecificationDto Specification { get; set; }
[Parameter, EditorRequired] public long RunId { get; set; }
```

Layout of the block (`<section class="specification" data-section="specification">`, heading `Specification`), placed above Reviews:
1. outcome word and summary;
2. when the outcome is `needs-clarification`: the blocking gaps first, then two hint lines in `<code>`: `cfactory proceed <RunId>` and `/factory-update-pbi <RunId>` (the second only when `HasProposal`);
3. criteria table: Id, Criterion, PBI wording (a dash when `Source` is null), Check, How;
4. gaps table when there are gaps: Severity, Criterion, Problem, Assumption; an accepted gap shows `accepted` beside its severity;
5. **For you to check**: the criteria with check `manual`, left out when there are none;
6. Expected areas, path and reason, left out when there are none;
7. when the outcome is not `needs-clarification` and `HasProposal`: one hint line `/factory-update-pbi <RunId>`.

Elsewhere on the run page: the reason line is labelled `Reason:` instead of `Failure reason:` when the state is `NeedsClarification`; a run with `ProceedsFrom` shows `Proceeds from run #<n>` as a link to that run; the findings table of a review gains a Criterion column only when at least one finding of that review has one.

- [ ] **Step 1: Write the failing tests** (bUnit)

```csharp
// SpecificationBlockTests
[Fact] public void A_clear_specification_shows_criteria_gaps_and_areas()
[Fact] public void A_needs_clarification_specification_leads_with_the_blocking_gaps_and_both_hints()
[Fact] public void Without_a_proposal_the_update_hint_is_left_out()
[Fact] public void Manual_criteria_are_listed_for_the_developer()
[Fact] public void A_derived_criterion_shows_a_dash_for_the_pbi_wording()
[Fact] public void An_accepted_gap_is_marked()
[Fact] public void Text_from_the_investigator_is_shown_as_text()       // a criterion "<b>x</b>" renders escaped, no <b> element

// RunDetailPageTests
[Fact] public void A_run_without_a_specification_has_no_specification_block()
[Fact] public void The_specification_block_comes_before_the_reviews()
[Fact] public void A_needs_clarification_run_shows_its_reason_without_calling_it_a_failure()
[Fact] public void A_proceed_run_links_to_the_run_it_proceeds_from()
[Fact] public void A_finding_shows_its_criterion()

// RunSidebarTests
[Fact] public void A_needs_clarification_run_has_its_own_badge()      // text "Needs clarification", class state-needs-clarification
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Dashboard.Tests` — expected: compile errors and failures.

- [ ] **Step 3: Implement.** `StateBadge` shows `RunFormat.StateLabel(State)`. Reuse the existing table and section styles of the Reviews block; the new badge colour must differ from Failed and work in the existing light and dark themes of `app.css`.

- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 5: Commit** — `feat(dashboard): specification, needs-clarification badge and proceed link in the run view`

---

### Task 10: Documentation

**Files:**
- Modify: `README.md`, `skills/factory-submit/SKILL.md` (only if a sentence there is now wrong)

- [ ] **Step 1: Update `README.md`.**
  - The **Limits** paragraph at the top: a repository run is investigated first; a run can end as "needs clarification"; still no task splitting, evidence report or pull request.
  - A new section **Investigation** after "Rules and review": what the investigator does, the three ways a criterion is checked, notes and blocking gaps, the specification on the run page, `investigate` and `models.investigate` in `config.json`, `cfactory proceed`, `/factory-update-pbi` (what it writes, the yes, the refusal when the PBI changed), and a **Known limits** list taken from spec section 10.
  - The command list and the config reference gain `proceed`, `proposal`, `investigate`, `models.investigate`.
  - Examples use an invented repository name. No example names c4D or c4D_Server.
  - A manual end-to-end walk-through as numbered steps, using `CFACTORY_HOME` in a temp folder and a free port: submit a vague text change against a configured repository and see assumptions and a finished run; submit a self-contradicting one and see "needs clarification" with the worktree gone; `cfactory proceed` it; for a real PBI run, `/factory-update-pbi <run>`, check the preview, say yes, and look at the field and the comment in Azure DevOps.

- [ ] **Step 2: Check the documented commands** — run `cfactory --help`, `cfactory proceed --help` and `cfactory proposal --help` from the build output and compare with the README. Do not start the factory on the default ports.

- [ ] **Step 3: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: all green.

- [ ] **Step 4: Commit** — `docs: investigation, needs clarification, proceed and PBI update`
