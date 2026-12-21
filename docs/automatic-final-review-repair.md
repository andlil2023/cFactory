# Automatic final-panel repair ownership

Automatic allocation does not judge or dismiss findings. Rule-bearing findings are treated as equivalent only when every structured case agrees on all four anchors. Field-edge whitespace is trimmed; whitespace inside values is preserved. A case may be on one line:

`Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: reviewer-specific detail`

The reviewer prompt requests separate lines, with explicit anchors inside Proof (only when supported by evidence):

```
Case: provisional callback
Expected: defer notification
Proof: Proof target: callback test; Proof boundary: before commit; reviewer-specific detail
```

The optional final Proof detail is not an anchor: two reports with the same four anchors can share an owner even if one says `Proof: assertion detail` and another supplies a different assertion or observation. The checklist retains each original member, binding its reference and reviewer to its location, proposed fix and proof details; grouping does not substitute one member's proof for another's.

Proof detail cannot hide another labeled case or outcome. For example, this is **not** equivalent to the clean inline example above:

`Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail; Expected: notify immediately`

The trailing `Expected:` contradicts the earlier outcome and is ambiguous, not disposable detail. A labeled `Case:` or `Expected:` inside Proof likewise prevents a shared key, even if it repeats an earlier value; proof text cannot supply a missing outcome. Duplicate or conflicting proof anchors also prevent sharing.

Case sets are compared in their entirety, independent of order; values are otherwise compared literally, not by guessing synonyms. Different decision-rule prose is allowed. For example, changing `provisional callback` to `final callback`, or `before commit` to `after commit`, prevents a match. Missing, duplicate, malformed or conflicting structured entries cannot establish equivalence and leave rule-bearing findings separate. A finding is never split across tasks.

## Batching edits without equating findings

After exact grouping, two or more singleton checklists from the same or different reviewers can share one writer when they each have complete proof anchors and explicitly name the same repository-relative `file`, `criterion` (a test criterion in the current specification), and `repairTest` (fully qualified existing test method, without arguments). A common test target is an edit location, not a finding identity. Keep every finding ID, reviewer, case, expected outcome and proof boundary, even when the wording or cases differ. Each ID still requires a disposition; normal checks, independent task review and panel re-review still apply. The factory does not infer a shared target from similar prose or nearby line numbers.

For shared test edits only, a standalone `Case:` or `Expected:` line may contain semicolon-separated prose such as `Expected: int.MaxValue; input unchanged`. Each segment must be nonempty and the continuation must contain no colon. Labeled fields still use the normal proof parser. This does not change exact grouping or allow missing proof anchors.

## Repair execution and recheck

Automatic and explicit panel send-backs carry the union of completed ordinary tasks' execution requests. The allocator stores them with the assignment, excluding manual observations, superseded work and final-command repair hints. The unit of deduplication for a case is the full project, method and runtime case name. Previous pass results are never copied. Legacy repairs reconstruct missing requests from completed tasks.

Each repair check pass, even on a clean tree, captures compatible configured test reports in a private directory. This includes newly written tests not named by the original plan. Impact selection retains its scope and includes inherited direct requirements. A supplied `repairTest` is an edit location, not a requirement to keep that exact method name. The independent reviewer sees all assigned claims, current-pass evidence and lookup results; only that reviewer judges whether renamed, split or newly added assertions prove the behavior. A command exit code is not an individual outcome. If the SHA is unchanged, the existing independent final pass for that SHA remains eligible; a new SHA requires its own final verification before re-review.

In task review, `missingExecutionEvidence: true` on an independently grounded must finding stops writer retries and replanning. Separate actionable findings remain outstanding. A validated dirty checkpoint can be resumed for fresh checks and independent review, not another edit. Recovery rebinds the saved panel dispositions to the assignment and carries outstanding review findings forward. Claims are untrusted, not outcomes. A missing or mismatched handoff does not authorize a commit.

`missingExecutionEvidence: true` on a blocking panel finding or unmet criterion identifies a factory proof problem, not an edit request. It prevents automatic allocation for that round, including mixed rounds. An explicit send-back selecting that item is refused before any decision or task is stored. The candidate and findings remain available for investigation. Missing tests or inadequate assertions are still actionable defects. Advice cannot mark proof missing and a criterion cannot claim both `met: true` and missing proof.

Findings without exactly one usable Decision rule retain the legacy loose-finding bucket; placing them together is legacy handling, not a decision that their obligations are equivalent. Unmet criterion verdicts remain context for each task. Manual send-back uses the existing checklist renderer and is not partitioned by this rule.
