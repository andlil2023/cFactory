# Selected xUnit test execution (opt-in capability)

Issue #67 / factory run #79 added a standalone capability (now in `src/CFactory.SelectedTests`; not shipped in the factory host). Nothing calls it from
RunScheduler, the host, task verification, or Pi tools. Existing configured verify
commands and implementation-time quick checks are unchanged. Quick checks are not
authoritative selection evidence.

## Contract

`SelectedTestExecutor.ExecuteAsync` takes structured `SelectedTest` requests and a
trusted project-key → `SelectedTestDiscoveryTarget` mapping, a results root, and a
per-project execution timeout. A target names one already-built project/framework,
its exact assembly, the SDK's `vstest.console.dll`, xUnit v2 adapter DLL, and explicit
framework runsettings. Build projects separately; this capability never builds or
accepts an agent command. Each framework must have its own project key if several
frameworks need verification. Only modern `netN.N` frameworks (5+) are supported.

A request identifies a qualified method, optionally with an exact TRX case name.
Method identifiers currently allow dot-separated ASCII identifiers, not filter
expressions, nested/generic type notation or arbitrary display names. An unsupported
identity or unknown project rejects the complete selection before any discovery or
execution. There is no project-wide or suite-wide fallback.

For each project the executor:

1. Creates a fresh GUID results directory and settings file, retained for inspection.
2. Validates a bounded OR of `FullyQualifiedName=` operands and a runnable target.
3. Uses structured VSTest discovery, not console display-name parsing. Completion
   must confirm that the target source was fully discovered. Every candidate method
   must be in the ordinal allowlist, including case-collision candidates with
   deceptive display names. Zero/partial matches are safe, but cannot prove passes.
4. Invokes `dotnet <vstest.console.dll> <exact-assembly> ...` with the same framework,
   settings, adapter search scope and filter. This is the VSTest console behind
   `dotnet test`, rather than a second MSBuild evaluation that might choose a
   different assembly. The adapter directory must expose exactly the configured
   adapter recursively; links, semicolon-separated paths, normalization-sensitive
   directory names and source wildcards are refused.
5. Reads only that invocation's `results.trx`, joining results with test definitions.
   No searching older result directories or broader retries is allowed.

The caller owns trusted configuration and must keep built assemblies, adapter
files, console and settings immutable from discovery through execution. Discovery
uses the VSTest translation layer synchronously internally and currently has no
independent cancellation/timeout control; cancellation is checked between projects
and passed to the execution process. This API is not a sandbox for hostile projects
or adapters. Callers must also manage retention of the results directories.

## Evidence and fallback

Evidence distinguishes passed, failed, skipped (`NotExecuted`), not found, and
verification error. Missing, unreadable, malformed or non-TRX output is an error;
a successful process exit does not make an absent/skipped request pass. Timeouts,
missing exit codes and unexplained nonzero exits invalidate otherwise passing
results. A test failure's nonzero exit still permits reading its failed results.
Unexpected method results invalidate the project.

The pilot can address methods but not individual xUnit v2 theory rows. A case
request therefore executes only its named method. `SelectedTestEvidence` retains
the original request, `ExecutedGroup`, `FallbackReason`, matching `Actual` results,
and all `GroupActual` cases/outcomes. The requested case must exist exactly once,
row identities must be unambiguous, and every executed sibling must pass. Passing
siblings do not satisfy an absent case. A method request includes all its rows.
All requests in every project must pass, with no project error, for `Satisfied`.
Raw project `Actual` lists include every parsed result, not just selected matches.

## Regression proof

- `SelectedTestExecutionTests`: exact discovery/dispatch operands, two projects,
  multiple methods, isolated result paths, cross-project pass/skip/missing/failure,
  invalid input, incomplete/colliding discovery, zero/partial matches, stale files,
  process errors and invalid evidence.
- `SelectedTestTrxTests`: definitions, all outcomes, empty VSTest results, malformed
  evidence, exact/missing/ambiguous row identities and nonpassing fallback siblings.
- `SelectedTestInvocationTests`: framework and settings agreement, adapter isolation
  including recursive/semicolon cases, source pattern and path normalization guards.
- `SelectedTestFixtureTests` and `SelectedTestExecutionFixtureTests`: real xUnit v2
  discovery/execution against off-solution fixtures. Complete raw TRX result lists
  are compared before cleanup; exact two-project selection, custom display names,
  unrelated exclusion, deceptive collision refusal before bodies run, stale/partial
  selectors, skip, failure, method and row fallback, absent row and failing sibling
  are exercised. Fixtures deliberately contain failures and are not solution tests.

Run the normal solution tests, worker offline tests and Python report tests as
listed in README. These use no model credentials or live factory submissions.
