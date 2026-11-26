# cFactory: review panel in the final verification

Date: 2026-11-26
Status: approved by the user 2026-11-26
Builds on: `docs/superpowers/specs/2026-11-24-review-stage-rules-design.md` (per-task review, `FinalReviewStep`),
the Pause/Resume work of run 29 (`RunState.Paused`, `RunScheduler.ResumeAsync`).

## 1. Intent and why

Today a run ends with one final reviewer (`FinalReviewStep`). It judges the whole branch against the
specification's acceptance criteria. Nothing looks at the change from other angles: code quality, test coverage,
edge cases, or the UI. The developer still has to do those reviews by hand.

This change replaces the single final reviewer with a **review panel**. The panel has several reviewers, and each
one has a single focus. Each reviewer:

- runs in its own fresh Claude session;
- uses its own model;
- returns a visible **pass** or **fail**.

When a reviewer fails, the run waits for the developer. The developer picks which findings go back to the
implementer for a fix round, or accepts the run as it is. Every reviewer's output, from every round, is part of
the run's evidence report.

A UI reviewer is part of the panel from the start. In this version it reads code only. Later it will start the
application and produce screenshots as proof (section 10).

## 2. Goals

At the end of this change a developer can:

1. Define reviewers in `config.json`, each with a name, a model, a focus prompt and an on/off switch, and choose
   per repository which reviewers run.
2. Edit a reviewer's focus prompt as a markdown file, without rebuilding the factory.
3. See every reviewer of a round run in parallel, each as its own execution on the dashboard, with its own model
   and token count.
4. See per reviewer, per round: pass, fail or error, the summary, and every finding with severity, file, line,
   problem and suggested fix.
5. When at least one reviewer fails, find the run in the state **Review failed**, with commits and worktree
   kept and without blocking other runs.
6. Pick findings and send them back: one fix task runs, then the reviewers that failed run again.
7. Accept the run with findings still open, with a note. The acceptance is recorded in the evidence.
8. See the panel results in the dashboard evidence block, in `cfactory status`, and as a summary table in the pull
   request description.

## 3. Non-goals

- No reviewers after each task. The per-task `ReviewCheck` stays as it is and is the only per-task review.
- No automatic fix rounds. `mode` exists in the config with the single value `manual` (section 4.1). `auto` comes
  later, when the factory is more reliable.
- No UI reviewer that runs the application, no screenshots and no stored attachments (section 10).
- No new review content for specific repositories beyond the shipped default focus prompts.
- No change to how the per-task review, rules or verify commands work.

## 4. Anti-goals

The change is a failure, even if it technically works, when:

- a reviewer's own `"approved"` decides the outcome. The factory decides from the findings, as today;
- one reviewer's broken output (unreadable JSON) silently counts as a pass;
- a run in Review failed blocks the queue, or holds an active-run slot, while it waits for the developer;
- the evidence shows only the last round, so the developer cannot see what was found and dismissed earlier;
- a fix round can loop for ever.

## 5. Constraints

- Agents run through the Claude CLI on the developer's subscription (`ClaudeAgentRunner`). Parallel reviewers
  use the same account and can hit the usage limit. The existing usage-limit pause must still work during the
  panel.
- The PR description is capped at 4000 characters (`PullRequestDescription.cs`).
- SQLite schema changes go through the numbered migrations in `CFactory.Storage/Schema.cs`.
- Today `RepoConfig.Review = false` turns off the per-task review and the final review. It must still turn off
  both.

## 6. Approaches considered

When the review fails, the run has to continue later. The codebase already does this in two ways, and they
gave two approaches.

1. **The same run waits, then continues (chosen).** A new `RunState.ReviewFailed`. Sending findings back moves
   the run to Running. The pipeline continues: the task loop finds one new Pending fix task, then the panel runs
   again. Accepting moves the run to Succeeded. One run id holds every round, so the evidence report and
   `cfactory pr` keep working on one run. The cost: new state transitions, and the worktree stays reserved
   while the run waits. This follows the Pause/Resume pattern of run 29.
2. **A new run per fix round.** The failed run ends, and `cfactory fix <run>` creates a new run with
   `FixesFrom = N` on the same branch. The state machine stays simple, but the evidence is spread over several
   runs and the PR must come from the last run. Rejected: the developer wants all reviewer output in one evidence
   report.

Also decided in the conversation:

- **When the panel runs:** only at the end, on the full branch diff. Per-task reviewers would multiply sessions
  (up to 8 tasks × 3 attempts × N reviewers) and would judge coverage too early (tests often arrive in a later
  task).
- **Who decides the fix round:** the developer (manual), with `mode` kept in the config for a later `auto`.

## 7. Design

### 7.1 Reviewer definitions

`FactoryConfig` gets a top-level list:

```json
"reviewers": [
  { "name": "acceptance",    "model": "sonnet", "enabled": true },
  { "name": "code-quality",  "model": "sonnet", "enabled": true },
  { "name": "test-coverage", "model": "sonnet", "enabled": true },
  { "name": "edge-cases",    "model": "opus",   "enabled": true },
  { "name": "ui",            "model": "sonnet", "enabled": false, "promptFile": "ui.md" }
],
"maxReviewRounds": 3
```

Per reviewer:

| Field | Meaning |
|---|---|
| `name` | Unique (ignoring case), `[a-z0-9-]+`. It is used in step names, the CLI and the evidence. |
| `model` | Optional. When missing, `ModelFor("review")`. |
| `promptFile` | Optional. A markdown file with the focus text, relative to the reviewers folder (7.2). When missing, a built-in reviewer uses its embedded default prompt. A custom reviewer without a file is a config error. |
| `enabled` | Default `true`. |
| `mode` | Default `manual`, and the only accepted value. Any other value is a config error, so `auto` can be added later without changing the config shape. |

`RepoConfig` gets `reviewers`: an optional list of reviewer names. When it is missing, every enabled reviewer
runs for that repository. When it is present, exactly those reviewers run (they must exist; a disabled one stays
off). `RepoConfig.Review = false` turns off the panel and the per-task review, as today.

When `config.json` has no `reviewers` list, the panel is the single reviewer `acceptance`. This keeps the current
behaviour for existing installations.

`maxReviewRounds` (default 3, at least 1) is how many panel rounds one run may have. *(Builder's call by the
designer: the user asked for "no endless loop" but named no number.)*

The built-in names are `acceptance`, `code-quality`, `test-coverage`, `edge-cases` and `ui`. Each has an
embedded default focus prompt.

### 7.2 Focus prompts

The reviewers folder is `ReviewersPath` from the config when it is set, else `<state directory>\reviewers`, next
to `rules`. This mirrors `ResolveRules`. A file overrides the embedded default for a built-in reviewer.

The factory builds each reviewer's prompt from two parts:

- **The common frame**, which is the same for every reviewer:
  - the run and PBI;
  - the specification and its criteria;
  - the tasks;
  - the full diff from base;
  - the applicable review rules (`Rules.ForReview`);
  - the verify results;
  - the output contract (7.4).

  It reuses what `FinalReviewStep.ShouldRunAsync` gathers today.
- **The focus**: the reviewer's markdown text. It says what to look at and what not to report. For example,
  "do not report style; another reviewer does that".

From round 2 on, the frame also contains:

- the findings that were sent back in the previous round;
- the findings that were dismissed, so the reviewer does not raise them again unless the fix made them worse.

### 7.3 The panel step

`ReviewPanelStep` replaces `FinalReviewStep` in `PipelineSelector`. It is added when the repository has review on.

One run of the step is one **round**. The round number is 1 plus the number of earlier rounds stored for the run.

- **Which reviewers run in a round:**
  - Round 1: every reviewer configured for the repository (7.1).
  - Round 2 and later: only the reviewers that had at least one item sent back in the previous round (a finding,
    an unmet criterion or an error; see 7.7). A reviewer that failed but whose blocking items the developer all
    dismissed is **not** run again. It counts as **passed by decision**. *(The user's choice.)*
  - A reviewer that is run again judges fresh. If it raises a dismissed finding again, that finding blocks again.
    The factory does no fuzzy matching of findings.
  - Exception for `acceptance`: it runs again in every round in which a fix task ran, because a fix can break
    criteria that were met before. The criteria the developer dismissed are excluded from its verdict. This is an
    exact match on the criterion id, not a fuzzy match. *(The designer's call.)*
  - `acceptance` is skipped when the specification has no criteria, as today, and it then counts as a pass.
- **How a round runs:**
  - The selected reviewers run in parallel. Each one is its own execution, with step name `review:<name>` and role
    `review`.
  - Each one uses tool profile `WorktreeRead` and its own model.
- **Verdict:**
  - A reviewer **passes** when its verdict has no `Must` finding.
  - For `acceptance`, every criterion must also be met, as `FinalReviewVerdict.Approved` requires today.
  - The agent's own `"approved"` is ignored.
- **Unreadable output:** a reviewer whose output is unreadable gets one more session, as the judged-step path does
  today. A second unreadable output, or an agent error, gives that reviewer the status **error**. Error blocks like
  a fail: it is shown, and the developer can send it back (which reruns that reviewer) or accept.
- **Usage limit:** when one reviewer hits the usage limit, the factory starts no new reviewer. The reviewers
  already running finish and store their verdicts. Then the run pauses as today. On resume, the round continues:
  only reviewers without a stored verdict for this round run. *(The designer's call.)*
- **Outcome:**
  - Every reviewer passed, or passed by decision: the step succeeds, and the run ends Succeeded.
  - Any reviewer failed or errored: the step ends the run in `ReviewFailed` with the reason
    `review panel round N: <names> failed`.

### 7.4 Output contract

Every reviewer except `acceptance` ends with a JSON object:
`{ "summary": "...", "findings": [ { "severity", "rule", "file", "line", "problem", "fix" } ] }`.
Findings use the existing `ReviewFinding` shape and parser (`ReviewVerdict.ReadFinding`).

`acceptance` keeps the `FinalReviewVerdict` contract, which also has `criteria`.

### 7.5 Storage

The existing `reviews` table gets these nullable columns (new migration):

- `reviewer`: the reviewer's name. Null for a per-task review.
- `round`: the panel round number. Null for a per-task review.
- `model`: the model used.
- `status`: `pass`, `fail` or `error`.

An `error` reviewer gets a row with empty findings and the error as its summary.

A new table, `review_decisions`, has one row per developer decision:

- run id;
- round;
- action: `send-back` or `accept`;
- the selected finding references, as JSON;
- the note;
- the time.

There are three kinds of item references:

- a finding: `<review id>:<index in its findings list>`;
- an unmet acceptance criterion: `<review id>:criterion:<criterion id>`;
- a reviewer that errored: `<review id>:error`.

Old `reviews` rows from before this change have a null `reviewer` and a null `round`. The evidence shows a whole-run
one (`Task` null) as `acceptance`, round 1. *(The designer's call.)*

### 7.6 Run state

New `RunState.ReviewFailed`. New transitions:

| From | To | Cause |
|---|---|---|
| Running | ReviewFailed | The panel failed. |
| ReviewFailed | Queued | Send back. |
| ReviewFailed | Succeeded | Accept. |
| ReviewFailed | Stopped | Stop. |

A ReviewFailed run:

- keeps its branch, commits and worktree;
- does not count against `maxActiveRuns`;
- does not block other runs, unlike `Paused`;
- stays ReviewFailed when the factory restarts;
- is a "waiting for you" state, not a finished one. It does not set `finished_at`. Lists and `cfactory status` show
  it with the active runs, marked as needing the developer. Accept and stop set `finished_at`. *(The designer's
  call.)*

Send back moves the run to **Queued**, not to Running. The scheduler starts it like any queued run, so it respects
`maxActiveRuns` and the rule that no agent starts while a run is Paused. Re-entering the pipeline is safe:
`InvestigateStep` skips when a specification exists, `PrepareWorkspaceStep` reuses the worktree, and the task loop
picks only Pending tasks. *(The designer's call.)*

### 7.7 Send back (fix round)

Send back works from three places:

- API: `POST /runs/{id}/fix` with `{ "findings": ["<ref>", ...], "note": "..." }`;
- CLI: `cfactory fix <run> [--all] [--finding <ref>]... [--note "..."]`;
- the dashboard (7.9).

Send back is refused in these cases:

- the run is not ReviewFailed;
- the round is already `maxReviewRounds`. Then only accept or stop is offered;
- the selection is empty. Dismissing everything is what Accept is for.

Every blocking item of the last round that is not selected is recorded as **dismissed** in the decision.

On send back, the factory:

1. stores the decision;
2. if the selection holds at least one finding or criterion, appends one Pending task to the current plan, titled
   `Fix review findings (round N)`. Its prompt holds the selected findings and criteria and the note. It has the
   run's criteria and goes through `ImplementStep` with its checks (verify commands, per-task `ReviewCheck`), then
   `CommitStep`. If the selection holds only `error` references ("rerun this reviewer"), no fix task is added;
3. moves the run to Queued (7.6). When it starts, the task loop runs only the fix task (if any), then the panel
   runs round N+1 (7.3).

**A fix task that changes nothing.** The implementer may decide that a finding is wrong and change no file. For a
fix task this is not a failure. `NoChangesCheck` does not end the run. The implementer's final text is stored as the
task's explanation and shown in the evidence. The task is Done without a commit, and the panel runs.
*(The designer's call.)*

A fix task that is rejected for good fails the run as any task does. It is not re-planned. *(The designer's
call: re-planning a fix task would add rounds outside `maxReviewRounds`.)*

### 7.8 Accept

Accept works from three places:

- API: `POST /runs/{id}/accept` with `{ "note": "..." }`;
- CLI: `cfactory accept <run> [--note "..."]`;
- the dashboard.

Accept stores a decision with every open finding of the last round, then moves the run to Succeeded. The evidence
shows that the run was accepted, the open findings and the note.

### 7.9 Evidence report and display

`EvidenceDto` gets `Reviewers`: one entry per reviewer per round. Each entry has:

- name, model, round and status;
- summary and findings, each finding with its reference;
- the execution id;
- the decision that followed: sent back, dismissed, or accepted open.

The criteria table stays and is filled from the latest `acceptance` review.

The dashboard (`EvidenceBlock.razor`, or a new `ReviewPanelBlock`) shows:

- one row per reviewer for the latest round, with a pass, fail or error badge, the model and the counts of blocking
  and advisory findings. A row expands to its findings;
- earlier rounds, collapsed below;
- for a ReviewFailed run:
  - a checkbox per blocking item: findings, unmet criteria and errors;
  - a note field;
  - the buttons **Send back selected**, **Send back all blocking** and **Accept anyway**. "All blocking" includes
    unmet criteria and errors.
- a reviewer that passed by decision, shown as such.

Text sketch:

```
Review panel — round 2 of 3                         [Review failed]
 ✔ acceptance     sonnet  pass   0 blocking  1 advisory
 ✘ test-coverage  sonnet  fail   2 blocking  0 advisory   ▾
     [x] Must  src/Foo.cs:42  No test for empty input   fix: add ...
     [ ] Must  src/Foo.cs:90  Error path untested       fix: ...
 ✔ edge-cases     opus    pass   0 blocking  3 advisory   ▸
 Note: [____________________________]
 [Send back selected] [Send back all blocking] [Accept anyway]
 ▸ Round 1 (4 reviewers, 2 failed, sent back 3 findings)
```

`cfactory status <run>` prints one line per reviewer of the latest round, and the state `Review failed`.

The PR description gets a `## Reviewers` section. It has a table with the columns reviewer, model, rounds, final
result, blocking and advisory. When the run was accepted with open findings, it adds a line saying so, with the
note. The findings themselves are not listed, because of the 4000-char cap; the dashboard has them.

## 8. Tests the builder must cover

- Config loading:
  - defaults (no `reviewers` list gives only `acceptance`);
  - an unknown `mode`;
  - a duplicate name;
  - a custom reviewer without a `promptFile`;
  - the per-repo `reviewers` list.
- Verdicts: pass and fail per reviewer; `acceptance` with an unmet criterion; error after two unreadable outputs.
- Round selection:
  - round 2 runs only the reviewers with items sent back, plus `acceptance` when a fix task ran;
  - a reviewer whose items were all dismissed passes by decision;
  - dismissed criteria are excluded from `acceptance`'s verdict.
- Send back of `error` references only adds no fix task.
- A fix task that changes nothing goes on to the panel.
- Usage limit mid-round: the reviewers already running finish and store their verdicts.
- Send back queues the run and respects `maxActiveRuns` and a Paused run.
- State transitions, including that a ReviewFailed run neither blocks the queue nor counts as active, and survives
  a restart.
- Send back:
  - adds exactly one Pending fix task;
  - does not re-investigate or rerun done tasks;
  - is refused at `maxReviewRounds`;
  - is refused with an empty selection.
- Accept records the open findings and the note.
- Usage limit mid-round: on resume only the reviewers without a verdict run.
- Evidence DTO and PR description, including the 4000-char cap with many reviewers.

## 9. Left to the builder

- Exact class layout: whether `FinalReviewStep` is renamed or wrapped, and how the parallel executions plug into
  `StepRunner`, whose judged-step path is sequential today.
- Wording of the five default focus prompts. Each must state its focus and what it leaves to the others.
- How the run's in-memory `RunContext` is rebuilt for a fix round after a factory restart (Pause/Resume keeps it in
  memory).
- Dashboard styling, as long as the badges and the send-back controls exist.
- The exact CLI output format, following `StatusFormatter`.

## 10. Later: the UI reviewer that runs the application

Not built now. This design leaves room for it:

- A reviewer entry will get an optional `tools` field, for example `app-run`, that maps to a new `ToolProfile`
  allowing the agent to start the application and drive a browser.
- The proof will be files: screenshots and logs under `<state>\artifacts\run-<id>\<reviewer>\round-<n>\`.
  Findings and evidence will reference them, and the dashboard and PR will link them.
- That needs a way for the repo config to say how to start the application, and an attachments table. Both belong
  to that later design.
