# cFactory

cFactory is a local "software factory". You hand it a PBI, and it runs Claude Code agents on it in the background.
A dashboard at http://localhost:8080 shows the queue, the active run, finished runs and live agent output.
Everything runs on your machine, with your own Claude Code login. No API keys are used or stored.

**Limits.** A submitted PBI is queued, snapshotted (frozen and hashed) and *summarised* by an agent.
If you also name a repository, an agent implements the PBI in a git worktree and the factory commits the result
(see "Running against a repository"). The result is not built or tested, and there is no review, evidence report or pull request yet.
For the roadmap see `docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md`.

## Prerequisites

- Windows 11, a normal user account (the installer needs no admin rights).
- .NET SDK 10.
- Git (`git` on PATH). Needed to run against a repository.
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
2. copies the skill to `~\.claude\skills\factory-submit`,
3. writes a default `config.json` if there is none,
4. publishes the dashboard on the host and builds the image `cfactory-dashboard:local` with podman,
5. removes any old `cfactory-dashboard` container, so the next `cfactory start` recreates it from the new image.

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
cfactory submit --text "<prompt>" --repo <name>   # implement in a repository, see below
cfactory submit --pbi <id> --snapshot-file <file> --repo <name>
cfactory status                # queued, active and recent runs
cfactory stop <run-id>         # stop a queued or running run
cfactory clean <run-id>        # remove the worktree of a finished repository run
cfactory shutdown              # stop agents and exit the factory
```

To submit a PBI, in a Claude Code session type `/factory-submit 12345`. To run it against a configured repository, add its name: `/factory-submit 12345 cfactory`. The skill runs its script `submit-pbi.ps1`
(installed next to the skill), which fetches the PBI with `az` (read only), writes a snapshot of its title, type, description and
acceptance criteria exactly as returned, and runs `cfactory submit --pbi 12345 --snapshot-file <file>`.
The PBI text never passes through the model or a hand-built command line.
You can also run the script yourself, from PowerShell: `powershell.exe -File $HOME\.claude\skills\factory-submit\submit-pbi.ps1 -Id 12345` (add `-Repo <name>` for a repository run).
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
| `models` | `{ "summarise": "haiku", "implement": "sonnet" }` | Model per role |
| `repos` | `{}` | Repositories a run can target, below |
| `maxAttempts` | `3` | Attempts per agent step, at least 1 |
| `worktreeRoot` | `null` | Where worktrees are created, below |

Both ports listen on loopback only. Restart the factory after changing the file.
The dashboard container is created with the port it was first started with: after changing `dashboardPort`, run `podman rm -f cfactory-dashboard` so the next `cfactory start` recreates it.

## Running against a repository

Add the repositories the factory may work on to `config.json`, each with the path of your local clone and the branch new work is cut from:

```json
{
  "repos": {
    "cfactory": { "path": "C:\\Users\\me\\source\\repos\\cFactory", "baseBranch": "main" }
  },
  "maxAttempts": 3,
  "worktreeRoot": null,
  "models": { "summarise": "haiku", "implement": "sonnet" }
}
```

- `repos`: name, local clone path and base branch. Empty by default.
- `maxAttempts`: how many times the implement step may run (default 3, at least 1). Another attempt follows when the agent changed no file, or when a verify command (below) failed.
- `worktreeRoot`: where worktrees are created. `null` means `%LOCALAPPDATA%\cFactory\worktrees`. A short path such as `C:\cf` helps against Windows path limits.
  A plain local folder is recommended. In a OneDrive-style synced folder the run may fail with `workspace tampered`, because such folders can contain placeholder directories that look like directory links.
- Restart the factory after changing the file. `cfactory start` warns about a repository whose path does not exist.

Submit against a repository with `--repo`:

```
cfactory submit --text "Add a line 'hello' to README.md" --repo cfactory
cfactory submit --pbi 12345 --snapshot-file <file> --repo cfactory
```

Or `/factory-submit 12345 cfactory` in Claude Code. An unknown name is refused and the configured names are listed.
Without `--repo` a run only summarises, as before. `cfactory status` shows `[<repo>]` after the run id.

A repository run has three steps: `prepare-workspace`, `implement` and `commit`.

- The worktree is `<worktreeRoot>\run-<id>` and the branch is `cfactory/run-<id>`.
- The branch is cut from `baseBranch` as it is in your local clone. The factory does not fetch, push or open a pull request.
  Your own checkout is not touched.
- The implement agent only has the tools Read, Grep, Glob, Edit and Write. It cannot run commands. It uses `sonnet` by default.
- The factory makes one commit on the branch, with your git identity. The run page on the dashboard shows the repository, attempts and changed files.
- The result is built and tested only when the repository has `verify` commands (below). Without them it is **not built or tested**: review it yourself.
- Commit hooks do not run on the factory's commit, and no hook of the repository ever runs on the factory's git commands.
- A run fails with `workspace tampered: ...` if the worktree's `.git` file was changed, a nested git repository appeared, or the worktree contains a directory link (junction or symlink).
  So a repository that legitimately contains directory symlinks cannot be committed by the factory.
- A `claude` error or a usage limit fails the run. It is not retried.

### Verify commands

A repository can list build and test commands under `verify`. The factory runs them in the worktree after each attempt:

```json
{
  "repos": {
    "cfactory": {
      "path": "C:\\Users\\me\\source\\repos\\cFactory",
      "baseBranch": "main",
      "verify": [
        { "name": "build", "command": "dotnet", "args": ["build", "CFactory.slnx", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"], "timeoutMinutes": 15 },
        { "name": "test", "command": "dotnet", "args": ["test", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"] }
      ]
    }
  }
}
```

- `name`: letters, digits, `.`, `_` and `-`, starting with a letter or digit, unique within the repository. It appears in the output and in the feedback.
- `command`: a program name found on PATH, or a full path. A relative path with a folder is taken relative to the worktree. There is no shell: write `dotnet`, not `dotnet build && dotnet test`. A `.cmd` or `.bat` file is run through `cmd.exe`.
- `args`: the arguments, one per entry. Optional.
- `timeoutMinutes`: at least 1, default 30.
- A repository without `verify` behaves as before.

After each attempt the factory checks, in this order:

1. The agent changed at least one file.
2. The worktree was not tampered with (see `workspace tampered` above).
3. Each verify command, in the order listed, must exit with code 0.

The first check that fails ends the attempt. Its result becomes the feedback for the next attempt, and the remaining commands do not run.
The factory commits only after every command passed. When the last attempt fails, the run fails with, for example, `Step 'implement' did not succeed after 3 attempts: build failed with exit code 1.`

- The commands' output streams to the dashboard as `verify` lines. At most 5 000 lines per command are stored, and a line longer than 2 000 characters is cut.
- The last 8 000 characters of a failed command's output go to the next attempt, so the agent sees the compiler or test errors.
- A command that runs longer than `timeoutMinutes` is killed with all its child processes. That counts as a failed attempt.
- A command that cannot be started (for example, the program is not installed) fails the run at once. It is not retried, because the agent cannot fix it.
- `cfactory stop <id>` and Ctrl+C kill a running command and its child processes. The run ends `Stopped`.
- For `dotnet` commands, pass `-nodeReuse:false` and `-p:UseSharedCompilation=false` as in the example. Without them MSBuild and the compiler leave background processes running after the command ends. Those keep the command's output open (the factory then waits up to 10 seconds more per command) and can keep files in the worktree locked, which makes `cfactory clean` fail until they exit.
- Build outputs must be covered by the repository's `.gitignore`, otherwise the factory commits them (`bin/`, `obj/` and similar).
- A build that creates directory links (junctions or symlinks) inside the worktree makes the commit fail as `workspace tampered`.

**Safety.** Verify commands run on this machine, under your account, with your environment. They build and run code the agent has just written: its tests, its build scripts, its project files.
So with `verify` configured, the agent can indirectly run code on this machine. The agent's own tools still cannot run commands, and the worktree tamper checks still apply.
If you want the stricter behaviour of the first increment, where nothing the agent writes is ever executed, leave `verify` empty.

When you are done with a run, remove its worktree. The branch is kept:

```
cfactory clean <run-id>     # Removed worktree of run #<id>. Branch cfactory/run-<id> was kept.
git -C <repo> branch -D cfactory/run-<id>     # when you no longer need the branch
```

Known limits:

- The agent's own tools refuse to write or edit outside the worktree, and refuse to read outside it (checked with claude 2.1.331, see `docs/claude-cli-notes.md`).
  That check did not cover symlinks or junctions, Windows 8.3 short names or UNC paths.
- The repository's own `CLAUDE.md` is not given to the agent.
- A git-lfs filter set up globally for your user still runs, and reads the `.lfsconfig` in the repository.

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

## Manual end-to-end check for a repository run

1. Add this repository to `repos` in `config.json` (name `cfactory`, your clone path, base branch `main`), then restart the factory with `cfactory start`.
2. `cfactory submit --text "Add a line 'hello' to README.md" --repo cfactory` : prints `Queued run #<id>`.
3. Open http://localhost:8080 and watch the tool calls and the commit.
4. `git -C <repo> log cfactory/run-<id> -1` : one commit with `README.md` changed.
5. `cfactory clean <id>` : prints `Removed worktree of run #<id>. Branch cfactory/run-<id> was kept.`
6. `git -C <repo> branch -D cfactory/run-<id>`

## Development

`dotnet build` and `dotnet test` at the repository root. `InstallScriptTests` and `SubmitPbiScriptTests` shell out to `install.ps1` and `submit-pbi.ps1` with temporary directories (the installer tests pass `-SkipPrereqChecks -SkipImage -NoPathUpdate`); the installer tests are slow because they publish the host.
