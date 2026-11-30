# Pull request outcome: track merges, human edits and reverts of factory pull requests

Date: 2026-11-27
Status: draft, increment 3 of 3
Builds on: increment 1, run metrics (`2026-11-27-run-metrics-design.md`), and `cfactory pr`
(`PullRequestService`). It must be implemented after increment 1 is merged.

## 1. Intent and why

A run that Succeeded is not yet a change that was kept. The strongest sign that the factory did well is what
happened to its pull request: it was merged without changes, it needed human commits first, it was abandoned, or it
was reverted later. Published studies of agent pull requests use exactly these signals (acceptance rate, merged
without modification, revert rate).

This change reads the outcome of each factory pull request from Azure DevOps and adds it to the scorecard and the
factory metrics.

## 2. Goals

At the end of this change a developer can:

1. Run `cfactory pr-sync [<run-id>]` to read the current outcome of one or all factory pull requests.
2. Let the running factory do the same on a schedule (`prSyncMinutes`).
3. See, on the run page and in the scorecard, the pull request status, merge time, human commits and lines added
   after the factory's last commit, and a possible revert.
4. See in the factory metrics: pull request yield, merged-as-is rate, time to merge and revert rate.

## 3. Non-goals

- The factory never writes to Azure DevOps here: no comments, votes, status changes or completion.
- No tracking of pull requests that the factory did not open (`runs.pr_id` is null).
- No defect or incident tracking beyond reverts.
- No GitHub support.

## 4. Anti-goals

The change is a failure, even if it technically works, when:

- it changes a branch, the working tree or the checked-out commit of the developer's clone;
- a failed `az` or `git` call is stored as an outcome (for example as "abandoned") instead of being retried later;
- a possible revert is presented as certain.

## 5. Reading the outcome

For each run with a `pr_id`, the sync:

1. Runs `az repos pr show --id <pr_id> --output json` (read only) in the run's repository and reads `status`
   (`active`, `completed`, `abandoned`), `creationDate`, `closedDate`, `lastMergeSourceCommit.commitId` and
   `isDraft`.
2. For a `completed` pull request, compares the factory's last commit of the run with `lastMergeSourceCommit`:
   - equal: **merged as-is**;
   - different: fetches that one commit with `git fetch --no-tags origin <commitId>` (this writes objects and
     `FETCH_HEAD` only; no branch or ref of the clone changes), then counts the commits and the lines added and removed
     between the factory's last commit and that commit (`git rev-list --count`, `git diff --numstat`). These are the
     **human commits** and **human lines**.
3. For 30 days after `closedDate` of a completed pull request, looks for a **possible revert**: a completed pull
   request into the same target branch whose title starts with `Revert` and contains the original pull request's
   title or id (`az repos pr list --status completed --target-branch <branch> --output json`). It stores the revert's
   id and marks it "possible".
4. Stores the outcome with the time of the sync.

A pull request is synced again on each sync until it is `abandoned`, or `completed` and more than 30 days past
`closedDate`. After that it is final and no longer queried.

When `az` or `git` fails, the sync stores nothing for that run, logs one line with the command and its output, and
tries again at the next sync. `cfactory pr-sync` prints the failures and exits non-zero when at least one sync failed.

## 6. Schedule

- `prSyncMinutes` in `config.json`: default `60`, `0` turns the scheduled sync off. At least 0.
- The scheduled sync runs inside the running factory, one pull request at a time, never while a run is `Paused` by a
  usage limit or doing its own `cfactory pr`. It never blocks the run queue.
- `cfactory pr-sync` (all) and `cfactory pr-sync <run-id>` (one) run a sync at once through the API
  (`POST /api/pr-sync`, `POST /api/runs/{id}/pr-sync`).

## 7. Storage

One schema upgrade with the next free `user_version`:
`pr_outcomes (run_id PRIMARY KEY, status, created_at, closed_at NULL, merged_as_is NULL, human_commits NULL,
human_lines_added NULL, human_lines_removed NULL, revert_pr_id NULL, final INTEGER, synced_at)`.

## 8. Metrics

Added to the increment 1 scorecard: pull request status, time from run finished to pull request merged, merged as-is,
human commits and lines, possible revert.

Added to the factory metrics, over the runs with a pull request in the filter:

| Metric | Definition |
|---|---|
| Pull request yield | completed / (completed + abandoned). Active pull requests are counted separately. |
| Merged-as-is rate | merged as-is / completed |
| Human lines share | human lines (added + removed) / (factory lines + human lines), over completed pull requests |
| Time to merge | median and 90th percentile from pull request creation to `closedDate`, completed only |
| Possible revert rate | completed pull requests with a possible revert / completed pull requests that are final |

## 9. Acceptance criteria

1. `cfactory pr-sync` reads every non-final factory pull request and stores its outcome. `az` is only called with
   `repos pr show` and `repos pr list`.
2. A completed pull request whose `lastMergeSourceCommit` is the factory's last commit is stored as merged as-is with
   zero human commits and lines.
3. A completed pull request with later commits stores the right human commit count and lines. A test with a local
   git repository proves that the sync changes no branch, ref (other than `FETCH_HEAD`) or working tree of the clone.
4. A failed `az` or `git` call stores nothing for that run, is logged, and the pull request is synced again next time.
5. A pull request is final, and no longer queried, when it is abandoned, or completed more than 30 days ago.
6. A completed `Revert ...` pull request into the same target branch within 30 days is stored as a possible revert,
   and shown as "possible".
7. `prSyncMinutes: 0` turns the scheduled sync off; the default is 60.
8. The scorecard, the run page, the factory metrics, `cfactory metrics` and the API show the figures of section 8.
   Unit tests cover each definition with hand-built outcomes.
9. The README has a "Pull request outcome" section: what is read, the schedule, the definitions, and that nothing
   is written to Azure DevOps.
