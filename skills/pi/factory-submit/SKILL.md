---
name: factory-submit
description: Submit an Azure DevOps PBI or GitHub issue to cFactory. Use /skill:factory-submit <pbi-id> [repo] or /skill:factory-submit --issue <number-or-URL> [repo].
disable-model-invocation: true
---

# Submit a work item to cFactory

For `--issue <number-or-URL> [repo]`, call `cfactory submit --issue "<number-or-URL>"` and add `--repo "<name>"` only when the user supplied it. An issue number must be positive and requires a configured GitHub repository name. A URL must be a plain `https://github.com/owner/repository/issues/number` URL (no query, fragments, or shell characters). Reject invalid arguments without altering them. The optional repository name must match `^[A-Za-z0-9][A-Za-z0-9._-]*$`. Let cFactory read and snapshot the issue itself; do not fetch or edit the issue. Report the queued run number, or report the error and stop. Without a repository the issue is summarised only.

For an Azure DevOps PBI:

1. Take the numeric PBI ID and optional configured repository name from the user's arguments. Ask for the ID if it is missing. Do not guess a repository. A supplied repository name must match `^[A-Za-z0-9][A-Za-z0-9._-]*$`.
2. Invoke the PowerShell script installed alongside this skill:

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<skill-directory>\submit-pbi.ps1" -Id <id>
   ```

   Add `-Repo "<name>"` only when the user provided a repository. Resolve `<skill-directory>` from this skill's actual path.
3. Report the queued run number and point to the dashboard at http://localhost:8080. If no repository was supplied, say the run only summarises. On failure, show the script's error and stop; don't retry or start the factory yourself.

The script reads the PBI and passes the snapshot to cFactory as a file. Do not fetch or rewrite the work item yourself. This skill never writes to Azure DevOps.
