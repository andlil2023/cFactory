# Per-task test impact selection

At task time the factory runs only the tests that reach the code a task changed. The full configured suite runs once, in the final verification of the run. Selection never widens to the full suite at task time.

## How it works

For each task check the factory:

1. Runs the `verify` commands that `testImpact` does not replace, in their configured order. These include the build that produces the test assemblies. A failure is the attempt's feedback; no tests run. The selection always runs after all of these commands, wherever the replaced commands stand in `verify`.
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
| `replaces` | Names of configured `dotnet test` commands that selection replaces at task time. Required, distinct, each exactly one `verify` command. Every other `verify` command still runs per task, in order, and at least one must produce the test assemblies. When several commands are named, one selection over all test assemblies covers them all, and the check logs `test-impact: also replaces <names>`. |
| `testAssemblies` | Required. Worktree-relative glob patterns (`*` within one path segment, `/` separators, ending in `.dll`, no `..`) that name the built test assemblies. If a pattern matches nothing after the other commands ran, the check stops as a tool failure that names the pattern. A matched assembly that no `.csproj` builds is skipped and logged. When one assembly name is found in several places, the copy under the directory of the project that builds it wins, then the newest file, then the first path. |
| `budgetSeconds` | Task test budget in seconds, 1 to 3600, default 120. See the budget tiers. |

Every command you want in the final suite must be in `verify`; the final run executes all of it. Older `testImpact.assignedProjects`, `projects` and `standaloneFinalGateEvidence`, and `models.test-impact`, are ignored. Restart the host after changing its configuration.

### Keep a small integration suite at the task gate

For workflows that span several production layers, run a small integration suite on every task in addition to the selected tests. To apply this to the cFactory repository itself, add this entry to that repository's `verify` list **after** the build of `CFactory.slnx` that builds the Debug Host test assembly. Use the same .NET executable and environment as the build. Leave the existing full-solution command in `verify` and keep only that command in `testImpact.replaces` for this setup; do **not** add `workflow-contract-tests` to `replaces`.

```json
{
  "name": "workflow-contract-tests",
  "command": "dotnet",
  "args": [
    "test",
    "tests/CFactory.Host.Tests/CFactory.Host.Tests.csproj",
    "--no-build",
    "--filter",
    "FullyQualifiedName~AutomaticFinalReviewRepairTests|FullyQualifiedName~FinalVerificationSchedulerTests"
  ]
}
```

This suite covers review retry and repair behavior, and final verification boundaries, regardless of what the selector reaches. It does not replace the full final suite or task-specific regressions. Use the [contract regression planning rule](../rules/planning/contract-regressions.md) to identify those regressions. When a final test is repeatedly **unselected**, check for a missing dependency link or promote the relevant suite to an always-run check; raising the budget helps only tests that were **trimmed**.

## Direct and one-hop

A test is a method with a test attribute (`Fact`, `Theory`, `Test`, `TestCase`, `TestMethod`, `DataTestMethod`) or an attribute derived from one, such as a repository's own `[PowerShellFact]`. When the attribute's base classes are outside the read assemblies, an attribute name ending in one of those names counts. Only test assemblies hold tests.

A test is **direct** when its code, or a helper in a test project that it calls, references a changed member. Edges from test-assembly code cost nothing, so helpers, fakes and builders in test projects are transparent. Dispatch through a type defined in the repository's own assemblies (a base method to its overrides, an interface method to its implementations) also costs nothing. Dispatch through framework types does not count.

A test is **one-hop** when it reaches a changed member through exactly one production method between the test and the change.

Changed test methods are direct. Tests declared in a task's `evidence.fixtureFiles`, and the failing tests of a failed final run (`RequiredTests`, below), are added to Direct. A `typeof(X)` argument in any attribute on a test method or its class links that test to the type `X`; see `rules/testing/test-reachability.md`. A data member named by string in `MemberData`, `TestCaseSource`, `ValueSource` or `DynamicData` links the test to that property, field or method of the test class, or of the type given by `MemberType` or a `typeof` argument. A required method that names no test in the map is recorded as `unmatchedRequiredTests` and logged. For ordinary implementation tasks, [the task completion gate](task-completion-gate.md) also requires observed passing results for explicit case and fixture requests before review. Legacy final-suite diagnostic selection hints keep their own repair contract.

Changed members come from the diff with a syntax-only parse. A changed line inside a method, constructor or accessor selects that member. A changed property selects its accessors; a changed field selects the field. The constructors that run a field or property initializer, and an accessor the property does not write, are companions: they are selected only when the build emitted them, so a field change in a class without a static constructor selects the tests that construct it, not the whole type. A change to a `const` field, a type header, an enum, or anything not attributable to one member selects the whole type. A changed member whose type is in no read assembly is recorded as `unmappedChangedMembers` and logged. A deleted member is attributed through the base version of the file. A file with syntax errors selects every type it declares, never a wider scope.

## Budget tiers

The budget is enforced by running in priority tiers, not by estimating durations, so it needs no stored state:

1. **Direct** tests. Always run to completion.
2. **One-hop** tests. Started only if time remains in the budget.
3. **Tests added for non-C# files**, one test assembly at a time, smallest first. Each assembly is started only if time remains.

A tier or assembly that has started runs to completion. One that is not started is recorded as trimmed, with its test count, and left to the final run. The selection itself is a pure function of the worktree and the configuration; only trimming depends on time measured within the same check.

## Non-C# and repository-wide files

A changed non-C# file (`.csproj`, `.json`, resources, `.razor`) selects every test in the test assemblies that own the file or reference its owning project. The owning project is the nearest ancestor directory that contains a `.csproj`; its assembly name is the first `<AssemblyName>` element without a `Condition` attribute, otherwise the file name; references come from assembly metadata. No MSBuild evaluation takes place, so an `AssemblyName` that uses an MSBuild property falls back to the file name. These tests run in the third tier.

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

Other events per check: `test-impact-selection` (the Direct, OneHop and unmappable lists, files left to the final run, changed member count, selection seconds, `unmatchedRequiredTests`, `unmappedChangedMembers`) and `test-impact-evidence` (result rows, selection and execution seconds, `ran`, `trimmed`, `unmappableListsRun`, `skipped`, error). `scripts/test_impact_report.py` reads them offline.

## Implementer quick check

`piQuickChecks` entries with `"operation": "changed-tests"` use the same selector. The check builds the configured project, then runs only the Direct tier restricted to that project's test assembly, so the implementer sees what the factory will run. It reads the results file and reports `passed (ran N, skipped M)`, `failed` with the failing test names, or `not run: no selected test executed`. Without `testImpact` configured, the check is reported as "not run". Hand-written `piQuickChecks` filters are untouched. These checks do not replace authoritative verification.

## Known limits

* Links that the IL does not show are missed at task time: reflection by name, DI registration by configuration, data files that drive behaviour. The `typeof` rule and the final run mitigate this; the unselected count measures it.
* One hop is a policy, not a proof. An integration test that reaches a change through several production layers is not selected.
* Overloads share one node, so a change to one overload selects the tests of all.
* The final run is the correctness backstop. Selection is regression sampling, not a proof of transitive impact or of acceptance-criterion coverage.
* The runner is `dotnet test <dll>`. Old-style `net481` projects and `vstest.console.exe` are not supported yet.
* File-local types are matched by their emitted metadata name only.
* NUnit parameterised and generic test names (`M(1,2)`, `C<int>`) in `FullyQualifiedName` form need phase-2 runner support.

## Replay tool

`scripts/TiaReplay` replays the selector against real commits, to measure selection size and to spot-check recall. It extracts each commit with `git archive` into a temporary directory under the system temp path, builds it with `-p:NuGetAudit=false` (so that old commits restore under `TreatWarningsAsErrors`; the repository's own settings are never changed), and removes the directory afterwards. It runs builds and tests of the given repository: use it only on trusted local code. Every process it starts (git, tar, the build and each test assembly run) has a 15-minute timeout; on timeout the process tree is killed, and a test assembly run is reported as timed out.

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
