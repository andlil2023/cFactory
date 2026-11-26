# cFactory: blocked tasks (external dependencies)

Date: 2026-11-26
Status: approved by the user 2026-11-26
Part of roadmap item 7 (`docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md`, section 4).
Builds on: task splitting (`2026-11-25-task-splitting-design.md`), retry of failed runs (run 35).

## 1. Intent and why

The vision says "Blocked tasks are rescheduled" and, for cross-repo PBIs, "park the client specification as
blocked: waiting for NuGet". Today a task that needs something outside the run (for example a new serverAPI NuGet
version that the c4D_Server pipeline has not published yet) can only fail. This change lets the factory do all the
work it can, park the run while it waits for the external thing, and continue when the developer says it exists.
It is the base for cross-repo handling (part 3 of item 7).

## 2. Goals

1. A repository can list the external dependencies its tasks may wait for.
2. The investigator can mark a planned task as blocked on one of those dependencies.
3. The run does every unblocked task, then parks in a new state `Blocked`, keeping its branch and worktree and
   freeing the run slot.
4. The developer unblocks the run with an optional note; the run continues with the blocked tasks, then the final
   verification and the review panel.
5. The dashboard and `cfactory status` show that a run is blocked and what it waits for.

## 3. Non-goals

- The implementer reporting a block in the middle of a task. A dependency the plan missed fails the task normally;
  retry (run 35) covers it.
- Automatic unblocking: polling a NuGet feed, watching another run's pull request or a pipeline.
- Cross-repository runs (part 3 of item 7).
- Unblocking one dependency at a time.
- Merging or rebasing the base branch into the run branch on unblock.
- A pull request for a Blocked run.

## 4. Anti-goals

The change has failed, even if it works, when:

- An agent can park a task on a dependency the developer never declared.
- A task runs on top of a blocked task that has not run.
- A blocked run holds the run slot, so other runs cannot start.
- A blocked run loses its commits or worktree across a factory restart.

## 5. Approaches (decided in the interview)

| Question | Chosen | Rejected |
|---|---|---|
| What counts as blocked | External dependency only | Agent says it cannot go on; environment unavailable; all of these |
| How it is unblocked | Developer unblocks | Factory polls the NuGet feed; factory watches another run; both |
| Who marks a task blocked | Investigator, in the plan | Implementer mid-task; both; developer at submit |
| Run flow | Blocked tasks last, run all others, then park | Park at the first blocked task; open a partial PR; skip and continue around |
| Branch on unblock | Leave as is | Merge base; rebase; developer chooses |
| What one unblock acts on | Whole run, with a note | Per dependency; whole run without a note |
| Where dependencies come from | Listed in the repository config | Rule files; investigator judgment |
| Pull request while blocked | None until Succeeded | Draft PR on request; automatic draft PR |

## 6. Design

### Configuration

Each entry under `repos` in `config.json` gets an optional `externalDependencies` list:

```json
"externalDependencies": [
  { "name": "serverAPI", "description": "gRPC contract NuGet, published by the c4D_Server pipeline" }
]
```

Names are unique per repository (case-insensitive); a duplicate or blank name is a config error. No list means
no task in that repository can be blocked.

### Investigation and plan check

- The investigator prompt lists the repository's external dependencies, with their descriptions, and says a task
  may set `blockedOn` to one of these names only when the task cannot be done until that thing exists outside the
  repository, together with a short `blockedReason`.
- The plan check rejects a plan (as it rejects one with too many tasks, with the reason in the run log) when
  - a `blockedOn` name is not in the repository's list, or
  - an unblocked task comes after a blocked task.
- Re-plans follow the same rules. A re-plan cannot unblock a blocked task.

### Run flow

- Tasks run in order as today. When the next task is blocked (and so are all after it), the run does not start
  it. It goes from `Running` to the new state `Blocked`. The worktree and branch are kept and the run slot is freed.
- A plan in which every task is blocked parks right after investigation.
- The final verification and the review panel run only when all tasks are Done.
- New task state `Blocked` for a task that waits. On unblock it becomes `Pending`.
- The run log says `blocked: <n> task(s) wait for <names>`.

### Unblock

- `RunScheduler.UnblockAsync(runId, note)`. It accepts only a `Blocked` run whose repository is still configured
  and whose worktree exists, and refuses anything else with `ProceedRefusedException` and a message naming why. An
  unknown run returns null.
- Every Blocked task becomes Pending. When a note is given, it is appended to each of those tasks' descriptions
  ("Developer's note on unblock: ..."), so the implementer knows, for example, the exact package version.
- The run goes `Blocked -> Queued` and continues like any queued run. The branch is not merged or rebased.
- Available as `cfactory unblock <run-id> [--note "<text>"]`, `POST /api/runs/{id}/unblock` with an optional note,
  and an Unblock button with a note field on the dashboard run page, shown only for a Blocked run. All three use
  the shared `RunActions` logic, with the same refusal messages.

### States and other actions

- `RunTransitions`: `Running -> Blocked`, `Blocked -> Queued`, `Blocked -> Stopped`.
- `cfactory stop` and the Stop button work on a Blocked run (my call). Clean is refused while the run is Blocked
  (my call: cleaning would make the run impossible to continue).
- A factory restart keeps a Blocked run Blocked, with its tasks (my call).
- Retry (run 35) applies to Failed and Stopped runs only, not to Blocked ones (my call).
- `cfactory pr` is refused for a Blocked run.

### Visibility

- The dashboard run list and `cfactory status` show `Blocked` and the dependency names the run waits for.
- The run page shows blocked tasks with their own badge, the dependency and the reason, and shows each unblock
  with its note (my call).
- The API run JSON gets the blocked dependencies of the run.

### Documentation

The README describes `externalDependencies`, how a run becomes Blocked, and how to unblock it.

## 7. Left to the builder

- Storage shape for `blockedOn`, `blockedReason` and the unblock notes, and the schema migration.
- The exact prompt wording for the investigator.
- Dashboard layout of the badge and the Unblock form, following the existing action buttons.
