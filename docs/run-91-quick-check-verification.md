# Run 91: quick-check scope delivery evidence

## Delivery decision

Issue #94's implementation is retained, not skipped. Factory run 91 ended in
`ReviewFailed` after acceptance round 2 because the final reviewer did not receive
actual focused-regression execution records. That review reported no new code
blocker: elapsed-time persistence and denied-filter assertions were resolved, and
the unrelated scheduler edit was absent from the whole-run diff.

This branch preserves both committed implementation tasks at code revision
`3f1980ce005f0c62edfd24078c73e56ea91777c3`. Manual completion adds only this document
and a sanitized execution-evidence file. No further source or test changes were
needed; `RunScheduler.cs` still has no diff against the task base. The original
Factory run/worktree was not retried, reset, accepted or relabeled successful.

## Feature behavior

A started quick-check summary retains its name, result and elapsed seconds and
adds the trusted relative project, operation and actual resolved test filter.
Configured control characters are JSON escaped so the summary stays on one line.
An allowed override is both dispatched and reported instead of the configured
filter. Build checks do not claim a test filter. Denied requests do not claim an
executed project, operation or filter, consume a launch or perform extra workspace
validation. Results remain exploratory/non-authoritative; they do not replace
verification, task review or final verification.

The SQLite scheduler regression compares the exact first result line received by
the agent to the persisted `quick check: ` event and requires its elapsed seconds.
Failure diagnostics remain bounded and available to the current session, not
appended to the persisted first-line summary.

## Actual focused execution

Command run on the code revision above with .NET SDK 10.0.404:

```powershell
dotnet test CFactory.slnx -c Release --filter "FullyQualifiedName~PiQuickCheck" --nologo -nodeReuse:false -p:UseSharedCompilation=false --logger "trx;LogFilePrefix=focused" --results-directory artifacts/run91-validation/focused
```

The invocation exited zero and produced **38 passed, zero failed/skipped** cases:

| Assembly / class | Passed |
| --- | ---: |
| Core / `CFactory.Core.Tests.PiQuickCheckTests` | 9 |
| Host / linked `CFactory.Core.Tests.PiQuickCheckTests` | 9 |
| Host / `CFactory.Host.Tests.PiQuickCheckDispatchTests` | 15 |
| Host / `CFactory.Host.Tests.PiQuickCheckSchedulerTests` | 5 |

Four other assemblies reported no matching cases, as expected for this focused
filter. Those reports are not counted as passing tests. The nine Core cases
compiled into Host are separately executed linked consumers, not nine additional
unique test bodies.

The complete per-case focused record is checked in at
[`evidence/run91-quick-check-results.json`](evidence/run91-quick-check-results.json).
It joins actual `UnitTestResult` rows to their TRX `TestMethod` definitions and
retains assembly, qualified method, exact theory/case display name, outcome,
duration, test ID and execution ID. It also identifies each source TRX by filename
and SHA-256. No machine name, absolute code/storage path, environment values,
prompts, private database content or raw diagnostic output is included.

In particular, actual passing rows—not prior reviewer summaries—are available for:

- `Serialized_selectors_replace_one_argument_without_changing_the_configured_project_or_filter`
- `Malformed_worker_requests_never_launch_or_take_a_slot`
- `Failing_check_returns_the_full_diagnostic_but_logs_only_its_status`
- `Timeout_and_configured_control_characters_remain_on_one_scoped_line`
- `Failed_Pi_quick_check_is_diagnostic_and_does_not_replace_verification_or_review`

The last row supplies the focused SQLite persistence outcome requested by final
review; the denial and selector rows establish the corresponding dispatch scope.
Passing outcomes prove execution, while the actual test assertions establish what
behavior was checked. They do not independently certify acceptance or coverage.

## Fresh full-solution verification

A separate unfiltered invocation ran on the identical code revision:

```powershell
dotnet test CFactory.slnx -c Release --nologo -nodeReuse:false -p:UseSharedCompilation=false --logger "trx;LogFilePrefix=full" --results-directory artifacts/run91-validation/full
```

It built successfully, exited zero and produced **3,113 passed, zero failed/skipped**
cases across all six test assemblies. Process elapsed time was 378.49s; this is a
verification record, not a performance comparison. Per-assembly counts and source
TRX hashes are included in the evidence JSON. Original focused/full TRX files and
logs remain privately under `artifacts/run91-validation` in the manual worktree.

The evidence file deliberately distinguishes manually executed focused/full tests
from Factory acceptance. Hosted CI and independent PR review must still evaluate
this delivery. The earlier Factory final passes are not being substituted for the
fresh manual run, nor is the failed run being declared successful.

## Follow-up outside this issue

The final-review boundary should receive durable relevant per-test execution
records rather than rely on earlier reviewer prose. This delivery does not alter
Factory review policy or that transport: it supplies the missing records directly
and completes the small observability feature without another unrelated repair.
