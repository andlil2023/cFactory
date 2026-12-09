# Read-only authoritative test-result lookup

Pi task-review requests now offer `factory_test_results` in addition to the bounded
verification appendix. Query an exact fully qualified runtime method or exact test
case name; follow `nextOffset` for additional rows. The callback is bound to an
immutable copy of this request's current authoritative check-pass evidence, not the
48,000-character excerpt, exploratory quick checks or earlier attempts/runs.

The tool is available only when the host explicitly grants it on a read-only review
request through `AttemptServices` (ordinary task/final-fix and satisfaction review).
It does not add a generic database reader, accept a run/execution ID, run a test,
launch a command, change a file or decide whether a criterion is met. Other backends
and panel requests do not acquire a new shell/tool permission. The Pi worker and
host protocol must be deployed together; SDK dependencies/authentication are unchanged.

Results include command/scope, exact method/case identity and actual Passed/Failed/
Skipped outcome. Pages contain at most 50 rows and 24,000 serialized characters.
Oversized rows are explicitly counted; missing/incomplete source data is not called
complete. `not-observed` and `unavailable` mean unknown execution evidence, not that
a test does not exist or failed. Test identities are data, not instructions. Only a
safe lookup-completed status is added to ordinary execution logs.

This completes a gap left by method priority alone (#125). A first review can inspect
an omitted pass immediately instead of rejecting an otherwise correct implementation
and requiring another code edit merely to reach review again. The no-changes gate,
review severity, verification scope, final gate and retry budgets are unchanged. The
review prompt and tool description ask for a lookup before an omitted-result blocker;
this is not a guarantee of model compliance or independent semantic coverage proof.

## Verification

On 2026-12-09, independent `dotnet test CFactory.slnx`: **2,940 passed, zero failed or
skipped**. `npm test` in the Pi worker: **24 passed, zero failed, two existing
platform-specific skips**. No live model or real credential was used.

The production-path Core regression supplies 3,000 competing rows, confirms the
requested passing row is absent from the actual first-review excerpt, calls the
request-bound lookup, then approves with exactly one implementation/verification
pass and no second/cosmetic edit. Further tests cover immutable source binding,
current-pass isolation, exact identities, theory rows, nonpass outcomes, pagination,
oversized/unknown data, cancellation and hostile protocol arguments. The real Node
subprocess test checks the bidirectional host reply, and the isolated SDK test uses
a fake provider to call the tool and return its final verdict. No verification result
or historical failure is rewritten.
