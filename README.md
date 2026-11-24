# cFactory

cFactory is a local "software factory". You hand it a PBI, and it runs Claude Code agents on it in the background.
A dashboard at http://localhost:8080 shows the queue, the active run, finished runs and live agent output.
Everything runs on your machine, with your own Claude Code login. No API keys are used or stored.

**Slice 1 limits.** This first slice is the infrastructure only. A submitted PBI is queued, snapshotted (frozen and hashed)
and *summarised* by an agent. There is no implementation, review, evidence report or pull request yet.
For the roadmap see `docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md`.

## Prerequisites

- Windows 11, a normal user account (the installer needs no admin rights).
- .NET SDK 10.
- Podman, with a running podman machine (`podman machine start`). Needed for the dashboard.
- Claude Code (`claude` on PATH), logged in.
- Azure CLI with the `azure-devops` extension (`az extension add --name azure-devops`). Only the `/factory-submit` skill needs it.
  Set your defaults once, with placeholders replaced by your own values:
  `az devops configure --defaults organization=https://dev.azure.com/<your-org> project=<your-project>`
  and sign in with `az login` (or set `AZURE_DEVOPS_EXT_PAT`).

## Install

From the repository root:

```
powershell.exe -ExecutionPolicy Bypass -File install.ps1
```

The script checks the prerequisites (each prints `[ok]` or `[missing]` with a fix hint), then:

1. publishes `cfactory.exe` to `%LOCALAPPDATA%\cFactory\bin` and adds that folder to your user PATH,
2. publishes the dashboard on the host and builds the image `cfactory-dashboard:local` with podman,
3. removes any old `cfactory-dashboard` container, so the next `cfactory start` recreates it from the new image,
4. copies the skill to `~\.claude\skills\factory-submit`,
5. writes a default `config.json` if there is none.

Open a **new terminal** afterwards so the PATH change takes effect.

Switches: `-CheckOnly` (check prerequisites, change nothing), `-SkipImage` (no dashboard image, no podman needed),
`-NoPathUpdate`, `-SkillsDir <path>` (default `$HOME\.claude\skills`).
The image is built on the host, not inside a container, because the podman machine often has no outbound internet.
The first build pulls `mcr.microsoft.com/dotnet/aspnet:10.0`; the podman machine needs network access once for that.

## Daily use

```
cfactory start                 # run the factory (keep this terminal open); starts the dashboard container
cfactory start --no-dashboard  # factory only, no container
cfactory submit --text "say hello"
cfactory status                # queued, active and recent runs
cfactory stop <run-id>         # stop a queued or running run
cfactory shutdown              # stop agents and exit the factory
```

To submit a PBI, in a Claude Code session type `/factory-submit 12345`. The skill runs its script `submit-pbi.ps1`
(installed next to the skill), which fetches the PBI with `az` (read only), writes a snapshot of its title, type, description and
acceptance criteria exactly as returned, and runs `cfactory submit --pbi 12345 --snapshot-file <file>`.
The PBI text never passes through the model or a hand-built command line.
You can also run the script yourself, from PowerShell: `powershell.exe -File $HOME\.claude\skills\factory-submit\submit-pbi.ps1 -Id 12345`.
`--title` is optional with `--pbi`: without it the run title is taken from the snapshot's first line (`# PBI <id>: <title>`), else `PBI <id>`.
Open http://localhost:8080 to follow the run: Queue, then Active, then Finished.
By default one run is active at a time; the rest wait in the queue.

## Where things live

State is in `%LOCALAPPDATA%\cFactory\`:

| Path | Content |
|---|---|
| `factory.db` | run history (SQLite) |
| `config.json` | settings, below |
| `bin\` | `cfactory.exe` and its files |
| `work\` | scratch folders for runs |

Set the environment variable `CFACTORY_HOME` to use another folder instead (for both `install.ps1` and `cfactory`).

### Config keys (`config.json`)

| Key | Default | Meaning |
|---|---|---|
| `apiPort` | `5080` | Factory API port on 127.0.0.1 |
| `dashboardPort` | `8080` | Dashboard port on 127.0.0.1 |
| `maxActiveRuns` | `1` | Runs at the same time |
| `claudePath` | `"claude"` | The `claude` executable |
| `models` | `{ "summarise": "haiku" }` | Model per role |

Both ports listen on loopback only. Restart the factory after changing the file.
The dashboard container is created with the port it was first started with: after changing `dashboardPort`, run `podman rm -f cfactory-dashboard` so the next `cfactory start` recreates it.

## Upgrade

Pull the latest changes and run `install.ps1` again. If the factory is running, run `cfactory shutdown` first
(Windows cannot replace a running `cfactory.exe`). Your `factory.db` and `config.json` are kept.

## Uninstall

1. `cfactory shutdown`
2. Remove `%LOCALAPPDATA%\cFactory\bin` from your user PATH (Settings, System, About, Advanced system settings, Environment Variables).
3. Delete the state folder `%LOCALAPPDATA%\cFactory` (this removes run history).
4. Delete `~\.claude\skills\factory-submit`.
5. `podman rm -f cfactory-dashboard` and `podman rmi cfactory-dashboard:local`.

## Troubleshooting

- **"Factory is not running. Start it with: cfactory start"**: `cfactory start` is not running, or it uses a different `apiPort`. Start it in a terminal and keep it open.
- **"Port 5080 is in use by another program."** (or "Factory is already running"): another program uses the port, or the factory is already up (check with `cfactory status`). Stop the other program, or set a different `apiPort` / `dashboardPort` in `config.json`.
- **Dashboard shows "Factory not connected"**: the factory is not running, or has shut down. Run `cfactory start`. The factory dials the dashboard, so start order does not matter.
- **Dashboard does not open / `cfactory start` warns about the container**: check that the podman machine is running (`podman machine start`) and that the image exists (`podman images cfactory-dashboard`). The factory itself works without the dashboard.
- **`install.ps1` fails at "podman build"**: the podman machine could not pull the base image `mcr.microsoft.com/dotnet/aspnet:10.0`. Check the machine's network (`podman machine ssh -- curl -sI https://mcr.microsoft.com`), or pull the image once from a network that works, then run `install.ps1` again.
- **`cfactory` not found after install**: open a new terminal, or run `install.ps1` without `-NoPathUpdate`.

## Manual end-to-end check

Run this after installing to confirm everything works:

1. `powershell.exe -ExecutionPolicy Bypass -File install.ps1` : all `[ok]`.
2. New terminal: `cfactory start` : prints the API and dashboard URLs.
3. `cfactory submit --text "say hello"` : prints `Queued run #1`; the dashboard shows it finish.
4. In a Claude Code session: `/factory-submit <a real PBI id>` : the skill runs `submit-pbi.ps1` and reports `Queued run #<n>`; the run appears in Queue, then Active, then Finished; the detail page shows the PBI snapshot and a summary listing its acceptance criteria.
5. Submit three items quickly : one Active, two in Queue.
6. `cfactory stop <id>` on the active one : `Stopping run #<id>.` and later `Stopped`; no `claude` process is left (`Get-Process claude` is empty or unchanged from before).
7. Press Ctrl+C in the factory terminal during a run : that run ends as `Stopped`; queued runs stay queued and proceed after `cfactory start`.
8. Start a run, then kill the process hard (`taskkill /F /IM cfactory.exe`) and run `cfactory start` again : that run is `Failed: factory restarted`; queued runs proceed.
9. `cfactory shutdown` : the factory exits; the dashboard shows `Factory not connected`.

## Development

`dotnet build` and `dotnet test` at the repository root. `InstallScriptTests` and `SubmitPbiScriptTests` shell out to `install.ps1` and `submit-pbi.ps1` with temporary directories (the installer tests pass `-SkipPrereqChecks -SkipImage -NoPathUpdate`); the installer tests are slow because they publish the host.
