# Implementation convergence: baseline and proposed design

Baseline: investigation against `f754ce3`. The initial implementation below changes feedback and continuation, not retry allowances, models or verification policy. #293 is separate. The goal is more independently accepted work per hour, not more successful agent responses.

## Initial implementation and remaining decisions

The initial implementation restores bounded command diagnostics, uses one evaluation loop for initial and repair edits, and adds an ordinary review `unfinished` disposition with checkpoint recovery. It retains separate outer and inner budgets. Follow-up changes focus ordinary continuation history and require [corroborated prerequisite evidence](task-review-repair-handoffs.md#plan-conflict-evidence) before automatic replanning. The first explicit checkpoint handoff still includes every sanitized source feedback row. There are no persistent sessions. Live throughput has not been measured.

Keep the scheduler, verification, independent review and commit gates. **Fix the information sent between them first.** Make the existing edit/check loop the sole owner of continuation decisions. Do not add a second agent loop, a second checklist database, or a persistent Pi process yet. A model returning a final message ends a dispatch, not the task. The factory decides whether the next action is another edit, verification, independent review, a justified stop or commit.

### Historical baseline

Read-only local observations, not fixtures. Runs 115–131 that reached `implement`: 11 Pi runs on eight distinct issue URLs, 8 Failed, 3 NeedsClarification, 0 Succeeded. Four runs were for the same issue. In 11.83 summed run-hours, 42 numbered tasks reached implementation; 17 task rows were Done with a commit. There were 130 outer implementation executions, 82 verification repairs and 99 review executions. Reported usage across all stages: 88,177,377 input and 695,134 output tokens. That is **1.44 committed task rows/hour, 5.19M reported input per committed task row, zero successful runs/hour**. This counts partial progress, not delivered issues; task splitting and retries can inflate it. Do not infer a trend from a different historical workload.

Reproduce on the same historical snapshot, not in tests. Use SQLite read-only mode and one read transaction. Aggregate before joining so child rows cannot multiply durations or usage:

```sql
WITH e AS (
  SELECT run_id, sum(stage='implement') AS outer_count,
         sum(stage='implement-repair') AS repairs, sum(stage='review') AS reviews,
         count(DISTINCT CASE WHEN stage='implement' THEN task END) AS started,
         sum(input_tokens) AS inputs, sum(output_tokens) AS outputs
  FROM executions WHERE run_id BETWEEN 115 AND 131 GROUP BY run_id
  HAVING sum(stage='implement') > 0
), t AS (
  SELECT run_id, count(*) AS committed FROM tasks
  WHERE state='Done' AND commit_sha IS NOT NULL GROUP BY run_id
)
SELECT r.id, r.source, r.agent_backend, r.state,
       24*(julianday(r.finished_at)-julianday(r.started_at)) AS hours,
       e.started, coalesce(t.committed,0) AS committed, e.outer_count,
       e.repairs, e.reviews, e.inputs, e.outputs
FROM e JOIN runs r ON r.id=e.run_id LEFT JOIN t ON t.run_id=r.id ORDER BY r.id;
```

This is elapsed time including waits, not machine utilization or calendar throughput under concurrency. Count executions, not inferred distinct edits. For new comparisons check for missing usage, dispatch receipts, operator interventions, overrides and already-satisfied tasks separately. Never silently treat unknown costs as zero.

### Stopped run 132: where work went

Separate from that cohort. Stopped at 92:20, zero committed tasks. Retained HEAD `f754ce3` and 11 modified files. This is the **merge of #292 implementing #289**, not the pre-implementation base `ea90102`. Reworking an existing solution under a new investigation is not a controlled comparison with the direct implementation. The direct change passed 3,870 tests; comparable time, tokens and independent grader results are unavailable. Do not report a speedup.

| Stage | Executions | Reported input | Output |
|---|---:|---:|---:|
| Investigation | 1 | 229,451 | 4,859 |
| Implementation | 12 including stopped | 4,350,494 | 25,994 |
| Verification repair | 8 | 7,821,547 | 35,587 |
| Task review | 9 rejected verdicts | 3,250,927 | 23,521 |
| Replan | 4 calls, 2 accepted plans | 280,224 | 6,674 |

15,932,643 reported input includes cache reads/writes (`pi-worker/events.mjs`); 14,160,475 cache reads reported, with missing cache accounting on the stopped execution. Not a monetary cost. Per accepted task is **undefined**. Execution 3036 alone: 76 turns, 113 tool calls, 9 minutes, 4,910,256 input of which 4,820,025 cache reads. This is repeated context consumption, not a 4.9M-token initial prompt. Do not assume a longer session is cheaper.

Use `output_events` joined by execution ID. Sum `agent-work-ms` separately for implement (24.8 min) and implement-repair (19.3); `task-check-ms` was 28.0 min. Review execution intervals totaled 12.9 min. Do **not** add child durations to outer execution time or `test-runner-ms` to check time. Nine `verify test.oneHop.CFactory.Host.Tests: passed in m:ss` events alone total 915 seconds (rounded messages). Investigate this suite separately under an unchanged selection and isolation policy; no basis to skip it. Of 27 logged exploratory quick-check outcomes, 19 failed and 8 passed. Parse the leading outcome, not the word `failed` inside a passing summary.

### Failure to next decision

* Task 1 reviews: 6 → 2 → 1 → 2 blockers. 3022 and 3027 included admissions of incomplete proof in `addressed` claims. Review 3026 had specified holding metadata fixed and reversing equivalent evidence. 3027 still did not establish complete-excerpt equality. A later mechanical repair and review followed. The strict disposition parser validates shape, not truth. Checking for negative words in prose would reject valid explanations and miss false claims.
* Task 6: 4 → 2 → 1 blockers. Outer 3034 failed direct tests twice, causing 3035 then escalated 3036. Three consecutive build failures followed, with 3037, escalated 3038, then outer 3039. Stored CS0136 identified `TaskExecutionProof.cs(63,17)`, `projects` and enclosing scope. In the named-evidence path the projection keeps a code but not the location, identifier or explanation. An assertion likewise lost the expected substring and stack location. Escalation changes the model, not the evidence. Both replacement plans followed **ReviewExhaustion**, not a compiler error directly triggering a replan.
* Task 9: 3046 raised three blockers. 3047 reported blockage without an external impediment. The gate correctly withheld review. 3048 eventually passed 154 exploratory tests and authoritative verification; 3049 still linked all three as unresolved, including project ownership and missing proof. Two separate authoritative one-hop Host runs here took 4:12 and 4:14. Neither more test retries nor auto-approval addresses this.

Historical output and persisted feedback establish events, not byte-for-byte historical prompts or model intent. The dispatch loss below is measured with actual production builders on synthetic inputs.

## Reproducible offline benchmark

```sh
dotnet test tests/CFactory.Core.Tests --no-restore --nologo -nodeReuse:false -p:UseSharedCompilation=false --filter 'FullyQualifiedName~ContinuationEvidenceTests|FullyQualifiedName~Review_exhaustion|FullyQualifiedName~Changed_blocked_pair|FullyQualifiedName~Appending_unrelated|FullyQualifiedName~VerificationDiagnosticTests|FullyQualifiedName~FailureExcerptTests|FullyQualifiedName~Compiler_then_assertion|FullyQualifiedName~Unfinished_|FullyQualifiedName~Current_selected_checks' --logger 'console;verbosity=detailed'
```

* `RunSchedulerConvergenceTests.cs`: recording Pi-profile runner, fake commands and workspace, real scheduler and prompt construction. Ordinary task, no explicit named test proof. One compiler error → exact diagnostic → assertion → exact diagnostic → green → read-only review rejects two blockers → both IDs delivered → fresh green → read-only approval → one commit. Baseline passes: two outer attempts, two inner repairs, seven commands, two task reviews, zero replans. The script supplies answers; it does not demonstrate autonomous reasoning.
* `VerificationDiagnosticTests.cs`: explicit exact case, temporary SQLite, compiled synthetic fixture, synthetic console and TRX, actual requests and reopened feedback. All four compiler and four assertion markers are asserted present in the stored digest. Before the fix, first repair received **1/4 compiler** (code only) and **0/4 assertion** markers. Now **4/4 in each case** are required in both inner and outer requests and the operator projection; the secret sentinel must stay out. `TaskGoalGateTests.Current_selected_checks_gate_review_and_green_is_not_approval` also exercises the selected-test path through rejection, repair, fresh checks, approval and commit.
* `ContinuationEvidenceTests`: synthetic review, unfinished handoff, ten command failures with twelve command outcomes per pass and a no-edit result. The ordinary `previous_attempts` JSON fell from 12,680 to 2,365 UTF-16 units while preserving the active review and unfinished work previously outside the eight-row window. This measures a prompt component, not tokens, price or elapsed time. Scheduler tests cover both rejected and accepted planning evidence and refusal of unrelated scope changes.
* Negative controls: `VerificationRoutingTests`, `TaskGoalGateTests`, `TaskRecoveryVerificationPlanTests`, `TaskRecoveryReplanTests`, scheduler handoff, replacement, pass-history and interruption tests. Keep no-edit stops for unavailable evidence, bounded exploration, unchanged-candidate refusal, stale approval refusal and no replay after interrupted child calls. Run the full solution before production rollout.

## Challenge v1: repair boundary

The frozen comparison (`197b1c6` → `e5abd2d`) delivered **1/15 solvable cases in each arm**, with 6/6 correct controls each. Reported tokens per delivery rose from 7,636,980 to 13,524,320. Standby interrupted a baseline trial; the official elapsed comparison is confounded. Do not remove that trial or count the ambiguous `apportion` hidden rejection as a pass.

The candidate allocated 60 automatic repair tasks versus 28. None of the 60 had structured execution requests. The candidate's 37 repair reviews had no configured per-test evidence on their repair tasks. Ten of fourteen unsuccessful candidate deliveries stopped at incomplete handoffs involving unavailable execution proof. This does not establish that the edited candidates were correct.

A read-only allocation audit of the candidate arm found 42 singleton assignments with structured test targets, file and test criterion. Of those, 25 passed the existing proof-anchor parser. Grouping by run, file, criterion and exact method leaves six repeated groups in five runs (28 twice, 29, 34, 36 and 40). Allowing the same reviewer to contribute multiple obligations would combine 14 assignments into six, or **eight fewer allocations** on that fixed set. This is not a forecast of eight fewer dispatches: some tasks never started, and different edits may change later findings. No scores or benchmark inputs were changed.

The offline regression tests `PanelRepairLifecycleTests.cs` and `PanelRepairRecoveryTests.cs` use the scheduler, synthetic reports, recording agents and SQLite. They cover grouped findings, inherited requirements, changed and unchanged candidates, current-pass prompt and lookup visibility, a second edit, invalid reports, mixed proof and code findings, checkpoint reopen without a writer, and independent final verification and panel re-review. These tests establish mechanics, **not** improved autonomous delivery or throughput.

## Ownership and continuity audit

1. `PipelineSelector` assembles workspace/no-change, configured verification, impact selection where enabled, optional satisfaction and independent review in order. `TaskCompletionGoals` derives obligations; `TaskReadiness` checks preparation, required results and candidate identity. `CommitStep` checks the ready candidate again. Keep #275–279's goal, history, observation and resume mechanisms, #287's project/binary/image identity and #288's evidence routing. A full required suite and independent satisfaction proof are still necessary for no-change completion. No review or test policy changes for other pipelines.
2. `StepRunner.RunAgentStepAsync` already has an outer attempt loop and an inner verification repair loop. `CheckPassAsync` prepares strict review dispositions before expensive checks. `CheckAsync` records outcomes. `RunExecutionAsync` returning successfully is not review approval. Verification repairs rebuild `ImplementStep` with file tools only; they do not inherit initial Pi quick checks. `PiQuickChecks` is optional, host-run, named, capped and exploratory. Do not grant shell access or require an unavailable quick check. A returned edit gets authoritative checks even without self-verification.
3. `VerifyOutputDigest` can retain compiler details and xUnit message/relative frames. For explicit execution requests, #289's `ExecutionDiagnostics.Explain` instead emphasizes evidence scope. `ImplementStep` clears details, failed cases and routing in the projected row; `VerificationGuidance` bypasses ordinary excerpts. This is a **projection defect**, not a reason to expose raw stored logs. Keep routing and evidence authority separate from display.
4. `TaskReviewHandoff.Resolve` and `ForDispatch` already reconstruct the authoritative checklist. `ReviewCheck.PrepareHandoffAsync` allows a bounded read-only format correction, not an edit; `TaskReviewDispositions` checks exact ID coverage. `ReviewStall` needs three consecutive comparable reviews with bijective unresolved links. Partial progress, split findings and intervening blocked handoffs break that proof. Preserve this conservative rule. `TaskRecoveryDecision`, `TaskLoop` and `ReplanBudget` govern replacement; at baseline, exhaustion alone permitted a planning request before structural change was established.
5. `FirstAttemptAsync`, persisted executions, feedback, pass history and task-gate observations already distinguish limited calls and interrupted child checks. `RunScheduler` marks interrupted running work failed at host startup; this is **not** seamless process resume. Checkpoint retry claims validate retained state. Preserve the difference between provider pause, operator stop, host crash and explicit recovery. A stopped run must not restart itself.
6. `PiAgentRunner` starts one process per request and can kill its tree. `worker.mjs` accepts one request and uses subsequent stdin lines for host tool replies. SDK 1.7.0 exposes `prompt`, `waitForIdle`, `dispose`; `session.mjs` uses in-memory sessions, no compaction and isolated tool profiles. The worker emits one terminal result then disposes. `events.mjs` accumulates usage and deduplicates response IDs within that dispatch. SDK methods do not establish safe cFactory session reuse. Retain fresh processes initially. A later experiment must isolate per-turn usage, results and tool replies, cancellation, limits, model changes, stale candidates and context growth; never share a writer session with a reviewer or depend on it for recovery.

## Proposed change sequence (outside the factory)

**1. Deliver the actual failing observation.** Build a single bounded, encoded, untrusted diagnostic at the existing projection boundary. Reserve space first for the concrete command failure: safe relative source/line/column, code and safe cause, or failed identity, assertion kind, safe expected/actual fragments and first in-repo frame. Suppress sensitive or opaque fragments independently. Add the relevant missing obligation and nearest attributable evidence with remaining space. Keep the 3,200-character limit, deterministic ordering, omission counts, injection/path protections and legacy fallback. Never paste arbitrary assertion values, environment data, logs or credentials. Verify the operator view and the next request, not just the formatter. No routing, evidence, escalation or budget changes.

**2. One continuation decision, not more retries.** Refactor the existing decision points into a deterministic next action over current facts. Keep current persisted run states. Map every action back to an existing dispatch reservation or a zero-edit transition:

| Observation | Next action |
|---|---|
| Edit returned, no explicit unfinished work | Validate workspace, required disposition coverage and candidate; run applicable checks. No implicit success. |
| Known unfinished obligation | Request a focused edit under an existing eligible outer slot. Never use a format-correction call or mechanical repair slot for semantic work. If none remains, checkpoint and stop. |
| Malformed handoff | Existing one read-only correction; no new edits or verification evidence from that call. |
| Concrete compiler/test failure | Send latest failure and outstanding obligations on the existing inner allowance, then only an already eligible outer attempt. Rerun checks from the start on edits. |
| Missing evidence | Keep #288's factory stop or one reserved exploration per fingerprint. No review on unproved execution. |
| Mechanically ready | Independent review on this candidate when configured; preserve all final gates. |
| Review rejects | Carry every active ID and its required proof to the next authorized edit. Do not reopen unrelated completed work. |
| Approved | Recheck candidate identity before commit; invalidate on any mutation. |
| External dependency, stop, unsafe state or exhaustion | Persist reason, candidate and outstanding obligations. No automatic reset, clean retry or budget increase. |

Add a structured way to say **unfinished**, separate from an external dependency, in the existing handoff contract. Require a concrete missing resource/decision and evidence for a claimed external blocker. Unverified claims never authorize acceptance or bypass a gate. Require a falsifiable proof reference for each addressed item; verify machine-checkable references, leave semantic adequacy to review. A dishonest but well-shaped answer can still require independent rejection. Do not add another model to judge prose.

**3. Reconstruct focused continuation.** Derive one view from current task/specification, authoritative review links, latest failure, candidate/delta, prior strategy, remaining reservations and immediately preceding pass. Retain mandatory policy and rules. Include what changed, what remains, how to disprove the proposed fix and which checks the factory will run. No replay of long transcripts or duplicate superseded evidence. Store only facts not reconstructible from existing durable records, version any new payload and fail closed on ambiguous identity. Write reservations before dispatch; count limited and interrupted calls against existing rules. Reopen SQLite at every boundary in tests. A changed candidate invalidates proof, not the obligations. Never resume from an old approval or grant an extra edit after restart.

**4. Review and replan.** Project the obligation ledger from source reviews and prior-ID links, not model summaries. Distinguish resolved, still open, newly discovered material defects, regressions and reopened cases. Unknown linkage is unknown, not resolution. Preserve trigger, observable failure, criterion, test adequacy and required proof. A repeated same-case failure should prompt a different hypothesis or discriminating test within budget, not just a model switch. Require concrete evidence of a structural conflict (wrong owner, missing prerequisite or incompatible task boundary) **before** dispatching a replan. Require a changed obligation/owner mapping on return. Without such evidence, preserve the candidate for operator action at exhaustion. #293 improves the return contract only. Keep lifetime caps and legitimate new findings.

## How to decide whether it worked

The [paired pilot](convergence-benchmark.md) provides six solvable synthetic cases, one clarification control, hidden graders and a read-only comparison. Its offline self-checks are not live performance results.

Offline contract checks are necessary, not a throughput experiment. Before any authorized live comparison, freeze a synthetic case manifest, starting trees, hidden graders, policies, backend/model, verification selection, budgets and paired iteration order. Include ordinary edits, named cases, mixed fixtures, regression repair, two-blocker convergence, already-satisfied work, genuine external dependencies and structural conflicts. Separate expected safe stops from solvable cases. For a #289-like direct comparison use the same pre-change base and task, not run 132. No production transcripts as fixtures. Reuse existing bench pinning/grading and configuration comparisons only after submissions are explicitly resumed.

Primary: independently graded accepted cases per summed run-hour, including failed time and grading, with raw counts per case. Also report calendar throughput at fixed concurrency, autonomous success fraction, committed task rows/hour, median outer dispatches per started task, inner dispatches separately, repeat failure/strategy, reviewer reopenings, and reported input/cache/output per accepted case including failed spend. Zero accepted means undefined unit cost. Report missing usage and all interventions; no cherry-picking retries or using pass@k alone. Keep task counts secondary so splitting cannot manufacture gains.

Proposed targets for agreement: at least 70% autonomous success on solvable cases, median outer attempts below two, higher accepted cases/hour and lower reported tokens per acceptance than the paired baseline. No stale authorization, lost obligations, budget resets, suppressed material findings, weaker tests or increased hidden-grader failures. A small or noisy sample is inconclusive. Require independent design review and agreement on the benchmark before changing production behavior.
