# Run 90: manual selection/evidence repair

## Provenance

This change carries forward run 90's three accepted commits and its retained
final-review repair edits on a separate branch/worktree. The failed run, original
worktree and recovery checkpoint were not reset, edited, retried or marked
successful. The automatic repair exhausted four attempts with 8, 7, 9 and 10
blocking findings while its same 73 selected checks passed. This is external
completion evidence, not a successful Factory run or a claim that the old final
verification pass authorizes the new candidate.

## Design correction

The previous repair conflated project ownership, fixture declaration recognition,
filter representability and evidence relevance. It exempted `src/` paths while
vetoing ordinary production syntax elsewhere, broadened substring filters to
admit suffix namesakes, and relied on helper-level tests for several behaviors
whose defects occurred at execution or review dispatch.

The corrected boundaries are:

1. A fresh, bounded SDK evaluation establishes compile-input ownership. Production
   inputs retain existing pairing/consumer lookup regardless of body syntax;
   linked inputs also compiled into tests retain the fixture veto regardless of
   directory name. Unknown/unsupported evaluation falls back, not an exemption.
2. Only supported matching namespaced, nonabstract fixtures authorize the original
   boundary-safe filter. Global, file-local, ambiguous and unsupported fixtures
   fall back on the first invocation. A passing namesake does not authorize them.
3. One formatter owns the complete 48,000-character serialized evidence appendix.
   Source declarations are priority hints, not exhaustive runtime fixture names.
   Non-passes and known hints receive priority across commands and arbitrary CLR
   nesting. Oversized rows do not prevent considering later short outcomes.
   Unknown fallback rows omitted by the cap are explicitly potentially relevant;
   all original rows/reasons remain durable.

This does not introduce an impact-analysis agent, coverage history, C# semantic
engine, new packages, a larger attempt budget or a review/final-gate waiver.
Standard SDK evaluation adds selection overhead; no speedup is claimed. See the
TIA guide for the supported subset and conservative fallbacks.

## Final-review finding coverage

References below identify the ten findings from run 90's last task review
(execution 1970, review 554), not new findings or a claimed reviewer acceptance.

| Finding | Repair boundary / production-path proof |
| --- | --- |
| B1: `src/` can contain linked partial fixtures | Evaluated test ownership; `Nonconventional_partial_helper_forces_full_scope_and_theory_reaches_review` covers solution, linked and root layouts under both `qa/Unit` and `src/Qa`. Filtered fake results can pass incomplete subsets, so an accidental filter cannot satisfy the test. |
| B2: ordinary production source outside `src/` loses selection | `Proven_production_inputs_preserve_both_routes_independent_of_body_and_directory` exercises `src`/`lib`, root/nested projects, direct pairs/consumer-only matches, indexing, inheritance, interpolation and primary constructors. Exact first filter and reconciled selected-scope evidence are asserted. |
| B3: global namesake execution proof missing | `Unsupported_runtime_identities_cannot_be_authorized_by_a_passing_namesake` returns only the namespaced namesake for an unsafe filter and requires first-request full scope, actual global outcome and review JSON. |
| B4: suffix namesake filter regression | `Conventional_filter_does_not_execute_a_failing_suffix_namesake` makes a broader request fail on `OtherConsumerTests`, requiring one accepted boundary-filtered invocation. |
| B5: inherited runtime theory proof missing | The unsupported-identity test supplies a derived runtime identity absent from the source declarations; asserts the exact method/case/outcome or potentially relevant omission when oversized. |
| B6: mixed changes/oversized predecessor proof missing | `Mixed_changes_preserve_priority_at_arbitrary_nesting_and_skip_oversized_predecessors` traverses selection, execution and review with known plus unsupported changed files, an oversized row and a budget-filling prefix before short priority rows. |
| B7: deeper nested enclosing-type priority | That same regression requires `Qa.Unit.Container+FixtureCases+NestedCases.Theory` to remain visible under budget pressure. |
| B8: selected plus fallback shared-cap proof missing | `Selected_and_fallback_commands_share_the_complete_serialized_prompt_budget` executes both commands, checks the complete dispatched JSON cap, per-command counts and full durable rows. Global priority also preserves a later command's non-pass. |
| B9: diagnostic proof stops before durable output/review | `Nonconventional_reasons_survive_execution_and_dispatched_review` asserts both output boundaries distinguish filename convention from declaration mismatch. |
| B10: file-local dispatch/mangled identity proof missing | The unsupported-identity test covers matching file-local and second file-local fixtures, passing namesakes, actual mangled theory names, review JSON and explicit oversized-case omission accounting. |

The previously resolved all-skipped execution regression remains intact. SDK
ownership tests additionally cover changed project links between passes, test
ownership overriding production ownership, missing/untrusted metadata, scope
escape, size/time/multi-target limits and unsupported build customization. A real
SDK integration test checks evaluated linked compile items and project changes,
rather than validating only fake metadata.

## Validation

Final commands, each with a separate invocation-local TRX results directory:

```powershell
dotnet test CFactory.slnx -c Debug --nologo -nodeReuse:false -p:UseSharedCompilation=false --logger "trx;LogFilePrefix=final" --results-directory artifacts/run90-validation/final-debug
dotnet test CFactory.slnx -c Release --nologo -nodeReuse:false -p:UseSharedCompilation=false --logger "trx;LogFilePrefix=final" --results-directory artifacts/run90-validation/final-release
```

Both built successfully and each produced **3,112 passed, zero failed/skipped**
TRX results across the six solution test assemblies. Process elapsed times were
360.12s (Debug) and 344.72s (Release), not a paired performance comparison.
The focused selection/ownership/review group also passed 190 cases, and all five
offline test-impact report tests passed. Full logs and TRX artifacts remain local;
no private logs or database contents are published.

A development full-solution replay reached a local command timeout while safely
falling back because standard SDK reference metadata was initially unsupported.
This was not counted as a passing verification. Standard publish-profile cleanup
and production `Microsoft.TestPlatform` library references were subsequently
covered explicitly; the final solution runs above passed. A production-check
Core-project replay then completed successfully, reported evaluated input counts,
retained fallback evidence, and reconciled all 1,424 Core results. It was a check
replay, not an agent run, final candidate gate or independent code review.

A second SDK-backed replay used a disposable worktree at code commit `7e48ae7`
with only a comment added to the conventional
`EvaluatedTestInputResolverFixtureTests.cs` fixture. It evaluated the complete
solution graph (163 test inputs and 163 production inputs, no ownership limitation),
dispatched exactly `FullyQualifiedName~.EvaluatedTestInputResolverFixtureTests.`,
and reconciled one passing actual result without full-scope retry. Selection took
8.54s and execution 9.84s (18.42s process-check wall). This demonstrates retained
narrow selection, not an end-to-end agent-run performance claim.

Hosted CI and independent PR review must still evaluate the delivered branch.
After merge/deployment, use a fresh normal Factory task to observe convergence;
do not relabel or blindly retry the old failed run as evidence of improvement.
