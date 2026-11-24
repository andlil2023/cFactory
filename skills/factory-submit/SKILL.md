---
name: factory-submit
description: Submit an Azure DevOps PBI to the local cFactory software factory. Use for `/factory-submit <pbi-id>`, or when the user asks to send, queue or submit a PBI to the factory.
---

# factory-submit

Sends one Azure DevOps PBI to the local cFactory, which queues a run and shows it on the dashboard.
You only read the work item. Never edit, update, comment on or change the state of a work item.

## Steps

1. **PBI id.** Take the numeric PBI id from the arguments (`/factory-submit 12345`). If none was given, ask the user for it. Do not guess one from the branch name.

2. **Fetch the work item (read only).** Run:

   ```
   az boards work-item show --id <id> --output json
   ```

   This uses the developer's `az` login and `az devops` defaults (organization and project). If the command fails because no organization or project is set, tell the user to run
   `az devops configure --defaults organization=<url> project=<name>`, or to sign in with `az login` / set `AZURE_DEVOPS_EXT_PAT`, and stop.
   From the JSON read these fields under `fields`:
   `System.Title`, `System.Description`, `Microsoft.VSTS.Common.AcceptanceCriteria`, `System.WorkItemType`.
   If `System.Description` or the acceptance criteria field is missing or empty, leave that section empty.

3. **Write the snapshot file.** The factory freezes and hashes this file, so copy each field value exactly as returned:
   no summarising, no reformatting, no HTML stripping, no trimming, no translation.
   Write the file in the system temp folder (for example `$env:TEMP\cfactory-pbi-<id>.md`), UTF-8 without a byte order mark, in exactly this layout:

   ```
   # PBI <id>: <title>
   Type: <work item type>

   ## Description
   <description as returned>

   ## Acceptance Criteria
   <acceptance criteria as returned>
   ```

   Write it with a method that does not alter the text (a file write tool, or PowerShell `[System.IO.File]::WriteAllText` with `[System.Text.UTF8Encoding]::new($false)`). Do not pass the field text through shell quoting that could change it.

4. **Submit.** Run:

   ```
   cfactory submit --pbi <id> --title "<title>" --snapshot-file "<path>"
   ```

   `<title>` is `System.Title` unchanged (escape any double quote for the shell).

5. **Report.** Tell the user the queued run number from the output (`Queued run #<n>: <title>`) and that progress is at http://localhost:8080.
   If the command prints an error, show that line unchanged. Do not retry and do not try to start the factory yourself.
   For example `Factory is not running. Start it with: cfactory start` means the user must run `cfactory start` in a terminal.

## Rules

- Read only: never run `az boards work-item update`, `create`, or anything else that changes Azure DevOps.
- Never edit the snapshot after writing it.
- One PBI per invocation.
