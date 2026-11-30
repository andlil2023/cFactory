# Re-plan: do not require manual criteria to be covered, and say why a plan was rejected

Date: 2026-11-27
Status: draft, bug fix
Found in: run 41. The re-planner twice answered with a valid, sensible plan ending in a readable JSON object.
The factory logged `replan: result unreadable` both times and the run failed.

## 1. The bug

`TaskLoop.ReplanStep.JudgeAsync` (`src/CFactory.Core/TaskLoop.cs`) passes the ids of **every** criterion of the
specification to `ReplanResult.Parse` (`src/CFactory.Core/Investigation/ReplanResult.cs`). `Parse` then requires
every one of those ids to be covered by a Done task, a new task or `met`, and returns null otherwise.

A `manual` criterion needs no task. The investigation already knows this:
`InvestigationResult` builds `mustCover` from the criteria whose check is not `Manual`
("Manual criteria need no task: they may be work outside the repository"), and the README says
"a `manual` criterion may be left out". So a run whose plan correctly leaves a `manual` criterion out of every task can
never be re-planned. Every re-plan of such a run is rejected.

A second problem makes this hard to see. `ReplanResult.Parse` returns null for every reason, so the factory logs
the same "result unreadable" for broken JSON as for a plan that does not cover a criterion. The log does not say
what was wrong, and the second re-plan attempt is not told either, so it repeats the same answer.
The investigation step already logs `investigation: task plan not valid: <reason>`.

## 2. The fix

1. Coverage in `ReplanResult.Parse` uses the same rule as the investigation: only criteria whose check is not
   `Manual` must be covered. A `manual` criterion id is still a known id: a task or `met` may name it.
2. `ReplanResult.Parse` gets an overload (or an `out` parameter) that says why a result was rejected, in the same style
   as `InvestigationResult` and `TaskPlan.Read` (`out reason`). The reasons are at least:
   no JSON object found; `solvable` missing or not a boolean; `reason` missing or empty; `met` not a list of strings or
   naming an unknown criterion; the task plan is not valid (with `TaskPlan.Read`'s reason); and
   `criteria not covered: <ids>`.
3. When a re-plan result is rejected, the run log says `replan: result not valid: <reason>` instead of only
   "result unreadable". Broken or missing JSON may keep its current wording.
4. The second re-plan attempt is told the reason the first was rejected, in its prompt, so it can correct its answer.
   The prompt treats the reason as a factory message, not as part of the PBI.
5. Nothing else about re-planning changes: `maxReplans`, the number of attempts, what a readable answer does, and
   the stored re-plan rows stay the same.

## 3. Acceptance criteria

1. A re-plan answer that covers every `test` and `review` criterion, and leaves out a `manual` criterion, is accepted.
   Unit test on `ReplanResult.Parse` with a specification holding a `manual` criterion.
2. A re-plan answer that leaves out a `test` or `review` criterion is still rejected, and the reason names the
   uncovered ids. Unit test.
3. A task or `met` that names a `manual` criterion id is accepted. A name that matches no criterion is still rejected.
   Unit test.
4. Each rejection reason of section 2.2 is returned for its case. Unit tests.
5. A run whose re-plan answer is rejected for coverage logs `replan: result not valid: criteria not covered: <ids>`.
   Scheduler test.
6. The second re-plan attempt's prompt holds the first attempt's rejection reason. Scheduler test that reads the
   prompt sent to the fake agent runner.
7. Regression: the run 41 situation (criteria AC1 to AC13 `test` or `review` and covered by Done tasks or new tasks,
   AC14 `manual` and in no task) re-plans successfully. Scheduler test.
8. The README's re-plan text says that `manual` criteria need not be covered and names the new log line.
