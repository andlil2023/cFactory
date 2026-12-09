# Cold ownership: paired task-verification measurements

**Result:** `16caf03` correctly selected only the consumer on the first narrowable task. It did not save wall time on this small fixture. Preparing and re-evaluating ownership cost about two seconds. On the next task the candidate could not establish the currency of the restore products and ran the configured solution. Do not present this as a throughput improvement.

## Observations

Same Windows x64 machine (build 26300), .NET SDK 10.0.404. Two paired trials per scenario, reversing baseline/candidate order on the second pair. Eight independent cold Git worktrees and 16 successful task checks. Values are arithmetic means in seconds; scopes below are the recorded `dotnet test` targets, unfiltered in every case. **A** = `A/A.csproj` (one consumer test); **App** = `App.slnx` (both A and B tests).

| Scenario | Revision | Task | Initial SDK evaluation | Cold preparation incl. re-evaluation | Task check wall | Actual dispatch |
|---|---|---|---:|---:|---:|---|
| Narrowable | `2429262` | Cold | 0.64 | — | 4.64 | App, pass |
| Narrowable | `16caf03` | Cold | 0.65 | 1.99 | 6.60 | A, pass |
| Narrowable | `2429262` | Warm | 0.98 | — | 4.11 | A, pass |
| Narrowable | `16caf03` | Warm | 0.99 | 0.00 | 4.46 | App, pass |
| Unsafe | `2429262` | Cold | 0.65 | — | 4.89 | App, pass |
| Unsafe | `16caf03` | Cold | 0.65 | 1.95 | 6.77 | App, pass |
| Unsafe | `2429262` | Warm | 0.99 | — | 4.29 | App, pass |
| Unsafe | `16caf03` | Warm | 1.03 | 0.00 | 4.31 | App, pass |

**Cold + warm totals** (computed before rounding): narrowable **8.74 → 11.06 s** (+2.31 s); unsafe **9.18 → 11.08 s** (+1.90 s). The candidate was slower in both individual pairs for each scenario. With two tiny test projects and two pairs, these data do not establish the break-even point for a larger repository or a cold package cache.

- Baseline cold: missing test imports meant unknown ownership; it dispatched the configured solution without a preparatory restore. `—` means the feature/timer was absent, not a measured zero-duration restore.
- Candidate cold: one bounded restore followed by re-evaluation. The plain solution narrowed to A. In the unsafe fixture B has a reference to Lib conditional on `SolutionName`; standalone evaluations cannot reproduce that context, so the candidate retained App. Preparation in this case was attempted, not skipped.
- Warm: the same worktree and run context were retained after committing the first edit. The baseline narrowed the plain fixture but not the solution-dependent fixture. The candidate recorded `restore-input-freshness-unverified` and used App in both, without a second preparatory restore. This is the cost of the conservative freshness policy, even when only source changed.

## What was measured

The probe builds unchanged against each revision's production `TestImpactCheck`, `GitWorkspaceProvider` and `ProcessCommandRunner`. It runs the named task check directly (no host, agent, or mocked process results). Each fixture has a library, test consumer A and test project B. Each task changes only `Lib/Product.cs`. Both revisions get the same edits and initial Git tree for each scenario. Each cold worktree starts without `bin` or `obj`, with its own copy of an identically prepopulated local package cache and no configured network package source. No OS page-cache flush was attempted.

- Verification command: `dotnet test App.slnx --nologo -nodeReuse:false -p:UseSharedCompilation=false`. The factory adds its normal TRX logger and results directory. A check must return success and produce recorded passing test cases.
- **Initial SDK evaluation** is the sum of elapsed times around the initial `dotnet msbuild` subprocess calls, before any restore; it is not the whole selection phase. On both candidate cold scenarios the second evaluation accounted for about 0.98 s and is already included in **preparation**. Do not add it again.
- **Wall** is elapsed time inside the actual `CheckAsync` call, including workspace checks, selection, preparation if any, SDK build/test and TRX inspection. It excludes probe builds, worktree setup, task edits and the inter-task commit. This is not end-to-end scheduler or final-verification time.

[Raw observations](evidence/ownership-dispatch-pairs.json) include per-command timings and targets, selection and execution times, fallback reasons, and TRX method outcomes. To repeat from a clone containing both revisions, with Python 3, Git, the SDK and the fixture packages available in the local NuGet cache:

```sh
python scripts/ownership-benchmark/measure.py 2429262 16caf03 ownership-rerun.json --pairs 2
```

The driver builds both revisions in temporary clones and measures disposable worktrees. It does not install or restart cFactory, modify factory history, or require access to any previously recorded run.
