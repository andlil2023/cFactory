---
name: factory-submit
description: Submit an Azure DevOps PBI to the local cFactory software factory. Use for `/factory-submit <pbi-id>`, or when the user asks to send, queue or submit a PBI to the factory.
---

# factory-submit

Sends one Azure DevOps PBI to the local cFactory, which queues a run and shows it on the dashboard.
The work item is only read. It is never edited, updated, commented on or moved to another state.

A script does all the work, so the PBI text never passes through you and is never retyped or put on a command line.

## Steps

1. **PBI id.** Take the numeric PBI id from the arguments (`/factory-submit 12345`). If none was given, ask the user for it. Do not guess one from the branch name.

2. **Run the script** `submit-pbi.ps1`, which is in the same folder as this SKILL.md:

   ```
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<folder of this SKILL.md>\submit-pbi.ps1" -Id <id>
   ```

   The script calls `az boards work-item show --id <id> --output json` (read only, with the developer's `az` login and `az devops` defaults),
   writes the snapshot file with the fields exactly as returned, and runs `cfactory submit --pbi <id> --snapshot-file <path>`.
   Do not fetch the work item yourself, do not write the snapshot yourself and do not build any `cfactory` command line.

3. **Report.** On success the script prints `Queued run #<n>: <title>`. Tell the user the run number and that progress is at http://localhost:8080.
   On failure, show the script's output unchanged and stop. Do not retry and do not try to start the factory yourself.
   For example `Factory is not running. Start it with: cfactory start` means the user must run `cfactory start` in a terminal.
   If `az` reports that no organization or project is set, tell the user to run
   `az devops configure --defaults organization=<url> project=<name>` (and `az login`), then try again.

## Rules

- Read only: never run `az boards work-item update`, `create`, or anything else that changes Azure DevOps.
- One PBI per invocation.
