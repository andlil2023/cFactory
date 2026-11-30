# Pull request sync: read GitHub pull requests too

Date: 2026-11-30
Status: draft
Builds on: the pull request outcome sync of run 44 (`src/CFactory.Core/PullRequestSync.cs`, `pr_outcomes`, schema V15)
and GitHub hosting (`run.HostingProvider`, `run.GitHubRepository`, `GitHubRepository`, `GitHubCli` in
`src/CFactory.Core`). Replaces GitHub pull request #6 (branch `cfactory/run-5`), which was closed because it duplicated
the run 44 sync. Its `gh pr view` call in `PullRequestSync.cs` on that branch may be used as a reference.

## 1. Intent and why

The pull request sync reads the outcome of factory pull requests from Azure DevOps only. Runs hosted on GitHub are
skipped by the scheduled sync and refused by `cfactory pr-sync <run-id>`, so their pull requests never reach the
scorecard or the factory metrics. This change reads GitHub pull requests the same way, read-only, into the same
`pr_outcomes` table.

## 2. Goals

1. The scheduled sync and `cfactory pr-sync [<run-id>]` read the outcome of GitHub-hosted runs that have a pull request.
2. The outcome has the same fields as for Azure DevOps: status, created and closed time, merged as-is, human commits,
   human lines added and removed, possible revert, final.
3. The scorecard, the factory metrics, the run page and the API show GitHub outcomes exactly like Azure DevOps ones.

## 3. Non-goals

- No schema change. `pr_outcomes` already holds every field.
- Nothing is written to GitHub: no comments, reviews, labels, merges or status changes.
- No GitHub Enterprise hosts; github.com only, as for opening pull requests.
- No change to the Azure DevOps path.

## 4. Anti-goals

The change is a failure, even if it technically works, when:

- a `gh` call that fails is stored as an outcome instead of being logged and retried at the next sync;
- a GitHub run is read with `az`, or an Azure DevOps run with `gh`;
- the sync changes a branch, the working tree or a ref (other than `FETCH_HEAD`) of the developer's clone.

## 5. Reading a GitHub outcome

For a run with `HostingProvider == github`, a pull request id and a valid `GitHubRepository`:

1. `gh pr view <id> --repo <owner/name> --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title`
   (read only, with `GitHubCli.Environment`, like the existing `gh` calls). Status mapping: `OPEN` is `active`,
   `MERGED` is `completed`, `CLOSED` (not merged) is `abandoned`. `closedAt` is the merge time for a merged pull request.
2. For a merged pull request, compare the factory's last commit of the run with `headRefOid`, in the same way the
   Azure DevOps path compares with `lastMergeSourceCommit`: equal is merged as-is; different fetches that one commit
   (`git fetch --no-tags origin <headRefOid>`) and counts human commits and lines with the existing code.
3. Possible revert, for 30 days after the merge: a merged pull request into the same base branch whose title starts
   with `Revert` and contains the original title or `#<id>`:
   `gh pr list --repo <owner/name> --state merged --base <baseRefName> --json number,title,mergedAt`.
4. The same final rule as Azure DevOps: final when abandoned, or merged more than 30 days ago.

Remove the guard that skips GitHub-hosted runs in `SyncAllAsync` and refuses them in `SyncRunAsync`. A run with a
hosting provider that is neither `azure-devops` nor `github`, or a GitHub run without a valid `GitHubRepository`,
is still skipped by the scheduled sync and refused by `pr-sync <run-id>` with a clear message.

The read-only allow-list of commands that the sync tests enforce gets the two `gh` commands above, and nothing else.

## 6. Acceptance criteria

1. An open, a merged and a closed GitHub pull request are stored as `active`, `completed` and `abandoned`, with the
   right created and closed times. Unit tests with a fake command runner.
2. A merged GitHub pull request whose `headRefOid` is the factory's last commit is merged as-is with zero human
   commits and lines; one with later commits stores the right counts. Unit tests.
3. A merged `Revert ...` pull request into the same base branch within 30 days is stored as a possible revert.
4. A failing `gh` call stores nothing, is logged with the command and its output, and is retried at the next sync.
5. The sync calls `gh` only for GitHub-hosted runs and `az` only for Azure DevOps runs, and `gh` only with
   `pr view` and `pr list`. Tests enforce this with the allow-list.
6. `cfactory pr-sync <run-id>` on a GitHub-hosted run reads it; the existing test that expects a refusal is replaced.
   A GitHub run without a valid `GitHubRepository` is refused with a message that names the missing setting.
7. GitHub outcomes appear in the scorecard, the factory metrics and the run page like Azure DevOps outcomes.
8. The README's "Pull request outcome" section describes both providers, the `gh` commands, and that nothing is
   written to GitHub.
