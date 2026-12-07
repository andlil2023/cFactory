# Per-task test impact selection

Use `testImpact` to narrow existing task checks, not to add a test-writing agent. Example repository configuration:

```json
{
  "verify": [
    {"name":"host-tests", "command":"dotnet", "args":["test","tests/CFactory.Host.Tests/CFactory.Host.Tests.csproj","--nologo"]}
  ],
  "testImpact": {"replaces":["host-tests"]}
}
```

Keep normal task review enabled. Every command you want in the **final suite** must be in `verify`. New TIA runs are automatically enrolled for an independent, full configured suite on the committed candidate. A configuration that lists only the host project does **not** run every other project at the final gate. Omit `testImpact` to retain ordinary task checks. The old `reviewRouting` setting was for final reviewers and is no longer used. No selector model, assigned projects, SDK console paths or adapter paths are needed. Old pilot JSON with these fields still loads; remove `testImpact.assignedProjects`, `testImpact.projects` and `models.test-impact`/`pi.models.test-impact` when tidying existing configs. Restart the host after updating its binaries/config. Do not switch an unenrolled in-flight run to TIA.

## What runs

For each named `dotnet test` command in its original pipeline position:

* On an explicit C# test project, use changed `*Tests.cs` fixture names (including partial files) and conventional `Foo.cs` → `FooTests.cs` matches. With no matches, a bounded source lookup looks for changed type/file names in that project's test fixtures. On an explicit `.sln`/`.slnx`, use changed fixture names in `.Tests` project directories. Recalculate from the delivered worktree on each pass; there is no model call or coverage-gap repair gate.
* Run the original SDK/executable, environment, timeout and build with a class filter. `--nologo`, `--no-restore`, the factory's non-reuse build flags, and explicit configuration/framework/verbosity switches are supported. Add invocation-local TRX output and validate actual method identities and outcomes. No separate in-process test-platform discovery or redundant prebuild.
* No usable match, excessive selection width or a change to non-C#/non-Markdown inputs: run the full configured scope. An incomplete class match retries that scope **once**, not the implementation agent. Existing custom filters, runsettings/loggers and unsupported command shapes run **unchanged** via ordinary verification. All other configured checks retain their order.
* A compiler error or failed assertion supplies normal repair feedback. In the evidence-checked path, an aborted runner, missing/unreadable results or nonzero process without a compiler/assertion diagnostic stops verification rather than requesting speculative application edits. A zero-test run cannot authorize a selected pass. Final full verification and ordinary review are not waived.

This is fast regression sampling, **not** a proof of transitive impact or AC coverage. Renamed classes, unconventional fixture layouts and indirect consumers can reduce selectivity or be missed at task time. The final gate is the backstop. The factory no longer generates tests just because a read-only selector wants stronger assertions. A reviewer can still identify a real missing requirement.

## Measuring the boundary

On new runs, the dashboard Executions table distinguishes completed agent invocations (reading/reasoning/editing production code and tests, including any in-agent quick checks) from factory verification (selection, build and test commands). When TRX start/finish times are available, **Test runner (observed)** shows just the runner span inside verification, merging parallel intervals rather than adding them. It is not extra time. The outer `implement` duration is inclusive; **do not sum it with repair or review rows**. Unobserved phases on legacy or interrupted runs are unknown, not zero. TIA logs also contain the selected classes, observed TRX row count and timings per check. Durable `test-impact-evidence` events retain actual TRX method identities, case names and outcomes from the last invocation, including full-scope fallbacks. Task review receives the actual rows for selected or changed test fixtures and all non-passing rows, with an explicit count of unrelated passing rows omitted from the prompt. Incomplete-selection fallback rows are not reused as evidence for the final invocation; failed checks do not authorize review. These outcomes prove execution, not acceptance-criterion coverage: review must still inspect the assertions and changed code. Commands with unsupported custom scope/settings retain ordinary verification and do not acquire individual TRX evidence. `scripts/test_impact_report.py` reads these and legacy pilot evidence offline.

For paired measurements use identical disposable worktrees, task patch, SDK, project and build-cache conditions. `scripts/TiaReplay` runs the production verification check, not an approximation; supply `full` or `selected`, repository, registered worktree, base ref, worktree branch and relative test project path. It runs tests on trusted local code. A verification-only speedup does not prove a task speedup: also time implementation dispatch through successful review and commit, including *all retries*. See [fix plan and measurements](tia-fix-plan.md).
