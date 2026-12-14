# Plain-text final-repair release gate (#150)

Run from the repository root with its .NET SDK and Python 3 (standard library only):

```sh
python tests/gates/CFactory.PlainTextGate.Tests/run.py --trx plain-text-gate.trx
```

The TRX argument is optional and saves the **test runner's** results, not a report supplied to the factory. The runner exits nonzero for failures, missing/skipped rows, or an incomplete matrix. For a single layout while debugging, use e.g. `dotnet test tests/gates/CFactory.PlainTextGate.Tests --filter "DisplayName~compiler-before-status"`; that is not a gate pass. This project is deliberately **outside** `CFactory.slnx`: the ordinary CI suite tests shipped behavior; this is a separate, currently red prerequisite for automatic dispatch. Run both before assessing a release.

## What one row checks

The host scheduler harness creates a fresh temporary SQLite database, pilot repository configuration and worktree. Two scripted final commands are durably enrolled; neither supplies structured evidence. On candidate A, check `one` passes with a distinct diagnostic and check `two` exits 1 with the selected transcript. The test checks the persisted invocation, candidate, ordered outcomes and raw output before interpreting any repair result.

* **automatic:** request the automatic-suite switch and start the scheduler. No operator retry. A version without the switch must fail this row for missing dispatch, not skip it.
* **manual-reopen:** leave the switch off, wait for the failure, close and reopen the SQLite store and scheduler, and invoke one operator retry.

The receipt is the active `<task>` inside the second **implement agent request**. A stored task or a successful retry alone is not delivery. The description must identify the failed check unambiguously and contain the required verbatim lines/contiguous blocks. Across all string values in the active task (including nested evidence), the test rejects the passing command’s marker and counts verbatim output rows, including repetitions, against 100. The separate plan block is not counted. On a delivered request it checks the audit counts, the actual ordered command and argument calls during candidate B’s final verification, and their persisted outcomes. The agent and commands are scripted, not real subprocesses. No service, credentials, historical database, network worker, or operator-owned run is required.

The 12 layouts cover compiler errors before and after passing status lines, an unclassified command tail, fitting assertion groups, named assertions among stacks, uncoded failures versus positive and negative test-status wording, two distinct status floods, and numbered inventory errors. Each fixture's required records demonstrably fit within 100 lines. A passing fixture sanity check is not a passing receipt.

## Reading the result

Four grader controls must pass separately from the 24 receipts: a wrong failed-check label, conflicting headers, passing or excessive output in nested evidence, and a duplicate/wrong-order rerun. Counts are **per row**, not mutually exclusive. `delivery` means no single repair request was available to grade. `identity` or `attribution` means the request didn't label the failed check as expected or copied the passing command's marker. `inclusion` means required evidence is absent or a required block was broken. `budget` means the receipt contained more than 100 verbatim output lines. The TRX contains the per-layout assertions.

On the merged baseline `191d983`: **0/24**. All 12 automatic rows stop after the recorded failure without repair. All 12 manual rows deliver the required lines but include the passing command's output, lack the failed-check label, and exceed 100 output lines. Missing dispatch is not a truncation failure; an over-budget dump containing the cause is not a valid repair excerpt.

A pass is evidence for these 24 plain-text receipts only. It does not replace the rest of the diagnostic cases, task-time method selection, real checker/worker evidence, restart and cancellation coverage, or the normal review and release checks.
