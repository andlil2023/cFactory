# Workspace test performance

## Change and scope

Issue #90 reduces workspace-suite elapsed time without replacing real integrations:

- `TempRepo` normally starts four Git processes instead of seven. After `init`,
  Git checks the generated local config; when the four fixture settings are absent
  and the config has the standard location, one UTF-8-no-BOM append installs them.
  Existing template settings and nonstandard Git directories retain Git's original
  config-writing path. Each case still creates its own repository, index, refs,
  worktree root and initial commit; there is no mutable shared seed.
- The 90 Git cases now occupy five concrete xUnit classes, each in its matching
  filename. A fact-free base owns per-case setup and disposal. xUnit can overlap
  independent classes; no class or collection fixture shares repositories.
- The process-runner collection is explicitly nonparallel because its Windows
  executable-resolution test changes process-wide PATH. The three new fixture
  contract tests also use a nonparallel collection because one changes Git
  environment variables. Both restore their environment changes.
- Real adapter fixtures, production code, existing assertions, cancellation
  deadlines, retry limits, verification configuration and CI scope are unchanged.

## Measurement protocol

Measurements were made on 2026-12-07 on one Windows 11 / build 26200 machine with
16 logical processors, .NET SDK 10.0.404 and Git 2.55.0.windows.5.

| Variant | Code revision | Workspace cases |
| --- | --- | ---: |
| Baseline | `33a0cc43fc81582125af8ebcea394b42ee6d82f8` | 103 |
| Optimized | `98f7213d4c7adc10d39af3ea6f00f820c93d92ac` | 106 |

Each revision was checked out into a separate disposable worktree and built in
Release before timing. NuGet packages were already cached; caches were not purged.
The SDK and xUnit runner defaults were the same, with no custom parallelism or
filter setting. Background machine load was uncontrolled; benchmark processes
were never run concurrently. This is a local warm-cache comparison, not a hosted
CI reproduction or a controlled estimate of CPU work.

Build command, in each worktree:

```powershell
dotnet build tests/CFactory.Workspaces.Tests/CFactory.Workspaces.Tests.csproj -c Release --nologo -nodeReuse:false -p:UseSharedCompilation=false
```

Timed command, with a different results directory for every invocation:

```powershell
dotnet test tests/CFactory.Workspaces.Tests/CFactory.Workspaces.Tests.csproj -c Release --no-build --nologo --logger "trx;LogFileName=results.trx" --results-directory <unique-results-directory>
```

One warm-up was retained for each revision and excluded from the comparison. The
execution order was baseline warm-up, optimized warm-up, baseline 1, optimized 1,
optimized 2, baseline 2. All six invocations passed; no failure was discarded or
retried to obtain these observations. Initial project builds took 8.48s and 7.82s,
respectively; they are outside the timed test-only series.

## Results

Process wall time includes starting `dotnet test` and runner overhead. TRX span
is the interval between the TRX `Times` start and finish. Summed case durations
are individual `UnitTestResult` durations added together, including overlaps;
they are **not** elapsed suite time or CPU time.

| Invocation | Passed | Process wall | TRX span | Summed case durations |
| --- | ---: | ---: | ---: | ---: |
| Baseline warm-up | 103 | 141.17s | not used for comparison | 183.91s |
| Optimized warm-up | 106 | 70.45s | not used for comparison | 298.24s |
| Baseline 1 | 103 | 158.91s | 157.92s | 196.64s |
| Optimized 1 | 106 | 69.20s | 68.11s | 301.23s |
| Optimized 2 | 106 | 80.37s | 79.60s | 331.41s |
| Baseline 2 | 103 | 161.35s | 160.58s | 201.60s |

Mean measured process wall time fell from **160.13s to 74.78s**, about **53.3%**
(85.34s) lower. The measured ranges were 158.91–161.35s and 69.20–80.37s. This
combines the setup and scheduling changes; the experiment does not isolate their
individual contributions. Only two measured repetitions per revision were taken.

Mean summed per-class durations, from the two measured runs:

| Class | Cases | Baseline | Optimized |
| --- | ---: | ---: | ---: |
| GitWorkspaceProviderTests | 90 → 27 | 157.93s | 64.57s |
| GitWorkspaceCreateTests | 21 | — | 60.27s |
| GitWorkspaceDiffTests | 12 | — | 38.54s |
| GitWorkspaceRemovalTests | 15 | — | 39.74s |
| GitWorkspaceSnapshotTests | 15 | — | 50.49s |
| ProcessCommandRunnerTests | 11 | 2.09s | 1.54s |
| SelectedTestExecutionFixtureTests | 1 | 32.75s | 42.43s |
| SelectedTestFixtureTests | 1 | 6.35s | 11.59s |
| TempRepoTests | 3 added | — | 7.15s |

Summed durations increased from 199.12s to 316.32s as more tests overlapped;
individual adapter tests also became slower under contention. The benefit is
lower observed suite latency, **not** a claim of lower CPU/resource consumption.
Results on machines with fewer processors or greater disk/antivirus contention
may differ. The operator's earlier five-minute observation and the issue's
2m21s observation are historical context, not this experiment's baseline.

## Coverage and isolation checks

All 89 original Git test methods, their attributes, bodies and inline theory data
were compared with the baseline source and are unchanged (90 runnable cases).
TRX inventories were reconciled by normalizing only the moved Git class prefix:
every original case name, including theory arguments, remained present in every
optimized run. All original 103 cases passed, plus three new fixture cases for
independent repositories, template configuration and an alternate Git directory.

Every Git test instance owns its own `TempRepo`; the fact-free base creates no
static or collection-owned mutable state. Literal branch names may repeat across
classes because their repository and worktree roots differ. The test creating two
worktrees concurrently in **one** repository retains its original body and still
checks same-repository coordination. Link safety, hook suppression, checkpoint
integrity, index cleanup and cancellation cases remain real Git tests.

Matching class filenames are intentional: the deterministic task selector infers
fixture names from changed test filenames. Keeping all moved classes in the old
`GitWorkspaceProviderTests.cs` would select only the remaining original class.
This layout lets changes to the moved fixture files select those fixtures too.

## Full-solution verification

At optimized code revision `98f7213`, the following commands were run separately;
test commands also used invocation-local TRX output in distinct result directories.

| Command | Process wall | Outcome |
| --- | ---: | --- |
| `dotnet build CFactory.slnx --nologo -nodeReuse:false -p:UseSharedCompilation=false` | 33.75s | Passed |
| `dotnet test CFactory.slnx --nologo -nodeReuse:false -p:UseSharedCompilation=false` | 422.68s | 3,003 passed, no failed/skipped cases |
| `dotnet test CFactory.slnx -c Release --nologo -nodeReuse:false -p:UseSharedCompilation=false` | 436.86s | 3,003 passed, no failed/skipped cases |

These full-solution timings include build/check overhead and other assemblies;
there is no matched full-solution baseline here, so no whole-solution speedup is
claimed. Linked Host fixture consumers were covered in both configurations.

## Evidence and delivery boundary

Raw TRX files, command logs, measurement scripts, environment metadata and JSON
case/class aggregates are retained privately in `C:/cf/workspace-perf-evidence`.
The public document includes only aggregate results and reproducible commands.
To reproduce the aggregation, read all `UnitTestResult` duration/name/outcome rows,
group by declaring class, and separately calculate TRX start/finish and measured
process elapsed time. Do not sum overlapping case durations as wall time.

Factory run #89 completed its first three tasks, then failed at task 4 because
only the original class had authoritative execution evidence. The filename split,
measurements and remaining validation were completed manually on a separate
branch. The failed run and its retained worktree were not reset or relabeled as
successful; these measurements are external completion evidence, not a successful
Factory run. Adapter batching is deferred; re-profile on the intended CI hardware
before expanding the optimization.
