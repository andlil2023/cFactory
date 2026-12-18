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

After exact grouping, two or more singleton checklists from distinct reviewers can share one writer when they each have complete proof anchors and explicitly name the same repository-relative `file`, `criterion` (a test criterion in the current specification), and `repairTest` (fully qualified existing test method, without arguments). A common test target is an edit location, not a finding identity. Keep both reviewers' IDs, cases, expected outcomes and proof boundaries, even when the wording or cases differ. Each ID still requires a disposition; normal checks, independent task review and panel re-review still apply. The factory does not infer a shared target from similar prose or nearby line numbers.

`missingExecutionEvidence: true` on a blocking panel finding or unmet criterion identifies a factory proof problem, not an edit request. It prevents automatic allocation for that round, including mixed rounds. An explicit send-back selecting that item is refused before any decision or task is stored. The candidate and findings remain available for investigation. Missing tests or inadequate assertions are still actionable defects. Advice cannot mark proof missing and a criterion cannot claim both `met: true` and missing proof.

Findings without exactly one usable Decision rule retain the legacy loose-finding bucket; placing them together is legacy handling, not a decision that their obligations are equivalent. Unmet criterion verdicts remain context for each task. Manual send-back uses the existing checklist renderer and is not partitioned by this rule.
