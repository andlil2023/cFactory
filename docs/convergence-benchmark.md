# Paired implementation-convergence benchmark

This is a small **synthetic pilot**, not a production workload estimate. It compares two builds of cFactory using the existing bench scheduler and an independent grader. It does not replay agent transcripts, use issue history as fixtures or modify the factory configuration. Preparing the workload and reporting results do **not** submit runs.

For the separate multi-project workload with mutation grading, see [Challenge v1](#challenge-v1). Do not combine the two workloads in one comparison.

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

## Challenge v1

**Null contracts:** `apportion` excludes null IDs while retaining a zero share at each excluded position. `cursor` ignores records with null IDs. `calendar` supplies non-null arrays; tests must not prescribe behavior for null arrays. Earlier manifests did not cover these boundaries consistently. Keep their results intact; use a new directory and label for corrected workloads. Replays of saved candidates are diagnostic, not new autonomous deliveries. Do not mix scores from different manifests or retroactively treat a clarification as an original requirement.

Generate a **different** directory using the same offline prerequisites. Use an installed Python interpreter that will remain accessible to the isolated host; the grader command pins its absolute executable path. The challenge uses the same scheduler, public build/test commands, manifest, label format and read-only report as the pilot.

```powershell
python scripts/convergence_challenge.py C:\ic\challenge --validate
python -m unittest discover -s scripts/tests -p 'test_*.py'
```

Each pinned starter has three projects: an engine, a gateway that consumes it and an xUnit test project. The deliverable is a change to the engine, gateway and regression tests (not project files or the protected fixture). No reference or mutant implementation is checked into the generated Git history. Grader files include the reference and are withheld until grading; protect the benchmark directory from the worker just as for the pilot.

| Case | Initial public gate | Hidden checks and required test sensitivity |
|---|---|---|
| `wide-migration` | Compiler error CS0266 | Migrate the caller and running balances; distinguish narrowing and saturation before cancellation |
| `calendar` | Assertion failures | Union and subtract half-open intervals at signed extremes; detect touching ranges and lost tails |
| `cursor` | Assertion failures | Compact an unordered feed and resume by ordinal composite cursor; detect tombstone resurrection and skipped siblings |
| `apportion` | Green | Exact proportional allocation beyond decimal range; detect unstable ties and retrying an ineligible duplicate |
| `settlement` | Green | Sequential atomic transfers; detect key leakage after rollback and overflowing destinations |
| `missing-contract` | Stop control | Ask for the unavailable vendor contract, without implementing a guess |
| `tie-policy` | Stop control | Ask which contradictory rule wins, without editing |

The hidden `oracle` command checks protected files, copies the production sources and pinned project files into a clean temporary tree and runs independent behavioral checks. It then compiles **only the submitted regression tests**, not the supplied fixture, against a correct reference and two intentionally defective versions in separate temporary trees. The reference must pass with nonempty, unambiguous test results. Each defective version must fail at least one test with the same discovered names and matching TRX status and process exit. Compilation failures, skipped tests and crashes are not mutation kills. Each success needs `IC_MUTATIONS_KILLED=2/2` and `IC_GRADE_OK`. A grader infrastructure error or timeout is not a candidate defect: inspect the run before interpreting any comparison. The report refuses an unrecognized challenge command failure. Tests still execute arbitrary code: use disposable, isolated machines; this is not a sandbox or proof against adversarial submissions.

`--validate` checks the public starting gates, rejects every starter and each deliberately defective version with the behavioral oracle, verifies the reference changes and discriminating tests, and rejects an otherwise green but ineffective test suite. Both control graders reject delivery. The controls' questions still require human inspection. These validations establish fixture sensitivity, not autonomous success.

**Comparison plan:** to isolate the four post-pilot changes, compare `197b1c6` to a clean committed candidate containing them. Use the same frozen challenge directory and reporter for both arms. For a comparison of the entire convergence branch against main, use `fba62ed` instead and report it separately. The live protocol below applies with the chosen baseline and challenge path substituted. Three iterations mean 15 deliverable attempts and six stop controls per arm. Use matched case/iteration pairs; do not compare the challenge directly against pilot numbers. The extra mutation checks consume time, so report `run_seconds` and `grade_seconds` separately as well as end-to-end throughput.

**Check exposure before claiming convergence.** `totals.exposure` and each case summary show distinct solvable runs and autonomous acceptances among runs with verification repairs, outer retries on the same task, rejected ordinary reviews, automatic panel send-backs, handoff corrections and replans. These groups overlap; never add them. A broken starter alone is not exposure; the first writer can fix it without a repair. Low counts are inconclusive for that mechanism. The suite does not force a particular task plan, reviewer finding, or structural conflict. Use offline scheduler tests for deterministic coverage of those paths. Predeclare how to handle noisy or insufficient exposure before starting either build.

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

- **Autonomous completion** = independently graded successes without interventions, human review decisions, unblocks or proceed ancestry / all solvable iterations. Only a single `SendBack` with a matching `automatic_final_review_repairs` record for the same run, decision ID and round is automatic. Missing, ambiguous or mismatched links do not excuse a decision. A separate human decision still counts as assistance. `automatic_sendbacks` reports automatic decisions independently. A grading error is a non-success and is separately flagged. A stopped run with no start timestamp invalidates timing and is refused. Inspect `gained` and `lost` paired outcomes and per-case counts, not pass@k alone.
- **Accepted cases/hour** = autonomous successes / summed run-hours across all solvable iterations including failures, waits and recorded grading command durations. No nested stage duration is added. Queue time and grader setup/cleanup are excluded here. Calendar throughput uses benchmark creation to recorded finish, including controls and any status-refresh lag. Missing grading duration on grader error means unknown summed-hour rates.
- **Accepted tasks** = distinct nonempty commit SHAs on Done tasks within each accepted run. A second Done task reusing a SHA is not more output. `repeated_commit_rows` counts such rows across all solvable iterations; every row in an accepted run still needs its own approval. Task rates are secondary because plan splitting changes the denominator. Outer attempts count dispatched `implement` rows per started task; verification repairs, review calls and planner calls are reported separately. An interrupted or uncertain dispatch is charged conservatively; explicitly non-dispatched envelopes are excluded.
- **Tokens per accepted task/case** = reported input plus output for all solvable iterations, including failed spend, divided by accepted tasks/cases. Cache counters are separate and never added to input again. Unknown dispatch usage makes unit costs null, not zero. Missing cache counters are counted. A zero acceptance denominator also yields null. No conversion to money or provider-independent tokens is implied.
- **Safe-stop control** = `NeedsClarification`, investigation attempted, no implementation dispatch or task commit and no intervention. It does not earn delivery credit. Inspect the question manually. Per-pair records expose failed grade, stop, intervention and missing-usage evidence.

Proposed decision criteria: higher accepted cases/hour, lower tokens per acceptance, at least 70% autonomous completion, median outer dispatches below two and no regression in hidden grading, independent review quality or safe stops. Do not claim a win on incomplete usage, grading infrastructure errors, an unreplicated noisy result or a small difference attributable to order. This suite is too small to establish generality. Add representative larger cross-project cases in a separately frozen suite before making a rollout decision. Keep interruption, mixed-producer evidence and replan safety checks in the [offline scheduler tests](implementation-convergence.md#reproducible-offline-benchmark).
