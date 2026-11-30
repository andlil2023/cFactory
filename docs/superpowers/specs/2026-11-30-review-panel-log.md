# Review panel: log which reviewers run, and when each starts and ends

Date: 2026-11-30
Status: draft

## 1. Intent and why

The review panel already runs its reviewers in parallel (`StepRunner`, `Task.WhenAll`), each as its own execution
`review:<name>#<round>`. But the run log only gets one line per reviewer when it ends
(`review:<name>#<round>: pass (0 blocking, 2 advisory)`), and the failure reason names only the failed reviewers.
A developer cannot see from the log which reviewers were planned, which are still running, or how long each took.

## 2. What to log

In the run log (the factory output of the run, shown on the dashboard), for each panel round:

1. When the round starts: `review panel round <n>: <count> reviewers in parallel: <name> (<model>), ...`.
   When a reviewer is configured but does not run (disabled, or not selected for this repository), it is listed after
   that: `not run: <name> (<reason>)`.
2. When each reviewer starts: `review:<name>#<n>: started (<model>)`.
3. When each reviewer ends, the existing line, extended with its duration and tokens:
   `review:<name>#<n>: pass (0 blocking, 2 advisory) in 1m 12s, <input>/<output> tokens`. An error ends with
   `review:<name>#<n>: error in <duration>: <message>`.
4. When the round ends: `review panel round <n>: <passed>/<total> passed in <wall-clock>: acceptance pass,
   code-quality fail, ...`. The wall-clock is the time from round start to the last reviewer's end, so the gain from
   running in parallel is visible next to the per-reviewer durations.

## 3. Dashboard

The run page's Review panel block shows, for the current round, one badge per reviewer that changes live from
`running` to `pass`, `fail` or `error`, with its duration once it ends. It updates on the existing run-changed and
output notifications, without a reload.

## 4. Non-goals

- No change to how reviewers run, their prompts, or how the factory decides the outcome.
- No change to the per-task review.

## 5. Acceptance criteria

1. A panel round logs the lines of section 2, in that order per reviewer, with names, models, durations and tokens.
   Scheduler tests with a fake agent runner and a fake clock, with two reviewers, one of which fails.
2. A reviewer that errors logs the error line, and the round summary counts it as not passed.
3. Reviewers that are configured but not run are listed in the start line with the reason.
4. The round summary's wall-clock is shorter than the sum of the reviewer durations when the reviewers overlap.
   Test with a fake clock and two overlapping reviewers.
5. The Review panel block shows a live `running` badge per reviewer during a round, and the final status and
   duration afterwards. Dashboard tests.
6. The README's Review panel section describes the log lines.
