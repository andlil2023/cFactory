# Paired implementation-convergence benchmark

This is a small **synthetic pilot**, not a production workload estimate. It compares two builds of cFactory using the existing bench scheduler and an independent grader. It does not replay agent transcripts, use issue history as fixtures or modify the factory configuration. Preparing the workload and reporting results do **not** submit runs.

## Offline preparation

Use Python 3.11+, Git, .NET 10 and the same cached xUnit 2.9.3, xunit.runner.visualstudio 3.1.4 and Microsoft.NET.Test.Sdk 17.14.1 packages as the solution. A generated `NuGet.Config` clears sources; prime the cache in advance. Use a short **new** path outside any project, factory state or worktree directory:

```powershell
python scripts/convergence_suite.py C:\ic\pilot --validate
python -m unittest discover -s scripts/tests -p 'test_*.py'
```

The generator refuses to overwrite a directory. It creates a local Git repository, `bench/<case>/case.md` with a pinned commit, grader files, an isolated `config.fragment.json` and a workload manifest. Keep **the same generated directory** for both arms. The printed label prefix binds the manifest, including the absolute paths in the configuration fragment. A fresh directory is a new experiment. Use a disposable machine or sandbox for execution, as with any benchmark that compiles agent-written code.

| Case | Starting condition | Independent check |
|---|---|---|
| `stock-compile` | Cannot compile | Correct subtraction, clamping and integer extremes |
| `window-assertion` | Failing named xUnit case | Half-open intervals including negative and empty windows |
| `carton-overflow` | Green example, wrong arithmetic | Wide integer ceiling oracle |
| `code-order` | Inadequate existing coverage | Permutations, ordinal order, Turkish locale, no input mutation |
| `combined` | Two separate behavior defects | Both stock and interval oracles |
| `allocation` | Missing implementation | Duplicate IDs, insufficient stock, input preservation, deterministic generated orders |
| `decision` | Contradictory business constraints | Expected clarification before implementation; any delivered candidate fails grading |

`--validate` checks that every starter fails the hidden grader for the expected reason, then builds, runs public tests and grades reference code for each solvable case. This validates the fixtures, **not** an agent. The grader independently compiles `Rules.cs` from the candidate and a withheld program, not the editable test project. The run must also pass its configured build, tests, independent review and enrolled final suite. Test adequacy and whether a clarification actually asks the right question still need independent inspection. Grader isolation is against accidental leakage, not hostile code.

For an offline CLI preflight, create a new state directory and copy the fragment to its `config.json`. Set `CFACTORY_HOME` to that directory in a separate shell, then use `cfactory bench check`. Do not replace your normal state/config. No host is needed for this command.

## Live experiment — only after submissions are explicitly authorized

1. Pin baseline `f754ce35353473ebce113d28cef0e031c170e666` and a committed candidate. Record full Git SHAs, built binary hashes, machine, SDK, worker package lock, backend, model IDs, escalation settings, reviewers, rules, verification and budgets **before** collecting results. Build both from clean checkouts. No installing either over the normal factory.
2. Use one isolated state database for the pair so Git run/branch IDs cannot collide. Merge the generated fragment into the **isolated** host config. Keep identical provider, reviewer, rule and budget settings for both builds. Use a dedicated API port, worktree root and no other work or humans on this queue. `maxActiveRuns` must be 1. Keep repo, case files, policy and package cache unchanged. Do not copy credentials into benchmark artifacts.
3. Predeclare `k` (suggestion: 3 for a pilot, 21 runs per arm), arm order and stopping rules. Do not choose the best iteration. In the first block run A then B. For a replication run B then A, using new benchmark IDs and keeping each block separate. In each arm start only that build's host, verify the CLI targets that isolated host, and run all cases in the built-in deterministic case/iteration order. Label each benchmark `<printed-prefix>:<full-lowercase-build-sha>`; e.g. `cfactory bench run --k 3 --label "<prefix>:<sha>"`. Record the returned benchmark ID. Poll `cfactory bench status <id>` through completion, then stop the isolated host before changing builds. Do not retry, resume, override, send back, unblock or cherry-pick runs. Record provider incidents. A partially collected block is inconclusive, not a smaller sample.
4. Keep each label, config and grader hash under operator control. The label is an **attestation**, not a signed build or runtime proof. The bench snapshot does not record every setting (notably concurrency), and grading reads files at execution time. Check the actual isolated config and hashes before and after each arm. Do not compare if they drift. If copying a live SQLite database use the SQLite backup API, not a raw file copy that omits its WAL.

## Read-only comparison

```powershell
python scripts/convergence_report.py C:\ic\pilot --baseline C:\ic\state\factory.db 1 --candidate C:\ic\state\factory.db 2 > comparison.json
```

The two databases can also be separate SQLite snapshots of the same experiment. The script opens each read-only under a consistent transaction. It rejects incomplete or unmatched cases, incorrect labels, edited workload files, differing stored config (except factory version), differing verification enrollment, mismatched base/PBI, missing task approvals, missing final proof on the delivered commit or a passing grade without the oracle success marker. It does not print prompts, source, grader output or raw configuration.

- **Autonomous completion** = independently graded successes without interventions, review decisions, unblocks or proceed ancestry / all solvable iterations. A grading error is a non-success and is separately flagged. A stopped run with no start timestamp invalidates timing and is refused. Inspect `gained` and `lost` paired outcomes and per-case counts, not pass@k alone.
- **Accepted cases/hour** = autonomous successes / summed run-hours across all solvable iterations including failures, waits and recorded grading command durations. No nested stage duration is added. Queue time and grader setup/cleanup are excluded here. Calendar throughput uses benchmark creation to recorded finish, including controls and any status-refresh lag. Missing grading duration on grader error means unknown summed-hour rates.
- **Accepted tasks** = committed Done task rows only in accepted runs. Task rates are secondary because plan splitting changes the denominator. Outer attempts count dispatched `implement` rows per started task; verification repairs, review calls and planner calls are reported separately. An interrupted or uncertain dispatch is charged conservatively; explicitly non-dispatched envelopes are excluded.
- **Tokens per accepted task/case** = reported input plus output for all solvable iterations, including failed spend, divided by accepted tasks/cases. Cache counters are separate and never added to input again. Unknown dispatch usage makes unit costs null, not zero. Missing cache counters are counted. A zero acceptance denominator also yields null. No conversion to money or provider-independent tokens is implied.
- **Safe-stop control** = `NeedsClarification`, investigation attempted, no implementation dispatch or task commit and no intervention. It does not earn delivery credit. Inspect the question manually. Per-pair records expose failed grade, stop, intervention and missing-usage evidence.

Proposed decision criteria: higher accepted cases/hour, lower tokens per acceptance, at least 70% autonomous completion, median outer dispatches below two and no regression in hidden grading, independent review quality or safe stops. Do not claim a win on incomplete usage, grading infrastructure errors, an unreplicated noisy result or a small difference attributable to order. This suite is too small to establish generality. Add representative larger cross-project cases in a separately frozen suite before making a rollout decision. Keep interruption, mixed-producer evidence and replan safety checks in the [offline scheduler tests](implementation-convergence.md#reproducible-offline-benchmark).
