# Run 99: task-local execution evidence

**Question:** Can task review see the outcomes that blocked task 2 without editing tests solely to trigger their selection?

**Candidate:** An isolated copy of task 1's commit `2e2943b8c82736864dce163a686888938b435616` plus the two retained, uncommitted Host test edits from run 99. The binary Git diff in the copy and retained worktree had the same `git hash-object --stdin` value (`314b8c771ea347ee608218cca60b1d5b348f42f4`). No factory retry, model verdict or change to the original run was involved.

**Plan:** The deletion task should prove that the retained `bytes` case and the provider tests replacing the deleted coverage still pass. It can name `tests/CFactory.Workspaces.Tests/GitWorkspaceSnapshotTests.cs` in `evidence.fixtureFiles`. Give the whole retained Host inventory one verification owner, not every migration task. Run 99's snapshot said 13 retained cases but enumerated 12. Issue #107 was corrected to 12 for the fresh run; no rows were added or removed from its acceptance criteria.

**Replay:** To stress the original, broader task-2 obligation, the replay requested four unchanged fixtures: `TaskRecoveryRefusalTests`, `TaskRecoveryReplanTests`, `TaskRecoveryAlreadySatisfiedTests` and `GitWorkspaceSnapshotTests`. The changed fixtures `TaskRecoveryResumeTests` and `TaskRecoveryStaleResumeTests` came from the actual Git diff, not from the request. Direct TRX cross-checks against these six fixtures passed (41 Host rows; 15 Workspace rows). These counts include other cases, so the important check is the individual passing outcomes, not the totals:

| Original blocker | Required individual outcomes |
| --- | --- |
| R2075-B1 | `Dispatch_revalidates_queued_checkpoint_before_calling_agent`; `Automatic_replan_retains_only_verified_work_and_cleans_up_without_replacements` for `green/replace/true` and `final-failure/replace/true`; `Already_satisfied_first_task_uses_the_base_candidate_and_runs_the_final_gate` |
| R2075-B2 | `Checkpoint_refuses_tampering_and_missing_registration`; `Checkpoint_refuses_an_advanced_head_even_when_contents_match` |

A cold `TestImpactCheck` replay using the configured `dotnet test CFactory.slnx` command had no evaluated import ownership before restore, so it kept the full scope. Its bounded review projection still included all six outcomes as passing. After the build populated evaluated ownership, the same patched check selected precisely the two changed and four requested classes. The [actual review appendix](evidence/run99-review-appendix.json) contained 56 passing rows, including the six blocker outcomes above, with zero omissions and no fallback. This is execution evidence for the candidate, not an automatic review approval, a timing baseline, or proof of the remaining migration tasks. Existing plans do not gain fixture inputs retroactively.
