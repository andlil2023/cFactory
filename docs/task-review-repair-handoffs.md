# Ordinary task-review repair handoffs

A rejected ordinary task review supplies a checklist to the next implementation attempt and any in-attempt verification repair. Each effective `must` finding retains its execution-qualified ID (`R<execution>-B<number>`), rule, criterion, location, problem and suggested fix. Display feedback remains bounded, but the authoritative checklist is reconstructed from the saved verdict without clipping individual findings.

## Which review supplies the checklist?

`ReviewCheck` normalizes the verdict and saves its full findings in `reviews`. On rejection, `StepRunner` appends `review-rejected` to the same run/task's `implement` rows in `attempt_feedback`. `ReviewVerdict` retains a grounded regression or recurrence's trigger and observable failure in the finding's problem text. `TaskReviewHandoff` rebuilds `task_review_checklist` from the saved findings, not from the bounded display summary. The link is the **review execution ID**, not the `reviews` row ID.

New rejection feedback stores an optional `reviewExecutionId`. Resolution requires that execution's rejected ordinary review for the current run and numeric task; panel/final reviews and other tasks are excluded. Explicit missing/out-of-scope links never fall back to another review.

For older feedback, a formatter-compatible leading citation can identify the saved review. A blocker-like token in ordinary prose is not sufficient. Without a reliable citation, a unique matching rejected ordinary task review for the feedback's attempt can supply the checklist. If a rejection cannot be resolved, the factory records `task-review-handoff` / `source-review-unavailable` and stops before dispatching implementation or review. The feedback names the execution or legacy attempt to restore; it supplies no guessed IDs. Original stored feedback stays unchanged. A rejected review with no effective blockers cannot supply a usable repair checklist.

The current resolved checklist assigns obligations. Earlier feedback remains visible as history, including verification diagnostics; it does not independently reopen every historical finding. Reviewers still receive same-task review history for context. New ordinary review and verification rejections also store that pass’s actual `factoryVerification` command outcomes in attempt feedback. They travel in `previous_attempts` on both implementation and verification-repair requests. Older rows may lack outcomes; neither an absent list nor a previously green command proves the new code.

## Final-response contract

Only active ordinary task repairs with a resolved checklist require this format. Return a single JSON object in the **authoritative final response**, without markdown fences or additional text:

```json
{
  "dispositions": [
    {
      "id": "R71-B1",
      "status": "addressed",
      "change": "Persist the selected command before dispatch",
      "reference": "SelectionTests.Saved_request_survives_reopen asserts command order after reopening SQLite"
    },
    {
      "id": "R71-B2",
      "status": "disputed",
      "justification": "The existing guard rejects the reported input before dispatch; see Guard.cs:42 and GuardTests.Rejects_missing_target"
    },
    {
      "id": "R71-B3",
      "status": "blocked",
      "impediment": "The acceptance criteria disagree on whether legacy records must remain eligible; operator clarification is needed"
    }
  ]
}
```

Use actual current IDs, exactly once each. `addressed` requires nonblank `change` and `reference`; `disputed` requires `justification`; `blocked` requires `impediment`. Optional descriptive fields, if present, must also be nonblank strings. Descriptive fields are limited to 1,500 UTF-16 code units each. Unknown/duplicate fields, foreign/stale/duplicate IDs, oversized responses and invalid strings receive corrections. Streamed commentary is not the final answer and cannot satisfy this contract. The parser bounds encoded input by expected IDs and allowed field sizes; it rejects rather than silently clips oversized input.

For **ordinary task review repairs only**, a known missing change or proof can be reported as `{"id":"R12-B1","status":"unfinished","justification":"Add an assertion comparing the reloaded value to the saved value"}` within the complete dispositions array. Keep editing when possible. This is not a request for a format correction, an external impediment or a claim that the finding is resolved. A complete unfinished response skips expensive checks and review. It uses only an already available next outer attempt, with the retained candidate and the full authoritative ID set. At exhaustion a changed, identifiable candidate can be checkpointed; unfinished work alone does not trigger a replan. If a response also contains blocked IDs, the existing blocked-set rules still apply. The panel contract is unchanged.

A complete blocked response is not reviewable. Use `blocked` only for a specific dependency, unavailable resource/permission or unresolved operator decision. “Not implemented,” “tests missing” and exhausted quick-check calls describe work still to do: continue with available file tools instead of using those as impediments. The factory does not attempt to prove the meaning of arbitrary impediment prose; the claim is unverified. A missing source review cannot be repaired by inventing IDs or claiming a pass.

## Gate and attempt accounting

Source resolution, handoff validation and independent judgment are separate:

1. Before expensive checks, inspect only the latest authoritative final response for an active resolved ordinary task repair. A **complete** response containing any `blocked` disposition is rejected after workspace safety validation, before no-change checks, full verification or review. Feedback source is `task-review-handoff`, reason `blocked-handoff`.
2. The feedback records the validated `blockedIds`, the reported impediments (in bounded details), and an instruction to implement the listed items. The next outer attempt uses the existing worktree and attempt budget. If the immediately preceding rejection for this run, implementation step and task was also a complete handoff with the same blocked ID set, the rejection is final instead. ID order and impediment wording do not matter. A different set or an intervening different rejection breaks the sequence.
3. Malformed/incomplete final JSON or stale IDs do not authorize a review. Before full checks, record `handoff-correction-requested` and give the implementer **one read-only response correction per numeric implementation attempt** (including its verification repairs). The `handoff-correction` execution has the same task and attempt, no edit/command/quick-check permission, and receives the authoritative checklist, attempt feedback, parsed valid entries and the prior final text if it fits 8,000 UTF-16 code units. An oversized prior answer is marked omitted, never treated as proof. Only the corrected final answer counts. It cannot change which IDs are required.
4. A correction does not open a new implementation attempt or use a verification-repair slot. Still incomplete (or reservation already used and another malformed response): record `handoff-correction-exhausted` and stop for operator action, even with implementation budget left. Source unavailable: no model can correct missing provenance, so escalate immediately. A usage limit keeps its normal pause/resume behavior; the durable task/attempt reservation survives reopening the store. An interrupted correction cannot be replaced by replaying the edit: the existing reservation causes an incomplete handoff to stop. If the correction returned before a review paused, the factory revalidates the bounded handoff and repeats the task checks and review, not the write.
5. Apply the same preflight to the final response of an in-attempt verification repair. On a complete addressed/disputed response the ordinary no-change, verification and independent review gates still run. A complete blocked correction takes the normal declared-blockage route. Neither preflight nor the correction ever records a pass. Earlier failed verification remains in history.

A repeated blocked ID set stops implementation retries. If both handoffs reference the same source review, Git supplies a nonempty repair-to-repair delta and a reported blocked ID has [plan conflict evidence](#plan-conflict-evidence), the scheduler may ask the read-only replanner to stop or propose a focused replacement. This `replan-blocked-pair` decision consumes ordinary replan budget and is allowed only once per run, even if its answer fails. An unchanged candidate or unavailable comparison does not qualify. The replanner receives the bounded delta and open findings as evidence, not proof of progress. A replacement starts from committed code and still needs verification and independent review. A reported impediment is not a planning defect. Neither the retry nor the final rejection certifies the reported external dependency. Legacy feedback without structured IDs does not establish a match. No new checkpoint eligibility is implied.

The correction reads the existing worktree; it does not restore a checkpoint, bypass no-change checks, or attest to a verified tree across restart. Workspace safety is validated before and after the correction. A legitimate verification or review failure after correction is still an implementation rejection. Old `incomplete-handoff` feedback is not rewritten or counted as a new correction reservation.

First ordinary reviews, unrelated verification-only retries and non-task work do not acquire this JSON obligation. Existing provider command permissions, verification repair limits and panel allocation/routing remain unchanged.

## Replacements and stalled review repairs

A read-only correction must return a self-contained replacement for the **entire** current ID set. The prior entries and diagnostics are untrusted hints, not an instruction to submit only missing IDs. The factory never merges claims. Missing work is neither an addressed change nor an external impediment. The reviewer checks the actual candidate, including existing fixes and justified disputes; no keyword classifier decides truth. If no truthful valid answer is possible, an incomplete correction stops rather than gaining edit permissions.

For both ordinary and panel-fix tasks, a rejection followed by two consecutive rejected repairs can stop normal editing early. Each repair must explicitly link every effective Must one-to-one to the preceding review, with the same independently observed trigger and failure on both repairs. Reordering is harmless. Missing links, changed cases, a resolved item, a new regression or an intervening non-review rejection do not establish this signal. This is intentionally conservative: paraphrases can go undetected. The older criterion/file clarification path remains for legacy records and confirmed repeated criteria with a safe checkpoint.

The `review-stall` output and rejection record identify the review chain, outstanding IDs and action. Ordinary tasks use the existing bounded recovery decision or stop for operator input. The planner gets the current cases, operator decisions, previous strategy and repair delta when available (excerpts capped at 4,000 characters each); a different approach must still satisfy existing scope and ownership rules. A paused planner resumes its reservation without repeating the stalled edit. Panel fixes cannot be replanned. No branch approves a claim, resets lifetime allowances or extends the implementation budget. Verification failures and complete blocked handoffs have separate policies.

## Correction routing and validation

Ordinary review repairs, manual and automatic panel fixes, verification repairs and read-only corrections end with the same JSON-only reminder, after historical data and strategy guidance. This applies only to active disposition requests. An explanatory paragraph followed by a valid object is still invalid. The host parses the whole final answer, not streamed text, and never strips prose, merges partial answers or shortens a field to make it fit. Syntax errors report a position without quoting the parser exception. Check the feedback for missing IDs and field limits.

The one reserved `handoff-correction` execution uses the task's explicit resume pin first, then a distinct configured `implement-escalation`, otherwise the ordinary `implement` model. Selection uses the same run-scoped backend and repository settings as the writer. A configured escalation can cross providers: the chosen model receives the correction prompt, including bounded prior output, and has read-only workspace access. For local-only operation ensure both effective models are local. The execution records the selected model and a `handoff correction model:` note with the reason. No additional call, verification repair, or fallback to another model is authorized by this selection.

A successful correction execution means the agent returned, not that its response passed validation. A subsequent malformed handoff in the same attempt, even after a new edit to fix a failed check, stops with `handoff-correction-exhausted`. Check the attempt's feedback and last edit, not just the correction's status. Reviewable claims still need independent verification and review.

**Pi capability boundary.** In the pinned 1.7.0 SDK, neither `createAgentSession` nor `session.prompt` exposes a final-answer-only schema. Tool argument constraints do not constrain the assistant's final text. Both the OAuth OpenAI session and the local OpenAI-compatible chat session may issue tool calls; the worker does not know before a request whether it is the last turn. Generic payload hooks are not a capability guarantee. We do not force `response_format` or `text.format`, drop tools, or redispatch unconstrained. The offline loopback worker test checks tool availability and unchanged delivery of a prose-prefixed reply. Scripted regressions establish routing and validation, not live model compliance.

## Operator-only recovery after correction exhaustion

A new failure with identifiable dirty edits can retain a checkpoint bound to the exact task, failed implementation, review and panel assignment, specification and candidate bytes. A checkpoint is **not** approval. See [Recover handoff only](../README.md#recover-handoff-only) for the UI, CLI and API choices. No historical failure is enrolled.

The operator selection and replacement task are recorded with the retry in one transaction. Before dispatch, a separate one-shot reservation is consumed even if the request is interrupted or limited. This is not a second automatic correction. Look for `retry: handoff`, then the replacement task's `implement` execution with a `handoff-only recovery` header. The request is read-only and has no quick checks. It uses the original resume pin or the correction model selection described above. A newly enabled investigation cannot replace the retained plan.

A bad or open response produces `handoff-recovery-rejected`; a stale workspace, failed check or review rejection also stops recovery. There is no automatic edit, replan or repeated handoff. Inspect and preserve wanted changes before restarting cleanly. The committed tree must still match the approved checkpoint, including when there are no configured mechanical checks. Final verification and panel review apply as usual.

## Panel-fix handoffs

A panel-fix task has an active handoff even on its first edit pass. The persisted assignment supplies the original `reviewId:index` references and criterion context. Only the assigned findings and latest effective task-review Must IDs are obligations. A criterion-only selection with no task-review blockers requires `{"dispositions":[]}` and still goes through verification and independent review. Missing mandatory sources stop dispatch; neither rendered prose nor another task's selection can supply them. Operator replacement of a panel fix copies its original assignment to the new task, without moving historical task reviews or creating a new send-back.

The outer implementation and its verification repairs share the same source set and durable correction allowance. The corrected answer replaces the entire previous answer. A clarification request is blocked with the question and its effect on the work. Neither blocked nor incomplete responses go to approval review. Consecutive equal blocked sets stop retries without inferring intent or semantic progress; panel fixes do not acquire ordinary replanning. An addressed claim or justified dispute is untrusted: the configured checks, independent task review and final panel still decide.

## What the reviewer receives

The `task_repair_claims` block contains the source review execution, full effective blocker records, complete parsed dispositions and this check pass's actual `factoryVerification` results. It is separate from the older bounded prose `implementer_evidence` summary and is not clipped at that summary's 4,000-character limit. JSON escaping prevents supplied text from closing the block. The projection includes no verification environment dictionaries or expansion values.

`ReviewCheck` obtains the actual worktree diff and changed paths from the workspace provider, with the repair delta only if its baseline matches the linked review. It dispatches a read-only review with the PBI, applicable rules, task scope, review history, diff and claims. The factory parses the returned findings with the ordinary review grounding rules and saves a new verdict. A verified recurrence can therefore block under its new execution-qualified ID; an older checklist is not itself a new rejection.

### Legacy findings with no saved ground

Some old first-review blockers cited a criterion but recorded neither a supplied rule match nor a structured regression origin. Their stored problem text does not establish whether the criterion was the sole reason they blocked. The factory leaves the old verdict unchanged and names those IDs in the repair review prompt. To report one as still blocking, the reviewer must link the actual source blocker and give the current failing case in `unresolved`. It must also give fresh applicable `criterionEvidence` or independently verify a concrete regression and add a separate `regression` object with nonblank `trigger` and `failure` while keeping `origin: "unresolved"`. A link alone is not enough. This alternative applies only to the named legacy IDs, not to known criterion-only blockers. The factory checks the response structure, not whether the scenario is true.

All claims are untrusted data. A reference to a test is not evidence that it ran or that it proves the requested behavior. An empty `factoryVerification` list supplies no verification proof. The reviewer independently inspects addressed claims and disputes, can reject unsupported evidence/new defects/regressions, and can accept a justified dispute. Merely providing complete JSON never grants approval or a commit.

## Inspecting a rejection

On the run page expand **Attempts**, **Executions** and **Reviews**:

- A `review-rejected` entry names the rejected verdict and current checklist IDs.
- `task-review-handoff` feedback distinguishes unavailable source, correction requested, and correction exhausted. A requested correction has a separate execution at the same attempt number; its parser diagnostics remain recorded even when the subsequent review approves. An unavailable source may have a failed implementation preparation row but no agent was dispatched.
- `task-review-handoff` / `unfinished-handoff` identifies unfinished items and the work still required. No extra verification-repair allowance is granted.
- If the most recently started Pi quick check in that dispatch failed, the feedback can include a historical exploratory hint. It reports the configured check name and status and, when recognizable in the bounded output tail, a compiler code, test method, assertion type or source filename and line. It excludes raw output, paths, argument values and exception text. The check may predate edits: reproduce the failure on the current candidate. It cannot satisfy verification, cause escalation or authorize a replan.
- Two successive unfinished handoffs with the same validated unfinished IDs, linked review and known identical candidate tree prompt a strategy change. A changed or unknown tree is not evidence of a stall. The message is advisory, including at exhaustion; the existing checkpoint and attempt rules still apply. Historical feedback is not retroactively enriched.
- A new review can also confirm recurrence across different checklist IDs. The current ordinary review must link an unresolved Must to the immediately preceding rejected task review with a nonempty trigger and failure. The preceding attempt must have that earlier rejection or an unfinished handoff for that prior ID. An unfinished handoff for the new ID immediately after this pair keeps the escalation. An explicit resume model pins the replacement writer instead. Neither rule grants an extra attempt or changes independent review.
- Model selection is separate from unchanged-tree detection. Before an ordinary implementation dispatch, the factory compares the two immediately preceding attempts on that run and task. Both must end in `unfinished-handoff` for the same current rejected ordinary review, with at least one common validated blocker ID. The sets may differ and the tree may have changed. Read-only correction reservations do not count as attempts. A different review, missing structured IDs, an intervening rejection or a replacement task breaks the match. A match selects the distinct configured `implement-escalation` model for that attempt only and logs the first matching checklist ID. It does not change the default model, panel repair policy, verification-repair escalation, checks-only recovery or any budget.
- `task-review-handoff` / `blocked-handoff` lists the blocked IDs. No further full verification or review is dispatched for that attempt. This includes a blockage declared by an inner repair after earlier failed commands; the earlier checks remain visible.
- Factory verification output remains separate; a successful build or old suite does not prove a newly required test was written.
- Later attempts receive previous diagnostics plus the current authoritative checklist. Exhaustion follows existing task failure/replan policy; the gate does not assert that the agent made no semantic progress.

Scheduler fixtures inspect outbound requests; these tests do not reconstruct historical provider payloads or measure live convergence. Review is still a fallible independent assessment, not a proof of correctness. This gate changes neither failure-classification policy nor replan budgets.

## Replan reset boundary

### Plan conflict evidence

A review can attach an optional `planConflict` to a finding that independently qualifies as a must under the rule, regression or criterion grounding policy. It never makes a finding blocking. Example on task 2:

```json
{"task":2,"owner":3,"prerequisite":"Versioned record reader","whyBefore":"The new writer would strand existing records. Task 3 owns the compatibility reader that must ship first."}
```

The object must contain exactly these four fields. The task must match the failed task; owner must identify a later pending or blocked ordinary task in the same plan. If the prerequisite has no owner, report explicit `null`. In that case the immediately preceding rejected review on an earlier attempt must also have identified it as unassigned, with the same trimmed prerequisite name (case insensitive). A supplied recheck link must match that prior blocker. Use a specific capability (up to 400 characters) and a distinct concrete explanation (up to 600). A malformed annotation, old review alone, implementer claim, shared criterion or failed test cannot authorize planning. Existing reviews without this evidence remain valid verdicts.

The factory checks the current links and assignments, not the truth of free text. The planner must independently assess the cited `conflictBlockerId` and refuse unsupported changes. A proposal must alter the conflict owner's criteria, dependency or blocker set, consolidate ownership of a split criterion, or put a related runnable task before it. The usual coverage, owner, verification and review gates still apply.

After **two ordinary rejections of the same task**, if the final attempt was rejected by an authoritative ordinary review with the evidence above, the existing replanner may be asked for a bounded decision. This is #53's review-exhaustion policy, not a second retry workflow. Rejection count triggers consideration, not a finding of stagnation. Give the latest effective blocking IDs specific replacement owners, or name the operator decision required. If no capacity is left, report the open IDs without dispatch. See [When a task fails](../README.md#when-a-task-fails) for the lifetime budget and the terminal verification-failure behavior.

The replanner can inspect the failed task's uncommitted files. If ordinary task review rejected the final version after all configured factory verification commands passed (with at least one command configured), a nonempty replacement plan may retain those edits only with matching pre-verification and reviewed trees and a validated checkpoint at the accepted HEAD. The checkpoint is validated again before installation and first implementation dispatch. Earlier green attempts, quick checks and agent claims are not verification. The replanner receives the uncommitted paths and authoritative blockers separately from historical attempts. Each replacement receives its own stored assignments in the task block, whether edits are retained or reset. The replanner is told to plan only remaining work if it returns replacement tasks. Retention does not skip fresh verification or review, and later tasks do not receive the handoff as their own.

Otherwise, installing a replacement plan resets the worktree to the last committed task. Required uncommitted implementation and newly created tests will disappear; planning and implementation instructions require recreating them from the committed baseline. An unsolvable decision leaves failed-task edits in place. Eligible checkpoints are recorded before replanning. With a saved candidate, a planner reporting no solution requests task clarification instead of resetting the worktree. Three ordinary reviews on distinct attempts with the same criterion-grounded Must location (file and criterion), unresolved in both later reviews, can also trigger this path before replanning. Resume requires the exact source, a nonblank operator note and fresh validation, verification and review. An empty plan cannot discharge a current blocker. Finished commits remain. Manual retry/resume and failures without a replan retain their existing behavior.

Schema version 27 adds nullable task-local blocker assignments. No historical feedback or decisions are rewritten; older tasks without assignments remain readable. Failed factory runs completed externally retain their original recorded state unless a separate supported operator action changes it; implementing this feature does not retroactively mark run #69 successful.
