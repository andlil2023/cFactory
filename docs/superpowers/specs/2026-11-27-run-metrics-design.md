# Run metrics: a scorecard per run and a factory metrics page

Date: 2026-11-27
Status: draft, increment 1 of 3 (see "Related increments")
Builds on: the stored runs, executions, tasks, attempt feedback, reviews, review decisions and verify results.

## 1. Intent and why

The factory stores a lot about each run, but nothing turns it into a measure of how well the factory performed.
A developer cannot answer simple questions such as "how often does a task pass on the first attempt?",
"what does an accepted change cost?" or "how often did I have to step in?".

This change adds:

- the missing raw data: cost, turns, the cache token split, paused time, lines changed and human interventions;
- a **scorecard** per run, computed from the stored data;
- **factory metrics**: the same figures aggregated over many runs, segmented by repository and model, per week.

These numbers are the baseline for increment 2 (benchmark) and increment 3 (pull request outcome).

## 2. Goals

At the end of this change a developer can:

1. See, on the run page, a Scorecard block for every finished repository run.
2. Open a Metrics page on the dashboard that shows the aggregated figures, filtered by repository, implement
   model and date range, with one row per ISO week.
3. Run `cfactory metrics [--repo <name>] [--since <yyyy-mm-dd>] [--until <yyyy-mm-dd>]` and get the same figures as text.
4. Read the same data from the API: `GET /api/runs/{id}/scorecard` and `GET /api/metrics?repo=&since=&until=&model=`.

## 3. Non-goals

- No benchmark or replay of runs (increment 2).
- No pull request outcome, merge or revert tracking (increment 3).
- No charts library. Tables, with at most simple inline CSS bars.
- No alerts, thresholds or targets.
- No change to how a run executes. Everything here is recording and reading.

## 4. Anti-goals

The change is a failure, even if it technically works, when:

- an unknown value (an older run, a missing field in the `claude` output) is shown or summed as `0`.
  Unknown is shown as `-` and left out of averages, and the number of runs left out is shown;
- cost or tokens are divided by attempts or by all runs instead of by accepted work (section 6);
- a metric needs data that is computed and stored twice, so that the scorecard and the metrics page can disagree.
  Both are computed by the same code from the same stored data.

## 5. New raw data

### 5.1 Agent result

`ClaudeStreamParser.ParseResult` today sums `input_tokens`, `cache_creation_input_tokens` and
`cache_read_input_tokens` into one input figure and drops the rest of the `result` event. Keep `InputTokens` with its
current meaning (the sum), so that existing displays do not change, and add to `AgentResult`:

| Field | From the `result` event | Unknown when |
|---|---|---|
| `CacheCreationTokens` | `usage.cache_creation_input_tokens` | the field is missing |
| `CacheReadTokens` | `usage.cache_read_input_tokens` | the field is missing |
| `CostUsd` (decimal) | `total_cost_usd` | the field is missing |
| `Turns` | `num_turns` | the field is missing |
| `ApiDurationMs` | `duration_api_ms` | the field is missing |

Store them as new nullable columns on `executions`. Older executions keep `NULL` (unknown).
The factory runs on a subscription, so `CostUsd` is a notional figure. It is still the only unit that compares runs
across models. Label it "notional cost" in the UI.

### 5.2 Paused time

Add a table `run_pauses (run_id, paused_at, resumed_at NULL, reason)`. A row is opened when a run goes from
`Running` to `Paused` and closed when it leaves `Paused` (to `Running` or `Stopped`). A pause still open when the
factory restarts stays open until the run leaves `Paused`.

### 5.3 Lines changed

When the factory commits a task, store `lines_added` and `lines_removed` on the task (from `git diff --numstat` of
that commit; binary files count 0). Older tasks keep `NULL`.

### 5.4 Interventions

Add a table `interventions (id, run_id, kind, at, note NULL)`. Record one row whenever a person acts on a run:
`proceed`, `retry`, `fix`, `accept`, `stop`, `resume` (the manual `cfactory resume` only; an automatic resume at the
reset time is not an intervention). Record it in `RunActions` (or the one place every entry point goes through),
so the CLI, the API and the dashboard are all counted.
For a run started with `proceed`, the intervention is recorded on the new run and on the run it proceeds from.
For older runs, derive what can be derived (`review_decisions`, `proceeds_from`) and do not guess the rest.

All new tables and columns come as one schema upgrade with the next free `user_version`, following the pattern in
`Schema.cs`.

## 6. Scorecard (one run)

A pure function in `CFactory.Core` (for example `RunScorecard.Compute`) takes the stored data of one run and returns:

| Figure | Definition |
|---|---|
| Outcome | the run's final state: Succeeded, Failed, Stopped, NeedsClarification. A run in Review failed has no scorecard outcome yet ("open"). |
| Tasks | committed tasks / planned tasks (latest plan), and the number of re-plans |
| First-pass yield | committed tasks whose commit came from attempt 1 / committed tasks |
| Attempts per committed task | implement attempts of committed tasks / committed tasks |
| Rejections by cause | count of rejected attempts per cause: `no-change`, `verify:<name>`, `review`, `other`. The cause is read from the stored attempt feedback. |
| Review panel | rounds, and per reviewer the final status |
| Interventions | count per kind (section 5.4) |
| Specification | criteria count, blocking gaps, assumption notes |
| Size | changed files, lines added, lines removed |
| Tokens | input, cache read, cache creation and output, per role (investigate, implement, review, other) and in total |
| Notional cost | sum of `CostUsd` of all executions of the run, per role and in total. Unknown when any execution's cost is unknown. |
| Time | wall-clock (`started_at` to `finished_at`), paused time, active time = wall-clock minus paused, total verify time |

## 7. Factory metrics (many runs)

Computed by the same code, over the finished repository runs that match the filter. Shown in total and per ISO
week (by `finished_at`), and filterable by repository and by the implement model.

| Metric | Definition |
|---|---|
| Runs | count per outcome |
| Success rate | Succeeded / (Succeeded + Failed). Stopped and NeedsClarification are shown separately and are not in this rate. |
| First-pass yield | over all committed tasks in the range |
| Attempts per committed task | over all committed tasks in the range |
| Interventions per run | total interventions / runs |
| Runs without intervention | Succeeded runs with zero interventions / Succeeded runs |
| Cost per succeeded run | notional cost of **all** finished runs in the range (failed and stopped included) / Succeeded runs |
| Tokens per succeeded run | same rule as cost |
| Cost per 100 changed lines | notional cost of all finished runs / (lines added + removed of Succeeded runs) × 100 |
| Active time | median and 90th percentile, Succeeded runs only |
| Top rejection causes | the five most frequent causes |

Each figure states how many runs it is based on, and how many were left out because a value was unknown.

## 8. Surfaces

- **API**: `GET /api/runs/{id}/scorecard` (404 for an unknown run, a scorecard with outcome `open` for a run that is not
  finished), `GET /api/metrics` with optional `repo`, `model`, `since`, `until` (dates, inclusive).
- **CLI**: `cfactory metrics [--repo <name>] [--model <name>] [--since <date>] [--until <date>]`. Prints the totals and a
  table per week. Needs a running factory, like `cfactory status`.
- **Dashboard**: a Scorecard block on the run page, after the Executions block; a Metrics page reached from the top bar.
- **README**: a "Metrics" section with every definition from sections 6 and 7.

## 9. Acceptance criteria

1. The parser stores cache creation tokens, cache read tokens, cost, turns and API duration for every new execution;
   a `result` event without one of these fields stores `NULL` for it, not `0`. Unit tests cover both cases.
2. `InputTokens` keeps its current meaning, and the Executions block shows the same numbers as before.
3. A run that is paused and resumed has one closed `run_pauses` row per pause, and its scorecard active time equals
   wall-clock minus the paused time. Unit test with a fixed clock.
4. Every committed task has `lines_added` and `lines_removed`.
5. Proceed, retry, fix, accept, stop and manual resume each record exactly one intervention, whichever entry point
   (CLI, API, dashboard) is used. An automatic resume records none.
6. The schema upgrade runs on a database of the previous version without losing data, and older rows read as unknown.
7. The scorecard and the metrics follow the definitions in sections 6 and 7. Unit tests on hand-built run data cover:
   first-pass yield, attempts per task, rejections by cause, cost per succeeded run including the cost of failed runs,
   and the exclusion and counting of unknown values.
8. `GET /api/runs/{id}/scorecard`, `GET /api/metrics` and `cfactory metrics` return the same figures for the same filter.
9. The run page shows the Scorecard block, and the dashboard has a Metrics page with the filters of section 8.
10. The README has a "Metrics" section with the definitions.

## 10. Related increments

- Increment 2, benchmark (`2026-11-27-benchmark-design.md`): replays a fixed set of cases and reports their
  scorecards.
- Increment 3, pull request outcome (`2026-11-27-pr-outcome-design.md`): adds merge, human-edit and revert figures to
  the scorecard and the metrics.
