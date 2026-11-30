# Host tests: seeded runs must never be picked up by the live scheduler

Date: 2026-11-27
Status: draft, test bug fix
Found in: runs 38 and 44 (each lost an attempt to it) and in local test runs after merges. Failing tests seen so far:
`ApiTests.Has_proposal_is_false_when_the_specification_gives_none`, `ApiTests.Detail_lists_tasks_and_replans`,
`BlockedRunTests.Detail_and_status_json_show_the_blocked_dependencies`,
`BlockedRunTests.Client_posts_the_note_to_the_unblock_endpoint_and_maps_not_found`,
`MetricsApiTests.Scorecard_of_an_unfinished_run_has_outcome_open`. Each passes when run alone.

## 1. The bug

`TestFactory.StartAsync` (`tests/CFactory.Host.Tests/TestSupport.cs`) builds the real `FactoryApp` and starts it, so
the `RunScheduler` loop is live during every Host test.

Many tests then seed a run in a given state through the store, for example `ApiTests.SeedSucceededRepoRunAsync`
and `BlockedRunTests.SeedBlockedRunAsync`: `AddRunAsync` (the run is stored `Queued`), then `SetRunWorkspaceAsync`,
then `SetRunStateAsync(Running)`, then the final state. Between `AddRunAsync` and the first `SetRunStateAsync`, the run
is a normal queued run, and the live scheduler can start it. The test then fails at random with errors such as
`Illegal run transition Running -> Running`, `Failed -> Blocked`, `Failed -> NeedsClarification`, or with an
unexpected `summarise` execution in the run detail.

This does not show when a test runs alone, only under the load of the full suite. Because `dotnet test` is a verify
command of this repository, the race also rejects factory attempts at random.

## 2. The fix

1. A Host test that seeds runs through the store must not race the scheduler. Choose one of these, or both:
   - `TestFactory.StartAsync` takes an option to build the app without starting the scheduler loop (like the Core
     test harness's `startLoop: false`), and every test that seeds runs directly uses it, unless the test needs the
     scheduler to run;
   - a test-only seeding helper writes a run in its target state in one transaction, so it is never visible as
     `Queued`.
2. Every existing seeding helper in `tests/CFactory.Host.Tests` (at least `SeedSucceededRepoRunAsync`,
   `SeedFailedRepoRunAsync`, `SeedBlockedRunAsync`, and those in `MetricsApiTests`, `DashboardLinkTests`,
   `ReviewPanelEvidenceTests` and `BenchCliTests`) follows the rule. Search for `AddRunAsync` followed by
   `SetRunStateAsync` in the Host tests.
3. Production code does not change for this. The scheduler, the store and the state transitions stay as they are.
4. A short comment on `TestFactory` says why seeded runs must not be visible to a live scheduler.

## 3. Acceptance criteria

1. No Host test seeds a run that is visible to a running scheduler in the `Queued` state, unless the test means the
   scheduler to run it.
2. The five tests named above, and every test that uses a seeding helper, pass under the full suite.
3. Stress check: `dotnet test tests/CFactory.Host.Tests` passes 5 times in a row in the worktree. When the implement
   agent can run the verify commands (self-verify), it runs this check before finishing.
4. Tests that need the live scheduler (submit, retry, proceed, unblock leading to a run) still use it and still pass.
5. No file under `src/` changes.
