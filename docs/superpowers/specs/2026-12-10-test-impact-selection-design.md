# Test impact selection from build output: design

Date: 2026-12-10. Status: awaiting approval.

## Intent

A factory run verifies each task attempt by running tests. Today most attempts run the
whole suite. In runs 102–106, 47 of 71 task checks ran full scope; run 106 spent about
40 minutes in seven identical full runs. The suite takes 3–8 minutes and a task often
needs several attempts, so test time dominates a run. For a large repository such as
`c4d-client` (148 projects, 60 test projects) the same behaviour would cost hours.

A task check should run only the tests related to what that task changed. The full suite
runs once, at the end of the run.

## Why the current selector is replaced

The current code (`TestImpact.cs`, `Steps/TestImpactCheck.cs`, `ProjectFallbackPlan.cs`,
`TestInputOwnership.cs`, `ChangedTestQuickCheck.cs`; 938 lines, 27 commits since
2026-11-25) cannot be repaired by further patches:

- It does not map production code to tests. Roslyn is used for syntax only
  (`CSharpSyntaxTree.ParseText`), to decide whether a changed test file declares exactly
  one simple class named like the file. For a solution target only changed test files are
  ever selected.
- It is a chain of independent veto gates (reopened worktree, requested fixture files,
  partial or nested fixtures, deleted or non-C# files, unknown ownership). Each veto
  widens to the whole solution. With five or more gates, full scope is the usual result.
- It depends on `dotnet test <project>`, SDK-style project evaluation, xUnit and file
  naming. `c4d-client` uses NUnit, old-style `net481` projects and `vstest.console.exe`.

## Goals

- Select, per task check, the tests related to the lines the task changed.
- Selection always produces a scope. No condition widens it to the full suite.
- Work for any C# repository: xUnit, NUnit, MSTest; SDK-style and old-style projects;
  `dotnet test` and `vstest.console.exe`.
- Need no naming convention and no per-test annotation to function.
- Make misses visible: every final-run failure records whether a task had selected it.

## Non-goals

- Proving transitive impact. The final full run is the correctness backstop.
- Per-test code coverage collection.
- Changes specific to `c4d-client`. The design must not exclude it; onboarding it is later work.
- Making the slow suites (`CFactory.Host.Tests`, `CFactory.Workspaces.Tests`) faster.
- The review-convergence problem seen in run 106 task 10. Separate project.

## Anti-goals

- Any path that falls back to the full configured suite at task time.
- Selection that depends on state remembered between checks or across a host restart.
- A second build or an MSBuild project evaluation in order to select.

## Approaches considered

**A. Reference map from build output (chosen).** Read the built assemblies; link each test
method to the production members its code references; select tests that reach a changed
member. Static, fast, independent of framework and project style. Blind to links the IL
does not show (reflection, configuration, DI registration by string).

**B. Per-test coverage map.** Run the suite once with per-test coverage and select tests
that executed the changed lines. Most accurate, but needs an instrumented full run per
base commit, is stale for code written during the run, and the tooling is fragile across
NUnit, `net481` and SDK-style mixes. Rejected for now; reconsider only if the measured
miss rate of A is too high.

**C. Declared mapping by rules.** Select only by naming or attributes. Cheap, but breaks
silently when a rule is forgotten and existing repositories have none. Kept as an
optional sharpener on top of A, not as the engine.

The user chose A with C optional.

## Evidence from the spike

A throwaway prototype replayed eight real task commits (runs 96–104). Each commit was
extracted, built, and its selection executed.

| Commit | Selected of ~1950 | Selected run |
|---|---|---|
| `70c844c` | 1 | 2 s |
| `ed8774e` | 2 | 5 s |
| `22767aa` | 3 | 3 s |
| `2f561d5` | 30 | 7 s |
| `5c0b372` (11 files) | 136 | 16 s |
| `5f02eeb` | 34 | 7 s |
| `fff9d89` | 15 | 3 s |
| `df33913` | 76 | 12 s |

Full suite on the same machine: 287 s. Map construction: under 0.4 s for 17,600 members.
One injected fault in a changed method failed three tests; all three were selected. That
is thin recall evidence, which is why a permanent replay check is part of this design.

Two findings shaped the design:

- Class-level selection is too coarse (17–67 % of the suite). Selection must be at method
  level, driven by the changed lines of the diff.
- Dispatch through framework types (`Object.ToString`, `IDisposable.Dispose`) links
  everything to everything. Only dispatch through types defined in the repository counts.

## Design

### Pipeline for one task check

1. Run the task-time `verify` commands that are not replaced (see Configuration), in
   their configured order. These include the build. A failure is the attempt's feedback;
   no tests run.
2. Build the reference map from the configured test assemblies and the repository
   assemblies beside them.
3. Compute changed members from the task's diff against the task base.
4. Select tests.
5. Run the selected tests on the built DLLs with a VSTest filter. No rebuild.
6. Record evidence: selection, reason per test, outcomes, timings.

Every attempt repeats all six steps from the current worktree. Nothing is cached between
checks.

### Reference map

Read with `System.Reflection.Metadata`. No assembly loading, no execution.

- **Nodes** are members, keyed `Type::Member`. Nested user types keep their own key
  (`Outer+Inner`). Overloads share one node.
- **Compiler-generated code is folded into its owner.** Async state machines
  (`<Foo>d__3`), closures and lambdas (`<Foo>b__0`), and local functions belong to
  `Type::Foo`.
- **Edges** come from IL operands (calls, field access, `newobj`, `ldtoken`), method and
  local signatures, generic arguments, base types, and attribute constructors.
- **Type-only references** (a parameter type, a cast) link to a per-type node, which only
  matches a whole-type change.
- **Dispatch edges:** `Super::M` to `Derived::M`, only when `Super` is defined in the
  repository's own assemblies.
- **Test methods** are methods carrying a recognised test attribute (`Fact`, `Theory`,
  `Test`, `TestCase`, `TestCaseSource`, `TestMethod`, `DataTestMethod`). Each test also
  links to its fixture's constructor and its setup and teardown members.
- **Inherited tests:** a test declared in a base class is listed under every concrete
  derived test class, because that is the identity the runner reports.
- **Test assembly** means an assembly listed in the configuration. Everything else found
  beside it that is built from the repository is production code.

### Changed members

Input is the unified diff of the task (base to worktree), including untracked files.
Roslyn syntax parsing is used here, for a job syntax can do exactly: which declaration
contains a given line.

- Changed line inside a method, constructor, property, indexer or accessor: that member.
- Changed field, or property with an initializer: the member and the type's constructors.
- Change in a type's header (attributes, base list, record parameters), in an enum, or in
  anything not attributable to one member: the whole type.
- Deleted lines are attributed by parsing the base version of the file (text only; the
  base commit is never built). If the member still exists in the current map, that member
  is changed. If the member is gone but its type exists, the whole type is changed, which
  covers a removed override, overload or interface implementation. If the type is gone,
  nothing is added: remaining callers fail the build in step 1.
- A file with syntax errors: the whole of every type it declares. Never a wider scope.
- Partial classes, nested types and multiple types per file need no special handling.

### Selection

Reverse search from the changed members along the edges.

- An edge whose caller is test-assembly code costs 0. Helpers, fakes and builders in test
  projects are transparent.
- A dispatch edge costs 0.
- An edge whose caller is production code costs 1.

A test is **direct** at distance 0 and **one-hop** at distance 1. Changed test methods are
at distance 0 by definition. The selection is direct plus one-hop.

Additions, never subtractions:

- **Fixture requests.** Tests declared in a task's `evidence.fixtureFiles` are added. The
  request cannot block or widen selection.
- **Declared links.** A `typeof(X)` argument in any attribute on a test method or its
  class links that test to the whole type `X`.
- **Final-run failures.** A task created to repair a failed final run gets the failing
  tests added to its selection.
- **Unmappable files** (`.csproj`, `.json`, resources, `.razor` and other non-C# files):
  every test in the test assemblies that own the file or reference its owning project.
  The owning project is the nearest ancestor directory containing a `.csproj`; its
  assembly is the one named like that `.csproj`; references come from assembly metadata.
  No MSBuild evaluation. A project whose assembly name differs from its file name has no
  match and adds nothing.
- **Repository-wide files** with no owning project (`Directory.Build.props`,
  `Directory.Packages.props`, `global.json`, solution files, scripts): nothing is added.
  The build step proves they still restore and compile; the check records that the change
  was left to the final run.

### Budget

Each repository has a task test budget, default 120 seconds. The budget is enforced by
running in priority tiers, not by estimating durations, so it needs no stored state:

1. Direct tests. Always run to completion.
2. One-hop tests. Started only if time remains in the budget.
3. Tests added for unmappable files, one test assembly at a time, smallest first. Each
   assembly is started only if time remains.

A tier or assembly that has started runs to completion. One that is not started is
recorded as trimmed, with its test count, and is left to the final run. The selection
itself is a pure function of the worktree and the configuration; only trimming depends on
time measured within the same check.

### Outcomes that are not failures

- No related tests: the check passes and says so. Documentation-only tasks cost nothing.
- A test in the selection that the runner does not find (renamed during the attempt): the
  map is rebuilt from the same build, so this indicates a defect; it is reported as a tool
  failure, not as coding feedback.

### Execution

One invocation per test assembly and tier with a `TestCaseFilter` supplied through a
generated `.runsettings` file, which avoids command-line length limits. A class whose
tests are all selected collapses to one `FullyQualifiedName~Ns.Class.` clause.
Results are read from that invocation's TRX only. Existing rules stay: a compiler error
or failed assertion is coding feedback; a missing or unreadable result is a tool failure.

### Configuration

```json
"testImpact": {
  "replaces": ["test"],
  "testAssemblies": ["tests/*/bin/Debug/net10.0/*.Tests.dll"],
  "budgetSeconds": 120
}
```

- `testImpact` stays optional. A repository without it runs every `verify` command per
  task, as today. That is a configuration choice, not a fallback.
- `replaces` keeps its meaning: the `verify` commands that selection replaces at task
  time. Every other `verify` command still runs per task in its configured order, and at
  least one of them must produce the test assemblies. If a listed assembly pattern matches
  nothing after those commands ran, the check stops as a tool failure naming the pattern.
- `testAssemblies` is required when `testImpact` is present.
- `assignedProjects`, `projects` and `standaloneFinalGateEvidence` are removed; a config
  that still has them loads with a warning.
- The final full run still executes all of `verify`.
- The runner in this phase is `dotnet test <dll>`. A `vstest.console.exe` runner option is
  added when `c4d-client` is onboarded; the map reader and the filter format already do
  not depend on the runner or target framework.

### Implementer quick check

`PiQuickChecks` has a `changed-tests` operation built on the code being removed. It is
reimplemented on the new selector: build the configured project, select from the current
diff, run the selection. Hand-written `piQuickChecks` filters are untouched.

### Final run and miss tracking

The final full run is unchanged. When it fails, each failing test is stored with one of:

- `selected` (a task ran it and it passed then),
- `trimmed` (selected but dropped by the budget),
- `unselected` (no task selected it).

The dashboard shows these counts per run. `unselected` is the miss rate of the selector;
`trimmed` is the cost of the budget.

### Replay tool

`scripts/TiaReplay` is rewritten on the new selector with two modes:

- **Replay:** for a list of commits, extract, build, select, run the selection, and
  report size and time against the full suite.
- **Fault injection:** apply a given source edit to a changed member, run the full suite,
  and report which failing tests the selection contained.

A small fixed set of fixture assemblies with known links is checked in and exercised by
unit tests: partial classes, nested types, async methods, lambdas, generics, interface
dispatch, inherited tests, records, NUnit and MSTest attributes.

### Rules for implementers

Added under `rules/testing/`, delivered to the implementer like existing rules:

- A test calls the code it verifies directly or through helpers in the test project.
- A test that reaches code only through DI, reflection or configuration declares the
  link with a `typeof(X)` attribute argument.
- No naming convention is required.

### What is removed

`TestImpact.cs` (selection parts), `Steps/TestImpactCheck.cs`, `ProjectFallbackPlan.cs`,
`TestInputOwnership.cs`, `EvaluatedTestInputResolver`, `ChangedTestQuickCheck.cs`,
`RunContext.MayContainPreparedOwnershipInputs`, `scripts/ownership-benchmark`, and their
tests. `CFactory.SelectedTests` is removed if nothing else uses it.
`TaskTestVerificationEvidence` and `TaskTestEvidenceFormatter` stay; they describe
results, not selection.

## Constraints

- No full-suite fallback at task time, under any condition.
- Stateless per check: the same worktree gives the same selection after a host restart.
- Read assemblies as data only. Paths must stay inside the worktree.
- Map construction and selection together stay under 5 seconds for a repository the size
  of `c4d-client`.
- Portable and Windows PDBs are not required; the design uses none.

## Known limits

- Links invisible in IL are missed at task time: reflection by name, DI registration by
  configuration, data files that drive behaviour. Mitigated by the `typeof` rule and the
  final run; measured by the miss rate.
- One hop is a policy, not a proof. Integration tests that reach a change through several
  production layers are not selected.
- Overloads share a node, so a change to one overload selects tests of all.

## Phase 2, not in this design

- Replace the hand-written `piQuickChecks` filters with the selector, so the implementer
  always verifies what the factory will run.
- `vstest.console.exe` runner and old-style `net481` fixtures, with `c4d-client`.
- Investigate the slow suites.

## Left to the builder

- Internal type and file layout of the new selector.
- Storage shape for miss tracking (next schema version is V16).
- Exact evidence event names and JSON, kept readable by `scripts/test_impact_report.py`
  or with that script updated.
- Fixture assemblies may use stub attributes named like the NUnit and MSTest ones;
  recognition is by attribute name.
