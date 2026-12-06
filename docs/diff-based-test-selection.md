# Diff-based task test selection (issue #68)

This is an **opt-in pilot for cFactory's six xUnit projects**, built on #67's
VSTest discovery, method isolation and TRX reconciliation. Other repositories
and repositories without `testImpact` retain the existing workflow.

## Configure

On the cFactory repository entry, add `testImpact` with:

- `replaces`: names of existing `dotnet test` verify commands. Only these commands
  are removed from **task** verification. Build, lint and all other configured
  checks keep their order and behavior. Keep the original full `verify` suite.
- `assignedProjects`: initial project names, for example `["CFactory.Core.Tests"]`.
- `projects`: exactly `CFactory.Agents.Tests`, `CFactory.Core.Tests`,
  `CFactory.Dashboard.Tests`, `CFactory.Host.Tests`, `CFactory.Storage.Tests`, and
  `CFactory.Workspaces.Tests`. Each value is a trusted #67 discovery target:

```json
{
  "projectPath": "tests/CFactory.Core.Tests/CFactory.Core.Tests.csproj",
  "framework": "net10.0",
  "assemblyPath": "tests/CFactory.Core.Tests/bin/Debug/net10.0/CFactory.Core.Tests.dll",
  "consolePath": "C:/Program Files/dotnet/sdk/10.0.100/vstest.console.dll",
  "adapterPath": "tests/CFactory.Core.Tests/bin/Debug/net10.0/xunit.runner.visualstudio.testadapter.dll",
  "runSettings": "<RunSettings><RunConfiguration><TargetFrameworkVersion>.NETCoreApp,Version=v10.0</TargetFrameworkVersion></RunConfiguration></RunSettings>"
}
```

Repeat the target for each of the six projects with its own project/assembly/
adapter paths. Paths are absolute or relative to the **task worktree**, not the
original checkout. Use the installed SDK console path. The adapter directory must
contain exactly the configured adapter, as required by #67. The selected projects
are built to the configured assembly directory before discovery; existing stale
assemblies never substitute for building the delivered change. Preparation/build
cost is included in targeted execution time. These targets are host configuration,
not paths or commands chosen by an agent. The original test commands' extra flags
are not replayed for selected execution: use target runsettings for test settings.

`review` must remain enabled. New submissions/proceeds/bench runs automatically
enroll the original full suite in the independent committed-candidate final gate;
`finalVerification` need not also be set. Already-started, unenrolled runs cannot
switch to selected execution: submit a new run. No local machine configuration is
changed by implementing this feature.

The `test-impact` agent role defaults to the review model; optionally configure
`models.test-impact` (Claude) or `pi.models.test-impact` (Pi).

## Task boundary

After implementation and configured non-test checks, a dedicated read-only agent
gets the actual uncommitted task diff, linked criteria and assigned/pilot projects.
It reads dependencies and tests, optionally using existing per-test coverage; no
coverage history is required. Individual consumers in another pilot project may
be selected with a concrete dependency, AC or coverage reason. It cannot run tests
or edit files. Implementation quick checks are never authoritative evidence.

The structured response distinguishes behavioral changes, no-impact explanations,
selected test identities/reasons/AC mappings, and explicit test gaps. Every linked
AC needs a test mapping. Empty selections require both a nonbehavioral explanation
and no uncovered linked AC. Missing focused tests, failed builds, failed/skipped/
missing/unexecuted selected tests and malformed selections reject the pass through
the ordinary implementation repair/attempt/replan budgets. There is no waiver on
exhaustion. Each repair runs a fresh selection against the new diff. A changed diff
during selection/build/execution also rejects the pass.

#67 executes methods (including all theory siblings when a case requires group
fallback), never a project/suite fallback. The factory reconciles actual results
and passes an AC-to-test/outcome map and separate regressions to normal task review.
Review must check that the tests actually demonstrate their mapped ACs, as well as
selection reasons and no-impact explanations. Passing test names alone do not
prove acceptance. Selection input and evidence are durable execution output events.

## Final boundary and confirmed misses

After all tasks are integrated, the independent final gate runs the original full
configured suite on the committed candidate. Pilot dotnet-test invocations also
write invocation-local TRX results for failure identity capture; no extra suites
are run for measurement. Missing/unreadable failure identities are not guessed.

An explicit retry after a pilot final-suite failure creates an ordinary repair
task instead of only rerunning the failing suite. During its verification, a
read-only miss-review agent receives actual failed tests, original accepted task
selections, task commits, and saved task diffs. A confirmed miss requires an actual
unselected failing test, an original task, specific changed code, a causal failure
mechanism and a relevance explanation. An executed method's theory sibling is not
unselected. Unrelated or unexplained failures are excluded. Confirmation is an
agent's source-grounded adjudication, not a statistical inference from a red suite;
its trace is retained for audit. No permanent selection rules are created.

## Evidence and net cost

```powershell
python scripts/test_impact_report.py "$env:LOCALAPPDATA/cFactory/factory.db" 123
```

The offline, read-only JSON report includes every attempt's actual AC outcomes,
separate regression evidence, deduplicated confirmed misses, selection time,
targeted preparation/execution time and gap-retry overhead. The latter is the
elapsed retry interval **before** the next selection, excluding selection and
execution already counted separately. The total therefore does not count retry
selection/execution twice. Initial non-test checks, unrelated review retries and
the final suite are outside that task-test optimization total. Retry elapsed time
can include scheduler/provider waiting; it is wall-clock cost, not model CPU time.

Where available, the report finds an earlier clean successful run of the same repo
with an identical durable full-suite configuration and no pilot evidence. It
compares task-test verification time per task, explicitly not a paired workload
experiment. Incomplete/failed historical command boundaries or absent snapshots
produce **baseline unavailable**. The report never launches extra task suites.
