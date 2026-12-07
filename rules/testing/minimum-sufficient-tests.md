---
kind: coding
severity: should
---
Inspect existing tests and their assertions before adding cases. If they already prove the observable behavior, add no test. Otherwise, identify what each new case protects: an unverified requirement, a meaningful regression, a distinct boundary or failure, a domain invariant, or a known defect. Test count and coverage percentage are not reasons to add cases.

Extend an existing test when it can clearly express the missing check. Otherwise use the lowest level that can expose the failure. Add a second level only when it protects against a different failure or is explicitly required.

Choose representative inputs from distinct behavior classes and their meaningful boundaries. When cases share the same verification logic, prefer a parameterized test. Drop rows that would catch no different error. Test public behavior, not framework mechanics, trivial accessors or generated code unless there is an application-specific contract at risk.

Where the task changes a domain model, prefer types and invariants that rule out invalid states; validate untrusted input at the boundary rather than adding defensive branches and tests for impossible internal states.

During review, flag fragile or unnecessarily complex tests. When recommending consolidation, name the overlapping cases and the assertion that would still catch the regression. Treat cleanup as advice, not a reason to block an otherwise verified change.
