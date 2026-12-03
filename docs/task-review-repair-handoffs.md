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

A syntactically complete blocked response is still not reviewable. A missing source review cannot be repaired by inventing IDs or claiming a pass.

## Gate and attempt accounting

The existing workspace/no-change and configured verification checks run first. Immediately before ordinary review dispatch:

1. Resolve the same persisted checklist used by the repair prompt.
2. Validate the latest implementer's final response (including the latest in-attempt verification repair, if one ran).
3. For invalid/missing claims, unavailable sources or named impediments, return task-scoped feedback with source `task-review-handoff` and reason `incomplete-handoff`. No review agent runs.
4. The normal outer attempt loop persists that feedback and provides the next attempt, if budget remains. No new inner correction loop or increased attempt/replan limit is introduced.
5. For complete addressed/disputed claims, dispatch independent review normally.

After a handoff rejection, a response-only correction may reuse files already changed by that task when the provider's in-process snapshot exactly matches the previous checked dirty tree for that same task/attempt and the source review still resolves. Workspace validation and every configured verification command still run again. A clean worktree is not accepted merely because JSON was corrected. Ordinary no-change rejections remain final; response-only permission is not inferred across restart or when a matching snapshot cannot be established. Existing provider behavior for unavailable snapshots is unchanged.

First reviews, unrelated verification-only retries, non-task work and panel/final-review fix-round tasks do not acquire this gate or JSON obligation. Existing provider command permissions, verification repair limits and panel allocation/routing remain unchanged.

## What the reviewer receives

The `task_repair_claims` block contains the source review execution, full effective blocker records, complete parsed dispositions and this check pass's actual `factoryVerification` results. It is separate from the older bounded prose `implementer_evidence` summary and is not clipped at that summary's 4,000-character limit. JSON escaping prevents supplied text from closing the block. The projection includes no verification environment dictionaries or expansion values.

All claims are untrusted data. A reference to a test is not evidence that it ran or that it proves the requested behavior. An empty `factoryVerification` list supplies no verification proof. The reviewer independently inspects addressed claims and disputes, can reject unsupported evidence/new defects/regressions, and can accept a justified dispute. Merely providing complete JSON never grants approval or a commit.

## Inspecting a rejection

On the run page expand **Attempts**, **Executions** and **Reviews**:

- A `review-rejected` entry names the rejected verdict and current checklist IDs.
- `task-review-handoff` / `incomplete-handoff` explains missing IDs, required fields, source unavailability or the reported impediment. That attempt has no corresponding new review execution.
- Factory verification output remains separate; a successful build or old suite does not prove a newly required test was written.
- Later attempts receive previous diagnostics plus the current authoritative checklist. Exhaustion follows existing task failure/replan policy; the gate does not assert that the agent made no semantic progress.

No database migration or historical-feedback rewrite is required. Existing records remain readable. Failed factory runs completed externally retain their original recorded state unless a separate supported operator action changes it; implementing this feature does not retroactively mark run #69 successful.
