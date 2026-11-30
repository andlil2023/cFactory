# Benchmark: replay a fixed set of cases to measure a change to the factory

Date: 2026-11-27
Status: draft, increment 2 of 3
Builds on: increment 1, run metrics (`2026-11-27-run-metrics-design.md`): the scorecard and the factory metrics.
It must be implemented after increment 1 is merged.

## 1. Intent and why

Production metrics show how the factory did on real PBIs. They cannot show whether a change to the factory
(a model, a prompt, a rule, a reviewer, a new step) made it better, because every PBI is different.

A **benchmark** answers that question. It replays a fixed set of **cases**: real past PBIs, each with the commit it
started from and a grader that knows the right answer. Each case runs `k` times. The result is compared with an
earlier benchmark that ran on another configuration.

The grading follows common practice for agent evals: grade the outcome (the code in the branch), not what the agent
says it did. Report both pass@k (capability: at least one of k runs passed) and pass^k (reliability: all k passed).

## 2. Goals

At the end of this change a developer can:

1. Define a case as a folder with the PBI text, the repository, the base commit, and grader files and commands.
2. Check the cases without running them: `cfactory bench check`.
3. Queue a benchmark: `cfactory bench run [--case <name>]... [--k <n>] [--label "<text>"]`.
4. See the progress and the result: `cfactory bench status [<bench-id>]`, `cfactory bench report <bench-id> [--compare <bench-id>]`.
5. See, per benchmark, which configuration it ran on, so that two benchmarks can be compared fairly.

## 3. Non-goals

- No dashboard page for benchmarks. CLI and API only. Benchmark runs still appear as normal runs on the dashboard.
- No LLM-as-judge grader. A grader is commands with exit codes.
- No automatic creation of cases from past runs. The developer writes the case folder.
- No parallel execution beyond `maxActiveRuns`.

## 4. Anti-goals

The change is a failure, even if it technically works, when:

- the grader files are visible to the agents during the run (they would leak the answer);
- a benchmark run can open a pull request or change the developer's checkout;
- a case that could not be graded (for example the grader command is missing) counts as a pass or a fail instead of
  `error`;
- two benchmarks can be compared without showing that their configurations differ.

## 5. Cases

The cases folder is `benchPath` in `config.json` when set (an absolute path), else `bench` in the state folder.
Each sub-folder is one case. Its name is the case name (`[a-z0-9-]+`).

```
bench/
  add-retry-note/
    case.md
    grade/
      files/tests/CFactory.Core.Tests/RetryNoteGradeTests.cs
      commands.json
```

`case.md` has the same small front matter format as rule files, then the PBI text:

```markdown
---
repo: cfactory
baseCommit: fe1b92d
title: Retry note
---
<PBI text, as it would be submitted>
```

- `repo` must be a configured repository. `baseCommit` must exist in that repository's local clone.
- `grade/files/**` are copied into the run's worktree **after** the run finished, at the same relative paths,
  overwriting existing files. They are never in the worktree while an agent runs.
- `grade/commands.json` is a list of commands in the same format as `verify` (name, command, args, timeoutMinutes, env).
  They run in the worktree after the files are copied. When there is no `commands.json`, the repository's `verify`
  commands are the grader.
- `cfactory bench check` validates every case (front matter, repository, base commit, commands file) and prints
  `Malformed: <case>: <reason>` for each problem, with a non-zero exit code. It needs no running factory.

## 6. Running a benchmark

- `cfactory bench run` validates the selected cases (all when no `--case` is given), creates a benchmark record and
  queues `k` runs per case (`--k`, default 3, at least 1). It prints the benchmark id and the number of runs queued.
- A benchmark run is a normal repository run with these differences:
  - its branch is cut from the case's `baseCommit`, not from `baseBranch`;
  - its source is `bench:<case>#<iteration>` and it is linked to the benchmark;
  - `cfactory pr` refuses it;
  - when it reaches Review failed, the benchmark stops it (it counts as not passed); nobody is asked to decide;
  - when it ends NeedsClarification, it counts as not passed.
- After a benchmark run ends Succeeded, the factory grades it: copies the grader files, runs the grader commands,
  stores each command's name, exit code, duration and the last 8 000 characters of its output, then removes the
  worktree. The branch is kept.
- The result of one item is `passed` (run Succeeded and every grader command exited 0), `failed`, or `error`
  (the grader could not run).
- The benchmark records the configuration it was started with: the models, the reviewers, `maxAttempts`,
  `maxTasks`, `maxReplans`, a SHA-256 over the rule files and the reviewer prompt files, and the factory's own version
  (its git commit when known). A benchmark keeps this record even when the configuration changes while it runs.
- `cfactory bench stop <bench-id>` stops the queued and running runs of the benchmark.

## 7. Report

`cfactory bench report <bench-id>` prints:

- the configuration (section 6);
- per case: passed / k, pass@k (at least one passed), pass^k (all passed), and the mean first-pass yield, notional
  cost and active time of its runs (from the increment 1 scorecard);
- in total: the share of cases with pass@k, the share with pass^k, items with `error`, and the total notional cost.

With `--compare <other-id>` it also shows the configuration differences, and per case and in total the change in
pass@k, pass^k, cost and time. Cases that are in only one of the two benchmarks are listed, not compared.
The same data is available from `GET /api/bench/{id}` and `GET /api/bench/{id}/compare/{other}`.

Benchmark runs are left out of the factory metrics of increment 1 by default. `cfactory metrics --include-bench`
and the `includeBench` API parameter include them.

## 8. Storage

New tables in one schema upgrade with the next free `user_version`:

- `bench_runs (id, label NULL, k, config_json, created_at, finished_at NULL)`
- `bench_items (bench_id, case_name, iteration, run_id, result NULL, grade_json NULL, PRIMARY KEY (bench_id, case_name, iteration))`

and on `runs` a nullable `base_commit` and `bench_id`.

## 9. Acceptance criteria

1. `cfactory bench check` reports a missing front matter key, an unknown repository, a base commit that does not
   exist and an unreadable `commands.json`, each with the case name, and exits non-zero.
2. `cfactory bench run --k 2` on two cases queues four runs, prints the benchmark id, and each run's branch starts at
   its case's `baseCommit`.
3. The grader files are not in the worktree while the investigate, implement or review agents run. A test proves the
   copy happens only after the run ended Succeeded.
4. An item is `passed` only when its run Succeeded and every grader command exited 0; `error` when a grader command
   could not be started; `failed` otherwise, including Review failed, NeedsClarification, Failed and Stopped.
5. A benchmark run that reaches Review failed is stopped by the factory without a human decision.
6. `cfactory pr` refuses a benchmark run.
7. pass@k and pass^k per case and in total follow section 7. Unit tests cover k = 1 and k = 3 with mixed results.
8. The report with `--compare` shows the configuration differences and the per-case changes, and lists cases that are
   in only one benchmark.
9. Factory metrics leave benchmark runs out unless `--include-bench` / `includeBench` is given.
10. The README has a "Benchmark" section: the case format, the commands, how grading works, and a warning that
    grader commands run on this machine like verify commands do.
