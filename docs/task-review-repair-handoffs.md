# Ordinary task-review repair handoffs

A rejected ordinary task review supplies a checklist to the next implementation attempt and any in-attempt verification repair. Each effective `must` finding retains its execution-qualified ID (`R<execution>-B<number>`), rule, criterion, location, problem and suggested fix. Display feedback remains bounded, but the authoritative checklist is reconstructed from the saved verdict without clipping individual findings.

## Which review supplies the checklist?

New rejection feedback stores an optional `reviewExecutionId`. Resolution requires that execution's rejected ordinary review for the current run and numeric task; panel/final reviews and other tasks are excluded. Explicit missing/out-of-scope links never fall back to another review.

For older feedback, a formatter-compatible leading citation can identify the saved review. A blocker-like token in ordinary prose is not sufficient. Without a reliable citation, a unique matching rejected ordinary task review for the feedback's attempt can supply the checklist. Ambiguous or absent data produces `task_review_unavailable`, not guessed IDs. Original stored feedback stays unchanged. A rejected review with no effective blockers cannot supply a usable repair checklist.

The current resolved checklist assigns obligations. Earlier feedback remains visible as history, including verification diagnostics; it does not independently reopen every historical finding. Reviewers still receive history for context.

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

A complete blocked response is not reviewable. Use `blocked` only for a specific dependency, unavailable resource/permission or unresolved operator decision. “Not implemented,” “tests missing” and exhausted quick-check calls describe work still to do: continue with available file tools instead of using those as impediments. The factory does not attempt to prove the meaning of arbitrary impediment prose; the claim is unverified. A missing source review cannot be repaired by inventing IDs or claiming a pass.

## Gate and attempt accounting

There are two boundaries, using the same persisted checklist and bounded disposition parser:

1. Before expensive checks, inspect only the latest authoritative final response for an active resolved ordinary task repair. A **complete** response containing any `blocked` disposition is rejected after workspace safety validation, before no-change checks, full verification or review. Feedback source is `task-review-handoff`, reason `blocked-handoff`.
2. The feedback records the validated `blockedIds`, the reported impediments (in bounded details), and an instruction to implement the listed items. The next outer attempt uses the existing worktree and attempt budget. If the immediately preceding rejection for this run, implementation step and task was also a complete handoff with the same blocked ID set, the rejection is final instead. ID order and impediment wording do not matter. A different set or an intervening different rejection breaks the sequence.
3. Malformed/incomplete JSON, stale IDs, unavailable sources and streamed commentary cannot trigger this early route. Other responses still traverse normal no-change and configured verification checks. Immediately before ordinary review, invalid/missing claims or unavailable source reviews return `task-review-handoff` / `incomplete-handoff` feedback without dispatching a reviewer. The existing outer attempt budget owns those corrections.
4. Complete addressed/disputed claims proceed to independent review only after mandatory verification succeeds. Preflight can reject but never accept work or record a pass.
5. Apply the same preflight to the final response of an in-attempt verification repair. Earlier failed verification remains recorded, but a newly declared complete blockage prevents subsequent verification reruns and reviewer calls.

A blocked handoff stops for operator action at exhaustion. A reported impediment is not a planning defect. Neither the retry nor the final rejection certifies the reported external dependency. Legacy feedback without structured IDs does not establish a match. No new checkpoint eligibility is implied.

After an `incomplete-handoff` rejection, a response-only correction may reuse files already changed by that task when the provider's in-process snapshot exactly matches the previous checked dirty tree for that same task/attempt and the source review still resolves. Workspace validation and every configured verification command still run again. A clean worktree is not accepted merely because JSON was corrected. Ordinary no-change rejections remain final; response-only permission is not inferred across restart or when a matching snapshot cannot be established. Existing provider behavior for unavailable snapshots is unchanged.

First reviews, unrelated verification-only retries, non-task work and panel/final-review fix-round tasks do not acquire this gate or JSON obligation. Existing provider command permissions, verification repair limits and panel allocation/routing remain unchanged.

## What the reviewer receives

The `task_repair_claims` block contains the source review execution, full effective blocker records, complete parsed dispositions and this check pass's actual `factoryVerification` results. It is separate from the older bounded prose `implementer_evidence` summary and is not clipped at that summary's 4,000-character limit. JSON escaping prevents supplied text from closing the block. The projection includes no verification environment dictionaries or expansion values.

All claims are untrusted data. A reference to a test is not evidence that it ran or that it proves the requested behavior. An empty `factoryVerification` list supplies no verification proof. The reviewer independently inspects addressed claims and disputes, can reject unsupported evidence/new defects/regressions, and can accept a justified dispute. Merely providing complete JSON never grants approval or a commit.

## Inspecting a rejection

On the run page expand **Attempts**, **Executions** and **Reviews**:

- A `review-rejected` entry names the rejected verdict and current checklist IDs.
- `task-review-handoff` / `incomplete-handoff` explains missing IDs, required fields or source unavailability. That attempt has no corresponding new review execution.
- `task-review-handoff` / `blocked-handoff` lists the blocked IDs. No further full verification or review is dispatched for that attempt. This includes a blockage declared by an inner repair after earlier failed commands; the earlier checks remain visible.
- Factory verification output remains separate; a successful build or old suite does not prove a newly required test was written.
- Later attempts receive previous diagnostics plus the current authoritative checklist. Exhaustion follows existing task failure/replan policy; the gate does not assert that the agent made no semantic progress.

## Replan reset boundary

After **two ordinary rejections of the same task**, if the final attempt was rejected by an authoritative ordinary review, the existing replanner may be asked for a bounded decision. This is #53's review-exhaustion policy, not a second retry workflow. Rejection count triggers consideration, not a finding of stagnation. Give the latest effective blocking IDs specific replacement owners, or name the operator decision required. If no capacity is left, report the open IDs without dispatch. See [When a task fails](../README.md#when-a-task-fails) for the lifetime budget and verification-overlap policy.

The replanner can inspect the failed task's uncommitted files. If ordinary task review rejected the final version after all configured factory verification commands passed (with at least one command configured), a nonempty replacement plan may retain those edits only with matching pre-verification and reviewed trees and a validated checkpoint at the accepted HEAD. The checkpoint is validated again before installation and first implementation dispatch. Earlier green attempts, quick checks and agent claims are not verification. The replanner receives the uncommitted paths and authoritative blockers separately from historical attempts. Each replacement receives its own stored assignments in the task block, whether edits are retained or reset. The replanner is told to plan only remaining work if it returns replacement tasks. Retention does not skip fresh verification or review, and later tasks do not receive the handoff as their own.

Otherwise, installing a replacement plan resets the worktree to the last committed task. Required uncommitted implementation and newly created tests will disappear; planning and implementation instructions require recreating them from the committed baseline. A readable unsolvable decision also resets failed-task edits, even when verified. An empty plan cannot discharge a current blocker. Finished commits remain. Manual retry/resume and failures without a replan retain their existing behavior.

Schema version 27 adds nullable task-local blocker assignments. No historical feedback or decisions are rewritten; older tasks without assignments remain readable. Failed factory runs completed externally retain their original recorded state unless a separate supported operator action changes it; implementing this feature does not retroactively mark run #69 successful.
