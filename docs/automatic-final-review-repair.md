# Automatic final-panel repair ownership

Automatic allocation does not judge or dismiss findings. Rule-bearing findings share a task only when every structured case agrees on all four anchors. Field-edge whitespace is trimmed; whitespace inside values is preserved. A case may be on one line:

`Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: reviewer-specific detail`

The reviewer prompt requests separate lines, with explicit anchors inside Proof (only when supported by evidence):

```
Case: provisional callback
Expected: defer notification
Proof: Proof target: callback test; Proof boundary: before commit; reviewer-specific detail
```

The optional final Proof detail is retained verbatim in the checklist but is not an anchor. Case sets are compared in their entirety, independent of order; values are otherwise compared literally, not by guessing synonyms. Different decision-rule prose is allowed. For example, changing `provisional callback` to `final callback`, or `before commit` to `after commit`, prevents a match. Missing, duplicate, malformed or conflicting structured entries cannot establish equivalence and leave rule-bearing findings separate. A finding is never split across tasks. Original checklist members, including fixes and proof details, remain intact.

Findings without exactly one usable Decision rule retain the legacy loose-finding bucket; this is not an equivalence assertion. Unmet criterion verdicts remain context for each task. Manual send-back uses the existing checklist renderer and is not partitioned by this rule.
