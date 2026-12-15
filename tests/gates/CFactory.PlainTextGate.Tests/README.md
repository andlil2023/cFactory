# Plain-text final-repair release gate (#150)

Run from the repository root with its .NET SDK and Python 3 (standard library only):

```sh
python tests/gates/CFactory.PlainTextGate.Tests/run.py --trx plain-text-gate.trx
```

The TRX argument is optional and saves the **test runner's** results, not a report supplied to the factory. The runner exits nonzero for failures, missing/skipped rows, or an incomplete matrix. For a single layout while debugging, use e.g. `dotnet test tests/gates/CFactory.PlainTextGate.Tests --filter "DisplayName~compiler-before-status"`; that is not a gate pass. This project is deliberately **outside** `CFactory.slnx`: the ordinary CI suite tests shipped behavior; this separate request-boundary gate runs after the ordinary solution tests in Windows CI. Run both before assessing a release.

## What one row checks

The host scheduler harness creates a fresh temporary SQLite database, pilot repository configuration and worktree. Both arms disable `autoFinalVerificationRetry` to isolate repair delivery; the scripted second pass belongs to the repaired candidate, not an unchanged-candidate retry. Two scripted final commands are durably enrolled; neither supplies structured evidence. On candidate A, check `one` passes with a distinct diagnostic and check `two` exits 1 with the selected transcript. The test checks the persisted invocation, candidate, ordered outcomes and raw output before interpreting any repair result.

* **automatic:** omit `autoFinalSuiteRepair` from the configuration file and start the scheduler. No operator retry. A default-off version must fail this row for missing dispatch, not skip it.
* **manual-reopen:** write an explicit `autoFinalSuiteRepair: false`, wait for the failure, close and reopen the SQLite store and scheduler, and invoke one operator retry.

The receipt is the active `<task>` inside the second **implement agent request**. A stored task or a successful retry alone is not delivery. The description must identify the failed check unambiguously and contain the required verbatim lines/contiguous blocks. Across all string values in the active task (including nested evidence), the test rejects the passing command’s marker and counts verbatim output rows, including repetitions, against 100. The separate plan block is not counted. On a delivered request it checks the audit counts, the actual ordered command and argument calls during candidate B’s final verification, and their persisted outcomes. The agent and commands are scripted, not real subprocesses. No service, credentials, historical database, network worker, or operator-owned run is required.

The 12 paired layouts cover compiler errors before and after passing status lines, an unclassified command tail, fitting assertion groups, named assertions among stacks, uncoded failures versus positive and negative test-status wording, two distinct status floods, and numbered inventory errors. Two additional manual-only layouts check capacity boundaries: all 100 distinct errors must survive alongside one discardable status line, and both distinct split assertions must survive when one of them is printed 25 times. Each fixture's required records demonstrably fit within 100 lines. A passing fixture sanity check is not a passing receipt.

## Reading the result

Four grader controls must pass separately from the 26 receipts: a wrong failed-check label, conflicting headers, passing or excessive output in nested evidence, and a duplicate/wrong-order rerun. Counts are **per row**, not mutually exclusive. `delivery` means no single repair request was available to grade. `identity` or `attribution` means the request didn't label the failed check as expected or copied the passing command's marker. `inclusion` means required evidence is absent or a required block was broken. `budget` means the receipt contained more than 100 verbatim output lines. The TRX contains the per-layout assertions.

On the baseline `e4e83b0`, the original 13 manual rows delivered the required evidence from the correct command but exceeded 100 output lines. The subsequent repeated-assertion case caught a selector that spent its budget on 25 identical blocks. With scoped manual selection all 14 manual rows should pass. All 12 automatic receipts must pass with the key omitted; the runner exits zero only for the complete green matrix and controls.

A pass is evidence for these plain-text receipts only. It does not replace the rest of the diagnostic cases, task-time method selection, real checker/worker evidence, restart and cancellation coverage, or the normal review and release checks.
