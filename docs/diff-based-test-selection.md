# Per-task test impact selection

At task time the factory runs only the tests that reach the code a task changed. The full configured suite runs once, in the final verification of the run. Selection never widens to the full suite at task time.

## How it works

For each task check the factory:

1. Runs the `verify` commands that `testImpact` does not replace, in their configured order. These include the build that produces the test assemblies. A failure is the attempt's feedback; no tests run.
2. Reads the built test assemblies and the repository assemblies beside them as data (no loading, no execution) and builds a reference map: which test method reaches which production member.
3. Computes the changed members from the task's diff against the task base.
4. Selects the tests that reach a changed member.
5. Runs them on the built DLLs with a VSTest filter (`dotnet test <dll>`), one invocation per test assembly and tier. No rebuild.

Every attempt repeats this from the current worktree. Nothing is remembered between checks or across a host restart.

## Configuration

Add `testImpact` to a repository. It is optional; without it every `verify` command runs per task, which is a configuration choice and not a fallback.

```json
"verify": [
  {"name":"build", "command":"dotnet", "args":["build","CFactory.slnx","--nologo"]},
  {"name":"test", "command":"dotnet", "args":["test","--nologo","--no-build"]}
],
"testImpact": {
  "replaces": ["test"],
  "testAssemblies": ["tests/*/bin/Debug/net10.0/*.Tests.dll"],
  "budgetSeconds": 120
}
```

| Key | Meaning |
|---|---|
| `replaces` | Names of configured `dotnet test` commands that selection replaces at task time. Required, distinct, each exactly one `verify` command. Every other `verify` command still runs per task, in order, and at least one must produce the test assemblies. |
| `testAssemblies` | Required. Worktree-relative glob patterns (`*` within one path segment, `/` separators, ending in `.dll`, no `..`) that name the built test assemblies. If a pattern matches nothing after the other commands ran, the check stops as a tool failure that names the pattern. |
| `budgetSeconds` | Task test budget in seconds, 1 to 3600, default 120. See the budget tiers. |

Every command you want in the final suite must be in `verify`; the final run executes all of it. Older `testImpact.assignedProjects`, `projects` and `standaloneFinalGateEvidence`, and `models.test-impact`, are ignored. Restart the host after changing its configuration.

## Direct and one-hop

A test is **direct** when its code, or a helper in a test project that it calls, references a changed member. Edges from test-assembly code cost nothing, so helpers, fakes and builders in test projects are transparent. Dispatch through a type defined in the repository's own assemblies (a base method to its overrides, an interface method to its implementations) also costs nothing. Dispatch through framework types does not count.

A test is **one-hop** when it reaches a changed member through exactly one production method between the test and the change.

Changed test methods are direct. Tests declared in a task's `evidence.fixtureFiles`, and the failing tests of a failed final run (`RequiredTests`, below), are added to Direct. A `typeof(X)` argument in any attribute on a test method or its class links that test to the type `X`; see `rules/testing/test-reachability.md`.

Changed members come from the diff with a syntax-only parse. A changed line inside a method, constructor or accessor selects that member. A change to a field, a type header, an enum, or anything not attributable to one member selects the whole type. A deleted member is attributed through the base version of the file. A file with syntax errors selects every type it declares, never a wider scope.

## Budget tiers

The budget is enforced by running in priority tiers, not by estimating durations, so it needs no stored state:

1. **Direct** tests. Always run to completion.
2. **One-hop** tests. Started only if time remains in the budget.
3. **Tests added for non-C# files**, one test assembly at a time, smallest first. Each assembly is started only if time remains.

A tier or assembly that has started runs to completion. One that is not started is recorded as trimmed, with its test count, and left to the final run. The selection itself is a pure function of the worktree and the configuration; only trimming depends on time measured within the same check.

## Non-C# and repository-wide files

A changed non-C# file (`.csproj`, `.json`, resources, `.razor`) selects every test in the test assemblies that own the file or reference its owning project. The owning project is the nearest ancestor directory that contains a `.csproj`; its assembly is the one named like that `.csproj`; references come from assembly metadata. No MSBuild evaluation takes place. These tests run in the third tier. A project whose assembly name differs from its file name matches nothing.

A repository-wide file with no owning project (`Directory.Build.props`, `Directory.Packages.props`, `global.json`, solution files, scripts) adds nothing. The build step proves that it still restores and compiles. The check logs that the change was left to the final run.

## Outcomes that are not failures

* **Zero related tests passes.** When no tests reach a change, the check passes, logs `no related tests for this change; left to the final run`, and the final run covers it. The review prompt says this is not a blocker by itself. Documentation-only tasks cost nothing.
* **Skipped tests.** Selected tests that the runner reports as skipped or not executed are counted (`skipped` in the evidence event) and logged. They do not fail the check.

A compiler error or a failed assertion is coding feedback. A missing or unreadable result, a runner that produced nothing trustworthy, a selected test absent from the results, or a pattern that matches no assembly is a tool failure, not feedback for the implementer.

## Miss tracking

When a final full run fails, each failing test is classified:

* **selected**: a task ran it and it passed then.
* **trimmed**: a task selected it but the budget dropped it.
* **unselected**: no task selected it.

The factory writes the classification as a `test-impact-misses` event, and the run page on the dashboard shows it as one line of counts. `unselected` is the miss rate of the selector; `trimmed` is the cost of the budget. The repair task that follows a failed final run gets the failing tests as `RequiredTests`, so it runs them first.

Other events per check: `test-impact-selection` (the Direct, OneHop and unmappable lists, files left to the final run, changed member count, selection seconds) and `test-impact-evidence` (result rows, selection and execution seconds, `ran`, `trimmed`, `unmappableListsRun`, `skipped`, error). `scripts/test_impact_report.py` reads them offline.

## Implementer quick check

`piQuickChecks` entries with `"operation": "changed-tests"` use the same selector. The check builds the configured project, then runs only the Direct tier restricted to that project's test assembly, so the implementer sees what the factory will run. Without `testImpact` configured, the check is reported as "not run". Hand-written `piQuickChecks` filters are untouched. These checks do not replace authoritative verification.

## Known limits

* Links that the IL does not show are missed at task time: reflection by name, DI registration by configuration, data files that drive behaviour. The `typeof` rule and the final run mitigate this; the unselected count measures it.
* One hop is a policy, not a proof. An integration test that reaches a change through several production layers is not selected.
* Overloads share one node, so a change to one overload selects the tests of all.
* The final run is the correctness backstop. Selection is regression sampling, not a proof of transitive impact or of acceptance-criterion coverage.
* The runner is `dotnet test <dll>`. Old-style `net481` projects and `vstest.console.exe` are not supported yet.

## Replay tool

`scripts/TiaReplay` replays the selector against real commits, to measure selection size and to spot-check recall. It extracts each commit with `git archive` into a temporary directory under the system temp path, builds it with `-p:NuGetAudit=false` (so that old commits restore under `TreatWarningsAsErrors`; the repository's own settings are never changed), and removes the directory afterwards. It runs builds and tests of the given repository: use it only on trusted local code. Each test assembly run has a 15-minute timeout; on timeout the process tree is killed and the assembly is reported as timed out.

```
dotnet run --project scripts/TiaReplay -- replay <repo> <testAssemblyPattern> <commit>...
dotnet run --project scripts/TiaReplay -- inject <repo> <testAssemblyPattern> <commit> <file> <oldText> <newText>
```

* `replay` selects from `git diff <commit>^ <commit>`, runs the selection, and prints one line per commit: total tests, direct, one-hop, unmappable, selected count and percentage, `dh` (the percentage of direct plus one-hop tests alone), selected seconds, and pass or the failing tests. Replay runs every tier without a budget. A commit that changes a `.csproj` therefore selects every test of the owning and referencing assemblies, which is large by design; at task time the budget caps that tier. Judge selectivity by `dh`.
* `inject` extracts the commit, replaces `oldText` with `newText` in `file`, builds, runs every test assembly, and prints the failing tests split into those the selection contained and those it did not.

Both exit 0 unless a step could not run. Example:

```
dotnet run --project scripts/TiaReplay -- replay . "tests/*/bin/Debug/net10.0/*.Tests.dll" 70c844c 5c0b372
```
