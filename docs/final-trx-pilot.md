# Final verification: opt-in TRX repair evidence

A test-impact-pilot repository can opt in **an individual verify command** by setting `captureFinalTrx: true` on its verify entry. The flag is snapshotted with the enrolled final verification suite. It has no effect on task verification. The checker must run the same tests and return their actual exit code whether or not a result is requested. A wrapper is an ordinary verify entry: do not put it in `testImpact.replaces`, which accepts only `dotnet test` commands.

During final verification only, the opted-in checker receives `CFACTORY_FINAL_TRX_PATH`, the path to an empty temporary file outside the worktree. This variable is reserved for the factory; do not configure or export it yourself. The checker can write one complete VSTest TRX into the file before exiting. Write **in place**; do not rename a report over the path. Do not select the newest report from a workspace directory. For example, a wrapper for a single test project on a POSIX host could do this:

```sh
#!/bin/sh
project=tests/Inventory.Tests/Inventory.Tests.csproj
if [ -z "${CFACTORY_FINAL_TRX_PATH:-}" ] || ! out=$(mktemp -d); then
    exec dotnet test "$project"
fi
trap 'rm -rf "$out"' EXIT
code=0
dotnet test "$project" --results-directory "$out" --logger 'trx;LogFileName=one.trx' || code=$?
if [ -f "$out/one.trx" ]; then
    cat "$out/one.trx" > "$CFACTORY_FINAL_TRX_PATH" || :
fi
exit "$code"
```

A nonzero, non-timeout exit remains a failure. If the VSTest 2010 report has exactly one failed `UnitTestResult` directly under `TestRun/Results`, the factory stores the reported test name and its plain `Output/ErrorInfo/Message` with that command outcome (100 lines total, at most 2,000 characters per line). It does not import TRX stdout, stack traces outside the message, attachments, or passed results. On **manual retry**, the implementation request for the current candidate names the command and contains those lines; the diagnostic retains the row's display name, while the task requires the fully qualified method obtained from its `testId` and matching `TestDefinitions/UnitTest/TestMethod`. This selects the theory method rather than trying to run a display label. Any failed tests identified in that command's console output are also required. The temporary file is not reopened. Automatic repair is off by default.

A missing, ambiguous, malformed, or oversized report (over 4 MiB), or a name/message that cannot fit, falls back to console evidence. For a new pilot command with a nonzero exit, the factory records the range of retained console rows with the failed outcome. Manual retry on the same candidate uses only that command’s rows, even after restart and with TRX capture disabled. A recorded silent failure is labeled as such. The scoped console excerpt is limited to 100 lines and 30,000 characters. When the retained output fits, it is unchanged. Otherwise the factory prefers failure messages, assertion values and distinct errors over repetitive progress, and delivers the selected records in their original order. This heuristic does not determine pass/fail and is not guaranteed to interpret an arbitrary checker’s console format. Timeouts and older failures without recorded ranges retain the legacy console fallback, which can include other commands’ output. Private evidence does not introduce a new public output event or change public test-impact classifications. Repair task descriptions themselves are not secret.

## Opt-in automatic final-command repair

Set `autoFinalSuiteRepair: true` at the factory level to dispatch at most one final-command repair per run. It is independent of `autoFinalReviewRepair`. Only a new, nonzero exit from the enrolled final suite of a test-impact pilot can trigger it. A timeout, cancellation, moved/dirty candidate, or missing command-scoped evidence cannot. Capturing TRX is optional; the same scoped console excerpt is available without it. Older failed runs are not scanned for work.

The automatic task uses the normal implementation and verification loop. Console labels are selection hints. An ambiguous console method needs passing task-time rows from all matching source assemblies; a passing namesake cannot stand in for the failed method. For a supported TRX result, automatic repair requires a passing task-time row for that method from the same worktree-relative DLL path as the failed producer. Rebuilding the DLL at that path is expected; running a newer same-named DLL from another directory is not proof. If the task map discarded duplicate outputs and a console label lacks a TRX producer, the factory leaves the failure for manual handling. The factory checks the definition’s storage, code base and assembly-qualified class when supplied; it does not open paths from the report. An unknown or conflicting producer leaves the run failed without spending the allowance. Manual retry is unchanged. The run also stays failed if the plan has no remaining slot under `maxTasks` (including completed work from earlier plans), or if the failed labels cannot fit the scoped evidence budget. A header can carry its label once instead of repeating it in the worker’s test list: both fields share the line and character limits. The verifier retains the full selection. The original enrolled commands must pass on the repair candidate before normal review or success. A second eligible failure stops with the failed check and prior allocation; an operator can still retry after reopening the store, without restoring the automatic allowance. The allocated repair must produce a change on the failed candidate. Even after a stop and reopen, the factory checks the run branch and its HEAD before redispatch and commits only a direct child of the failed SHA. Its ordinary attempt and review limits apply, but an exhausted repair cannot be replaced with a new planner task that drops the verification obligation. No configured limits change.

The TRX channel is evidence, not a new verification or repair attempt. Run outcome, eligibility, and attempt budgets are unchanged. Do not enable this pilot in an installed factory until its dependencies and the pilot itself have passed review.
