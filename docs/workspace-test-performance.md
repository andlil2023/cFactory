# Workspace test performance

## Baseline status

The comparable pre-change baseline is **not captured**. The requested protocol is a Release build followed by repeated timed, unfiltered runs of `dotnet test tests/CFactory.Workspaces.Tests/CFactory.Workspaces.Tests.csproj -c Release --no-build --nologo --logger trx`, with a distinct results directory for each run. Record the starting revision, actual SDK and Git versions, host, load, cache and warm-up conditions, runner parallelism, command lines, outcomes and elapsed times. Retain the TRX files locally and aggregate individual results by case (including theory arguments) and class; preserve case identities for comparison after classes move. The SDK requested by `global.json` is 10.0.404 with `latestFeature` roll-forward, not necessarily the SDK actually used.

The available factory interface permits only named checks, without custom commands or arguments for configuration, timing, logging or results directories. The following checks were requested before fixture or scheduling changes:

| Named check | Reported result | Reported elapsed |
| --- | --- | --- |
| `workspaces-build` | passed | 8s |
| `workspaces-snapshot` | passed | 15s |

The interface did not report their underlying commands, configuration, case inventory, per-case results or timing boundaries. These figures are check elapsed times, not an isolated Release suite baseline, and must not be used for a before/after speedup calculation. The private baseline TRX mentioned in the issue was not available in the worktree. The revision, actual SDK and Git versions, host/load and cache conditions are unknown. No measured repetitions of the requested protocol were possible through this interface.

The issue's approximately 2m21s observation and class duration totals are historical context, not a comparable baseline for this environment. A later comparison needs an actual matched baseline series and must separately label assembly wall time, summed test durations and full-solution elapsed time. Do not infer the operator's five-minute workload from these observations.
