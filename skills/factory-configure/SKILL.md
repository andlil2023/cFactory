---
name: factory-configure
description: Help add or edit a cFactory repository, hosting, verification, backend and role models using the interactive PowerShell configuration wizard.
---

# Configure cFactory

The wizard lives at `../../scripts/Configure-Factory.ps1` relative to this skill directory in the cFactory checkout. Resolve that path before giving the user a command. If this skill was copied elsewhere, ask for the cFactory checkout path; do not guess or create an alternative script.

Ask the developer to run the wizard in an interactive PowerShell terminal:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File <absolute-path-to-Configure-Factory.ps1>
```

Use `-ConfigPath <absolute-path>` only when the user explicitly wants a different factory configuration. Otherwise the wizard respects CFACTORY_HOME and the normal local application data location.

Do not launch Read-Host prompts through a noninteractive agent tool. Explain the prompts and help interpret errors instead. Never invent model IDs: the wizard reads the installed Pi catalog with a configured/custom fallback; Claude uses haiku/sonnet/opus aliases. Catalog presence is not proof of account access.

Backend and role models affect the entire factory; hosting and verification can vary by repository. The wizard preserves unrelated settings, previews edits, requires confirmation and creates a backup. It does not install dependencies, authenticate, restart the factory, stop runs or migrate existing runs. Ask separately before any of those actions. Never request credentials in chat or put credentials into config.json.
