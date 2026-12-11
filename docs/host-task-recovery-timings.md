# Host task recovery test timings (#95)

The recovery scenarios used to share one xUnit class. The test-only change
leaves 21 cases in `TaskRecoveryTests` and moves 10 each into
`TaskRecoveryReplanTests` and `TaskRecoveryVerificationTests`. xUnit can overlap
these three classes without a change to the runner configuration. The class
names match their filenames for diff-based test selection. The harness also
writes the same repository-local Git settings in one file write instead of
launching four `git config` processes per case.

## Method

Baseline: `35cc95eafef48618c62d732166b68833de39c0c1`, in a detached worktree.
The candidate was an uncommitted patch based on that revision, measured in the
original checkout. In the file order `TaskRecoveryHarness.cs`,
`TaskRecoveryTests.cs`, `TaskRecoveryReplanTests.cs`,
`TaskRecoveryVerificationTests.cs`, the measured Git blob IDs are
`32bc442f43fbc72ce4350e1c48979864d11f4e7e`,
`ffb00cbbf5c52a4557800711a70f498e29015a9f`,
`37b41185fc6defc22ff07ec639eb77ce6fa2fb57`, and
`efdf34614d7b4ca2f2cb7c83df2bad95e27754dd` (`git hash-object`).

Runs used the same Windows machine (build 26300, 24 logical processors), .NET
SDK 10.0.404, Git 2.56.0.windows.4, and default xUnit settings. NuGet caches were
not cleared. Each variant was built in Release, then ran an excluded isolated
Host warm-up, two isolated Host runs, and two full-solution runs. The baseline
ran first, not interleaved with the candidates, to inform the changes. Benchmark
invocations did not overlap each other. Background load was not controlled or
sampled. Each invocation used a fresh results directory outside the checkout.

```powershell
dotnet build CFactory.slnx -c Release --nologo -nodeReuse:false -p:UseSharedCompilation=false
dotnet test tests/CFactory.Host.Tests/CFactory.Host.Tests.csproj -c Release --no-build --nologo -nodeReuse:false -p:UseSharedCompilation=false --logger 'trx;LogFileName=results.trx' --results-directory <results-dir>
dotnet test CFactory.slnx -c Release --nologo -nodeReuse:false -p:UseSharedCompilation=false --logger 'trx;LogFilePrefix=results' --results-directory <results-dir>
```

## Results

Wall times are seconds from process launch through exit, including per-test
setup and cleanup and, for the solution command, normal build overhead. All
listed invocations passed with no skips. The first build after extracting the
classes failed on a missing SQLite namespace import and was fixed before any
run of the split candidate; no measured test run was discarded.

| Variant | Host warm-up | Isolated Host (two runs) | Host mean | Solution (two runs) | Solution mean |
| --- | ---: | ---: | ---: | ---: | ---: |
| Baseline | 258.6 | 269.6 / 282.6 | 276.1 | 359.9 / 359.7 | 359.8 |
| Git setup only | 247.4 | 267.1 / 275.6 | 271.3 | 291.4 / 335.0 | 313.2 |
| Git setup and class split | 205.5 | 208.3 / 188.2 | 198.3 | 288.6 / 303.9 | 296.3 |

Isolated Host wall time fell by 77.9 s (28%) from baseline and by 73.1 s
(27%) from the Git-only variant in these runs. The solution mean fell by 63.5 s
(18%) from baseline, but the Git-only solution samples varied substantially and
the split samples fall within their range. The experiment does not isolate a
whole-solution speedup from the split or predict results on other machines.

| Class | Cases | Baseline isolated case sum (s) | Split isolated case sum (s) |
| --- | ---: | ---: | ---: |
| `TaskRecoveryTests` | 41 → 21 | 220.8 / 230.5 | 160.7 / 141.0 |
| `TaskRecoveryReplanTests` | 10 | — | 127.7 / 101.4 |
| `TaskRecoveryVerificationTests` | 10 | — | 124.7 / 96.8 |
| Host TRX span (not a case sum) | 1,045 | 269.0 / 281.8 | 207.2 / 187.3 |

TRX timestamps show the old recovery class executing serially for about
221–230 s of the isolated Host runs. Individual case time can increase under
concurrency: the slowest recovery row in the two isolated runs took 10.6 and
11.7 s at baseline, versus 39.8 and 19.9 s after the split. Workspaces also took
about 2m41s and 3m03s in the split solution runs versus 2m26s and 2m21s at
baseline. Lower process latency is not lower CPU usage; setup, scheduler waits,
reopen, and teardown were inspected in source but were not separately profiled.

## Coverage and isolation

All 16 recovery test methods, including bodies, attributes and theory data, were
compared against the baseline and are unchanged. TRX comparisons used the
multiset of assembly, class, full test display name (including theory arguments)
and outcome. Normalizing only the two class moves gave identical inventories:
1,045 Host cases in each measured Host run and 3,113 cases in each measured
solution run. This comparison included the linked Dashboard cases and the Core
`PiQuickCheckTests` in Host, separately from their original assemblies.

The harness is shared as code, not as an instance. Every case creates a unique
temporary root, repository, database, worktree tree, configuration, runner,
notifier and scheduler. The same-repository race still operates within one case
against the same harness. The groups open no network listeners and change no
process-wide environment. The existing explicitly serialized environment
collection stays unchanged. On reopen and teardown, the harness cancels and
joins its scheduler before disposing its store. SQLite pools use connection
strings containing distinct database paths; the existing process-wide
`ClearAllPools` can still cause connection churn in concurrent cases. Pool,
retry, timeout, and cleanup behavior is unchanged, and the repeated runs found
no failures; this does not prove that more concurrency would be safe or faster.

No production, CI, or Factory verification settings changed. Raw test results
are retained locally outside the repository. This is a local performance
comparison, not a hosted CI result or an instrumented lifecycle profile.
