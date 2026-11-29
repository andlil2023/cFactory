---
name: factory-submit
description: Submit an Azure DevOps PBI or GitHub issue to cFactory. Use /factory-submit <pbi-id> [repo] or /factory-submit --issue <number-or-URL> [repo].
---

# factory-submit

For `--issue <number-or-URL> [repo]`, call `cfactory submit --issue "<number-or-URL>"` and add `--repo "<name>"` only when the user supplied it. An issue number must be positive and requires a configured GitHub repository name. A URL must be a plain `https://github.com/owner/repository/issues/number` URL (no query, fragments, or shell characters). The optional repository name must match `^[A-Za-z0-9][A-Za-z0-9._-]*$`. Reject invalid arguments without altering them. Let cFactory read and snapshot the issue itself; do not fetch or edit the issue. Report the queued run number, or report the error and stop. Without a repository the issue is summarised only.

The Azure DevOps workflow below sends one Azure DevOps PBI to the local cFactory, which queues a run and shows it on the dashboard.
With a repository name the run implements the PBI in a worktree of that repository. Without one it only summarises the PBI.
The work item is only read. It is never edited, updated, commented on or moved to another state.

A script does all the work, so the PBI text never passes through you and is never retyped or put on a command line.

## Steps

1. **PBI id.** Take the numeric PBI id from the arguments (`/factory-submit 12345`). If none was given, ask the user for it. Do not guess one from the branch name.

2. **Repository.** The optional second argument is the name of a repository configured in cFactory (`/factory-submit 12345 myrepo`).
   If the user names no repository, submit without one, which is a summarise run, and say so in the report.
   Never guess a repository name, and do not take one from the current folder or branch.
   A repository name has only letters, digits, `.`, `_` and `-`, and starts with a letter or digit. Pass it in double quotes: `-Repo "<name>"`.
   If the name the user gave does not match that, stop and tell the user. Never change, clean up or guess the name.

3. **Run the script** `submit-pbi.ps1`, which is in the same folder as this SKILL.md:

   ```
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<folder of this SKILL.md>\submit-pbi.ps1" -Id <id>
   ```

   With a repository, add `-Repo "<name>"`:

   ```
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<folder of this SKILL.md>\submit-pbi.ps1" -Id <id> -Repo "<name>"
   ```

   The script calls `az boards work-item show --id <id> --output json` (read only, with the developer's `az` login and `az devops` defaults),
   writes the snapshot file with the fields exactly as returned, and runs `cfactory submit --pbi <id> --snapshot-file <path>` (plus `--repo <name>` with `-Repo`).
   Do not fetch the work item yourself, do not write the snapshot yourself and do not build any `cfactory` command line.

4. **Report.** On success the script prints `Queued run #<n>: <title>`. Tell the user the run number and that progress is at http://localhost:8080.
   If no repository was given, say that the run only summarises the PBI.
   On failure, show the script's output unchanged and stop. Do not retry and do not try to start the factory yourself.
   For example `Unknown repository '<name>'. Configured repositories: a, b.` is shown as is: do not pick another repository for the user.
   For example `Factory is not running. Start it with: cfactory start` means the user must run `cfactory start` in a terminal.
   If `az` reports that no organization or project is set, tell the user to run
   `az devops configure --defaults organization=<url> project=<name>` (and `az login`), then try again.

## Rules

- Read only: never run `az boards work-item update`, `create`, or anything else that changes Azure DevOps.
- One PBI per invocation.
