# Run 102: independent completion of planning-rule delivery

## Delivery boundary

Run 102 implements issue #117. Its three original implementation tasks completed,
but the automatic final-panel repair task exhausted its attempts. The historical
run remains **Failed**. This report records an external completion and independent
verification, not a factory approval, successful retry or second panel verdict.
No run state, budgets, verification policy or operator-managed rule files were changed.

The independently tested code is commit
`b5c8ae0137a269e77f44509b0de49167ffaad799`, based on the original task completion at
`22767aadc3c55947699550cc139c060333dbf4b1`.

## Retained repairs

- Carry the final rejected pass's observed paths through `AgentStepEnd` for
  verification-failure replanning, instead of relying on empty command-failure feedback.
- For review rejection, use the review's newer post-verification paths, including
  an empty list, rather than substituting earlier paths.
- Exercise both nonzero-exit and timeout recovery with different earlier/terminal
  paths. Assert that only the terminal matching guidance reaches replacement planning.
- Add a review-exhaustion regression for post-verification path selection and use
  disposable temporary rules in the recovery fixtures.
- Compare source selection matrices with offline-restored matrices for both role revisions.
- Correct investigation documentation and require one named task to own retained-test
  verification in the planning-only Markdown example.

## Independent verification

Date: 2026-12-09. Windows, .NET SDK 10.0.404, Git 2.55.0.windows.5.
One full-solution Debug invocation with build/restore enabled; not a performance benchmark.
Run from a separate operator checkout with the solution supplied by absolute path:

```text
dotnet test <run-worktree>/CFactory.slnx --logger "trx;LogFilePrefix=run102" --results-directory <external-results-directory>
```

Exit code: **0**. All **2,927** cases passed, with **0 failed and 0 skipped**.

| Assembly | Passed |
| --- | ---: |
| CFactory.Agents.Tests | 74 |
| CFactory.Core.Tests | 1,578 |
| CFactory.Dashboard.Tests | 357 |
| CFactory.Host.Tests | 682 |
| CFactory.Storage.Tests | 106 |
| CFactory.Workspaces.Tests | 130 |

Fresh TRX explicitly records passing outcomes for:

- `RunSchedulerTests.Replan_consolidates_overlapping_scope_and_the_run_goes_on(timeout: False)`
- `RunSchedulerTests.Replan_consolidates_overlapping_scope_and_the_run_goes_on(timeout: True)`
- `RunSchedulerTests.Review_exhaustion_uses_post_verification_paths_for_replan`
- `PlanningRuleSelectionTests.Selection_and_snapshot_preserve_stage_and_filter_boundaries`
- `RuleSetTests.Planning_example_can_be_added_and_refreshed_without_disturbing_operator_rules`
- `PlanningRuleDispatchTests.Planning_stages_receive_only_their_repository_scoped_rules`
- `PlanningRuleDispatchTests.Running_host_captures_edits_for_new_runs_but_not_inflight_replanning`

These are historical test names. Issue #139 replaced the overlap-triggered scenarios with
`Exhausted_verification_does_not_dispatch_replan_even_with_shared_criteria` and
`Review_exhaustion_replans_with_scoped_rules_and_the_run_goes_on`.

Raw logs, TRX and evidence reconstruction stay outside the repository. No private
prompts, database contents or workstation-specific configuration are published here.

## Failure and evidence trace

The first repair review raised six blockers. The second resolved five and retained
only missing execution evidence for the existing `timeout: True` theory row.
The last implementation attempt reran exploratory checks without changing files,
then stopped at the no-changes gate before another authoritative review.

The attempt-2 durable `test-impact-evidence` event contains **both** theory rows as
`Passed`. This is factory-recorded evidence, not the implementer's claim.
The affected-project fallback contained 2,570 rows. Its reason was a filename/class
mismatch: `RunSchedulerReplanTests.cs` declares the partial `RunSchedulerTests` class.
This conservatively widens execution and makes many scheduler rows relevant to the
bounded review excerpt.

A local reconstruction used the tested candidate's actual formatter, durable rows,
changed paths, syntax-derived review fixture hints and affected-project envelope.
It produced a 47,953-character appendix with both timeout rows present and 2,371
potentially relevant rows omitted. Thus a large fallback alone does not establish
that this particular row was truncated. The exact historical dispatched review
request was not captured for this investigation; reconstruction is not an exact
payload audit. The supported conclusion is that the remaining missing-evidence
claim conflicts with durable passing results, and is not evidence of a test failure.

The rescue does not add cosmetic edits to bypass the no-changes gate or weaken
review rules. A general evidence-presentation/review-consumption fix is separate
from issue #117. Any follow-up should test whether requested cases survive the
actual request boundary, not infer their absence from an omission counter.
