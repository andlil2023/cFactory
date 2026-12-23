# cFactory

cFactory is a local "software factory". You hand it a PBI, and it runs agents in the background using Claude Code or Pi with OpenAI models.
A dashboard at http://localhost:8088 shows the queue, the active run, finished runs and live agent output.
The factory and worktrees run on your machine; the chosen backend sends prompts to its model provider. Use your Claude Code login or Sign in with ChatGPT in Pi. cFactory does not accept or store API keys.

**Limits.** A submitted PBI is queued, snapshotted (frozen and hashed) and *summarised* by an agent.
If you also name a repository, an agent first investigates the PBI and restates its acceptance criteria (see "Investigation"). A run can end there as "needs clarification", with no code written.
Otherwise an agent implements the PBI in a git worktree and the factory commits the result
(see "Running against a repository"). The result is built and tested when the repository has verify commands, and a second agent reviews it against your rules unless review is turned off for the repository. A big PBI is split into ordered tasks, with one commit each (see "Tasks"). A successful run has an evidence report, and `cfactory pr <run-id>` opens a draft pull request on Azure DevOps or GitHub with it (see "Pull request").
For the roadmap see `docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md`.

## Prerequisites

- Windows 11, a normal user account (the installer needs no admin rights).
- .NET SDK 10.
- Git (`git` on PATH). Needed to run against a repository.
- Podman, with a running podman machine (`podman machine start`). Needed for the dashboard.
- For **Claude Code** (the default): `claude` on PATH, logged in.
- For **Pi**: Node.js 22.19 or later with npm, and a ChatGPT account with access to the selected OpenAI models. The installer provides the pinned Pi worker and CLI. Interactive Pi is optional unless you want to use the Pi submission skill.
- For **Azure DevOps**: Azure CLI with the `azure-devops` extension (`az extension add --name azure-devops`) for work item and PR operations.
  Set your defaults once, with placeholders replaced by your own values:
  `az devops configure --defaults organization=https://dev.azure.com/<your-org> project=<your-project>`
  and sign in with `az login` (or set `AZURE_DEVOPS_EXT_PAT`).
- For **GitHub.com**: GitHub CLI (`gh`) and `gh auth login --hostname github.com`. For HTTPS pushes, use the Git credential helper or run `gh auth setup-git --hostname github.com`; for SSH, use your normal GitHub SSH key. No hosting credentials go in cFactory config.

For the standalone, opt-in xUnit v2 selection executor and its evidence contract, see
[Selected test execution](docs/selected-test-execution.md). It does not change the default task workflow.

## Continuous integration

The **Windows CI** GitHub Actions workflow runs on every pull request targeting `main` and every push to `main`. Independent **.NET solution tests**, **Pi worker offline tests**, and **Offline reliability report tests** jobs run on Windows Server 2022; Pi worker tests also run on Linux. Actions shows which suite failed independently. The report tests use Python 3.11. The workflow uses a read-only GitHub token, does not persist checkout credentials, and needs no provider credentials.

To run the same checks locally, use Windows with the .NET SDK specified in `global.json` (currently 10.0.404) and Node.js 24 with npm. **First [prepare the trusted npm cache](docs/pi-worker-gate.md)** under the account running verification. The .NET suite now runs the candidate worker offline, even in a checkout without `node_modules`. From the repository root:

```powershell
dotnet test CFactory.slnx --nologo -nodeReuse:false -p:UseSharedCompilation=false
cd src/CFactory.Agents/pi-worker
npm ci
npm test
```

These tests make no live model calls and need no provider sign-in, unlike running the factory with Pi below. Installing the SDK and public npm dependencies still requires network access.

Before enabling automatic repair of a failed final command, also run the [plain-text repair release gate](tests/gates/CFactory.PlainTextGate.Tests/README.md). It checks the actual implementation requests and is separate from the shipped-behavior CI suite.

## Install

From the repository root:

```
powershell.exe -ExecutionPolicy Bypass -File install.ps1
```

The script checks the prerequisites (each prints `[ok]` or `[missing]` with a fix hint), then:

1. publishes `cfactory.exe` to `%LOCALAPPDATA%\cFactory\bin` and adds that folder to your user PATH,
2. installs the selected backend's skills; for Pi, it also installs the pinned worker and prints the sign-in command,
3. writes a default `config.json` if there is none,
4. creates the rules folder `rules` in the state folder if it does not exist (empty, see "Rules"),
5. publishes the dashboard on the host and builds the image `cfactory-dashboard:local` with podman,
6. removes any old `cfactory-dashboard` container, so the next `cfactory start` recreates it from the new image.

Open a **new terminal** afterwards so the PATH change takes effect.

Switches: `-CheckOnly` (check prerequisites, change nothing), `-SkipImage` (no dashboard image, no podman needed),
`-NoPathUpdate`, `-Backend claude-code|pi` (defaults to the backend in the existing config or Claude Code),
`-SkillsDir <path>` (default `$HOME\.claude\skills`) and `-PiSkillsDir <path>` (default `$HOME\.pi\agent\skills`, or `PI_CODING_AGENT_DIR\skills` when set).
Claude installs both `factory-submit` and `factory-update-pbi`; Pi installs only `factory-submit`.
The image is built on the host, not inside a container, because the podman machine often has no outbound internet.
The first build pulls `mcr.microsoft.com/dotnet/aspnet:10.0`; the podman machine needs network access once for that.

## Use Pi with OpenAI

For a new install, choose an OpenAI model ID available to your account and replace the placeholder:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\install.ps1 -Backend pi -PiModel '<openai-model-id>'
```

For an existing install, run the same command without `-PiModel`; the installer keeps your existing config and history. Add or merge these settings in `config.json`:

```json
{
  "agentBackend": "pi",
  "pi": {
    "defaultModel": "<openai-model-id>",
    "models": {}
  }
}
```

Use a model ID without the `openai/` prefix. `pi.models` can override `summarise`, `investigate`, `implement`, and `review` individually; an optional `implement-escalation` entry (in `pi.models`, or in `models` for Claude Code) names a stronger model for read-only handoff corrections, repeated verification failures, recurring task-review obligations, or an unresolved panel-repair handoff; an optional `piModel` on a panel reviewer overrides the Pi review model for that reviewer. Existing `models` and reviewer `model` values still apply to Claude only. Set `pi.nodePath` to a full Node executable path if needed.

`pi.heartbeatIntervalSeconds` controls the [live worker activity signal](docs/pi-activity.md). It defaults to 15 seconds and does not change model or command timeouts.

Run the installer’s printed login command in PowerShell (the following uses the installed Pi CLI):

```powershell
$state = if ($env:CFACTORY_HOME) { $env:CFACTORY_HOME } else { Join-Path $env:LOCALAPPDATA 'cFactory' }
& (Join-Path $state 'pi\worker\node_modules\.bin\pi.cmd') --agent-dir (Join-Path $state 'pi\agent') auth login openai
```

Choose **Sign in with ChatGPT**. The dedicated worker profile is separate from your interactive Pi profile. The OAuth file is private; don't copy it into a repository, put it in `config.json`, or share it. The worker does not use `OPENAI_API_KEY`, user settings, skills, or extensions. A readiness check verifies the local credential type and model catalog; account access is checked when the model is called. If the login is revoked or refresh fails, repeat the sign-in command.

**Switch or roll back:** While the current backend is running, finish or stop its unfinished runs, then run `cfactory shutdown`. Set `agentBackend` to `pi` or `claude-code` and run `cfactory start`. If startup refuses the change, restore the previous setting, restart, and resolve the run IDs shown. `cfactory retry` needs the old run's backend; submit a new run to compare backends. No database rollback is needed.

**Smoke test:** After starting Pi, use `cfactory submit --text "Reply with a short greeting"` and inspect the log and backend in the dashboard. Then submit a small PBI to a disposable configured repository with a build or test command. Check that cFactory runs verification and that the run records Pi/OpenAI on its executions. Don't use a production repository for the first test.

### Use a loopback model for one Pi repository

Keep the factory's OpenAI login and global Pi settings. Merge a named provider into `pi.localProviders` and set `repos.<name>.piModels` for the roles to override. Replace the sample OpenAI IDs with IDs available to your account.

```json
{
  "pi": {
    "defaultModel": "gpt-example",
    "localProviders": [
      {
        "name": "local-qwen4",
        "baseUrl": "http://127.0.0.1:8080/v1",
        "model": "qwen4-35b-a3b-gsq-rco-q3_k_xl",
        "contextWindow": 262144,
        "maxTokens": 32768
      }
    ]
  },
  "repos": {
    "demo": {
      "path": "C:\\repos\\demo",
      "baseBranch": "master",
      "piModels": {
        "implement": "local-qwen4/qwen4-35b-a3b-gsq-rco-q3_k_xl",
        "implement-escalation": "gpt-code"
      }
    }
  }
}
```

- A bare ID uses OpenAI. A qualified ID must exactly match a configured local provider and model. Names start with `local-`; use a unique name per model. The endpoint must be `http://127.0.0.1:<port>/v1` and accept OpenAI-compatible streaming chat completions and tools without a secret. Only use a trusted loopback service: it receives the assigned prompts, code and tool results. The local worker has no OpenAI OAuth store and does not import interactive Pi settings.
- Ordinary repository runs can override `investigate`, `implement`, `implement-escalation` and `review`. Unset roles inherit the factory defaults. Explicit panel reviewer models still take precedence. Benchmarks and non-repository summaries keep the factory-wide models. This example still sends investigation, escalation and review to OpenAI. Escalation follows the existing repair rules, not a fallback for an offline server.
- Restart after editing. Startup checks the local model registration, **not** endpoint availability. Check the loaded ID with `Invoke-RestMethod http://127.0.0.1:8080/v1/models` before submitting. Execution history records the provider and qualified model.
- To submit one UTF-8 Markdown PBI from PowerShell 7.3+, use `cfactory submit --repo demo --text (Get-Content -Raw -Encoding utf8 ./pbis/PBI-01-domain-kernel.md)`. Review and integrate each dependency into the configured origin branch before submitting its successor.

## Daily use

```
cfactory start                 # run the factory (keep this terminal open); starts the dashboard container
cfactory start --no-dashboard  # factory only, no container
cfactory submit --text "say hello"
cfactory submit --text "<prompt>" --repo <name>   # implement in a repository, see below
cfactory submit --pbi <id> --snapshot-file <file> --repo <name>
cfactory submit --issue <number> --repo <name>  # GitHub issue, implement
cfactory submit --issue <github-issue-url>       # GitHub issue, summarise
cfactory status                # queued, active and recent runs
cfactory stop <run-id>         # stop a queued, running or paused run
cfactory resume <run-id>       # resume a run paused by a usage limit at once, see "Usage limit"
cfactory clean <run-id>        # remove the worktree of a finished repository run
cfactory retry <run-id> [--note "<text>"]   # queue a failed or stopped repository run again, see "Retry"
cfactory proceed <run-id>      # implement a run that needs clarification anyway, see "Investigation"
cfactory proposal <run-id> --out <file>   # write the restated criteria of a PBI run to a file, see "Investigation"
cfactory rules [--repo <name>] # list the rules and check them, see "Rules"
cfactory shutdown              # stop agents and exit the factory
```

To submit a PBI, in a Claude Code session type `/factory-submit 12345`. To run it against a configured repository, add its name: `/factory-submit 12345 cfactory`. The skill runs its script `submit-pbi.ps1`
(installed next to the skill), which fetches the PBI with `az` (read only), writes a snapshot of its title, type, description and
acceptance criteria exactly as returned, and runs `cfactory submit --pbi 12345 --snapshot-file <file>`.
The PBI text never passes through the model or a hand-built command line.
In interactive Pi, use `/skill:factory-submit 12345 cfactory` (omit the repository to summarise only). You can also run the same script from PowerShell; for example, from a checkout use `powershell.exe -File .\skills\factory-submit\submit-pbi.ps1 -Id 12345` (add `-Repo <name>` for a repository run). Pi does not install an update skill; the existing `skills\factory-update-pbi\update-pbi.ps1` script still works from the checkout. Run it without `-Apply` to preview any write-back first.
`--title` is optional with `--pbi`: without it the run title is taken from the snapshot's first line (`# PBI <id>: <title>`), else `PBI <id>`.
Open http://localhost:8088 to follow the run: Queue, then Active, then Finished.
By default one run is active at a time; the rest wait in the queue.

### Holding queued runs

Open a queued run in the dashboard and click **Hold** to keep it in the queue without letting it start. Held runs are marked **Held** in the queue and **Queued (held)** on the run page. A hold survives factory restarts and does not interrupt an active run or delay other eligible runs.

Click **Unhold** to make the run eligible again under the normal scheduling rules. Use this to wait for a prerequisite to land or to keep queued work from starting before a restart. Holds are manual; the factory does not release them automatically when another run finishes or merges.

### Following a run in the dashboard

The run page keeps its top information card non-collapsible, with source, repository, hosting, branch, commit, links and other available metadata. Its compact progress overview shows the current task's position in the current plan and title, activity, attempt and execution elapsed time when the data is available. Investigation and final review can appear without a task. Queued, paused, blocked and finished runs show their state rather than treating an unfinished execution as active; missing activity is shown as unavailable.

Compact badges show implementation, verification and review status for only the current task's latest attempt. During final review they are replaced by the current round's reviewer badges, updated independently; earlier attempts remain in the detail sections. **Findings / fail**, **Error** and **Passed by decision** are distinct from **Passed**; an execution completing without a review verdict is **Not judged**, not a pass. Finding text stays in the detail sections, not the top card.

When factory system output identifies a verification command, the activity reads, for example, **cFactory — Verifying: host-tests**. **Verification elapsed** uses the available command start and result boundaries (or the current time while that command is active). **Execution elapsed** and **Attempt execution elapsed** cover the whole execution, including checks: they are not coding time. Verification is part of that lifetime, and review executions may overlap it, so these durations should not be added together. Older, missing or truncated output can leave verification timing **unavailable**; agent text merely mentioning a check does not establish factory verification activity.

Secondary sections start collapsed: PBI snapshot, Tasks, Attempts, Executions, Scorecard (including tokens and cost), Specification, Evidence, Reviews, Review panel, Changed files, Unblocks and Agent output, wherever present. Use the named heading controls to expand or collapse them; counts appear where available. With a keyboard, Tab to a control and press Enter or Space. Sections you open stay open across live updates for the same run; navigating to another run resets them. Some details also have their own disclosure controls inside a section.

**Attempts** lists feedback entries only and is absent when there is no feedback; its count is the number of distinct task and attempt pairs in that feedback. Review-rejected feedback links to the matching task and attempt in **Reviews** when available, opening that section if necessary. If no review matches, its original Details remain available; other feedback reasons also retain their Details. Expand **Reviews** for review outcomes, summaries, criteria and findings, including advisory findings and reviews without feedback. Blocking task-review findings show the checklist IDs cited in later reviews and implementer feedback; supplied severity, rule, location, criterion, problem, fix and repair origin remain available. **Review panel** retains reviewer details and earlier rounds rather than assigning final-panel findings to a task. When a run is in **Review failed**, expand **Review panel** to select blocking items, enter a note, send findings back or accept anyway, subject to the existing round limits and action enablement. Collapsing and reopening the panel preserves an unsent selection and note. Expand **Specification** for its criteria, gaps and available proceed/proposal instructions. Collapsing a section does not change the workflow or submit an action.

### Comparing task review outcomes

For a lightweight future before/after comparison of planned evidence, select comparable completed repository runs on each side of deployment: similar task mix and complexity, backend and models, review and verification settings, and a three-attempt budget (`maxAttempts: 3`). Record the cohort dates, selection rules, configuration and run IDs. Do not mix in-progress runs with completed outcomes; report excluded runs and differences in mix or settings. This is an observational comparison, not proof that the change caused a difference.

Use the dashboard's Tasks, Attempts, Executions and Reviews sections, or the corresponding records in `factory.db`, to make one row per **run ID and task number**. Keep replacement tasks and tasks in proceed/retry runs under their own run/task keys; do not combine their attempts with the original task. Record each attempt number, task review verdict and feedback, verification outcomes and execution errors. Use task-linked reviews only: exclude final and panel reviews and verdicts, including panel repair decisions. A missing verdict is not an approval or a rejection.

For each cohort report the counts and rates for:

- **First-attempt review rejection:** tasks with a rejected task-review verdict on attempt 1 / tasks with any task-review verdict on attempt 1. Count each task once. For example, a build failure on attempt 1 followed by a rejected review on attempt 2 is not an attempt-one review rejection; without an attempt-one verdict it is outside this denominator. Report started tasks without an attempt-one verdict separately.
- **Three-attempt exhaustion:** started tasks with the three-attempt budget that exhausted it without success / started tasks with that budget. Count a task once, not once per failed attempt. Identify exhaustion from the original task's implementation attempt executions and feedback: attempts 1, 2 and 3 reached the retryable check-rejection path without success and the budget ended. Do not infer it from the current task state or the number of execution rows. Three such rejected attempts still count if an explicit retry later marks the original task Replaced; the replacement has its own row. Reaching attempt 3 and then aborting on a provider error does not establish exhaustion. Do not call a stopped, blocked, superseded or otherwise unfinished task exhausted merely because it did not succeed; report these outcomes separately unless the records establish earlier exhaustion. Verification repair passes within an attempt are not additional task attempts.

Separately tally causes across **all started tasks**, not only exhausted ones, using each task's attempts, feedback and executions: task-review rejection, build/verification failure and provider error. Report counts and rates over started tasks, as well as a cause breakdown for exhausted tasks. Count all recorded causes for each task, whether they occur in different attempts or within the same attempt, including verification-repair passes. Show mixed causes when more than one occurs, and an unknown/indeterminate category when records do not establish the cause. State whether cause counts overlap or use exclusive mixed categories; do not attribute mixed or unknown cases to review disagreement. For example, a build failure on attempt 1 followed by a provider error on attempt 2 appears under both causes (or in an explicit mixed category), but is neither an attempt-one review rejection nor an exhaustion. Likewise, a build failure followed by a verification-repair provider error within attempt 1 contributes to both cause counts (or the explicit mixed category); the repair is not another attempt and does not imply exhaustion.

Show numerators and denominators alongside percentages, including zero denominators as unavailable, and retain the underlying run/task tally so the comparison can be repeated. The deterministic evidence fixture proves transport to the roles, not a lower rejection or exhaustion rate; only later comparable runs can supply observations for this comparison.

### Reproducing run reliability

For an offline cohort report separating final outcomes, operator retries, terminal failure causes, recovered incidents, repeated task blockers, verification minutes and failed-run cost, see [Run reliability report](docs/run-reliability.md). The standalone Python 3.11+ script reads a SQLite snapshot; it does not run agents or change factory metrics. Optional revision-matched observations support full-suite-only and CI-only comparisons; missing evidence stays unknown.

```powershell
python scripts/run_reliability.py "$env:LOCALAPPDATA/cFactory/factory.db" --snapshot artifacts/cohort.db
python scripts/run_reliability.py artifacts/cohort.db --runs '[59,60,61]' > artifacts/reliability.json
python -m unittest discover -s scripts/tests -p 'test_*.py'
```

Use a new snapshot destination and explicit IDs for your actual cohort. Preserve that snapshot, the ID list, optional observation file and script revision to reproduce the report. JSON run rates carry numerators, observed denominators and unknown counts; raw event totals, observed minutes and known USD are not run rates.

## Where things live

State is in `%LOCALAPPDATA%\cFactory\`:

| Path | Content |
|---|---|
| `factory.db` | run history (SQLite) |
| `config.json` | settings, below |
| `bin\` | `cfactory.exe` and its files |
| `work\` | scratch folders for runs |
| `rules\` | rule files, see "Rules" |

Set the environment variable `CFACTORY_HOME` to use another folder instead (for both `install.ps1` and `cfactory`).

### Config keys (`config.json`)

Existing installations keep their configuration. To change the dashboard port, set `dashboardPort` to `8088` in `config.json`, stop the factory, remove the old port mapping with `podman rm -f cfactory-dashboard`, and start the factory again. The dashboard container is recreated with the configured host port.

| Key | Default | Meaning |
|---|---|---|
| `apiPort` | `5080` | Factory API port on 127.0.0.1 |
| `dashboardPort` | `8088` | Dashboard port on 127.0.0.1 |
| `maxActiveRuns` | `1` | Runs at the same time |
| `agentBackend` | `"claude-code"` | Factory-wide selection: `"claude-code"` or `"pi"` |
| `hostingProvider` | `"azure-devops"` | Default hosting provider: `"azure-devops"` or `"github"`. A repository can override it. |
| `pi` | `null` | Pi settings: `defaultModel` (required for Pi), per-role `models`, optional `nodePath` (default `node`) |
| `claudePath` | `"claude"` | The `claude` executable |
| `models` | `{ "summarise": "haiku", "implement": "sonnet", "review": "sonnet", "investigate": "sonnet" }` | Claude Code model per role |
| `repos` | `{}` | Repositories a run can target, below |
| `maxAttempts` | `3` | Attempts per agent step, at least 1. For the implement step they are counted per task |
| `maxVerifyRepairs` | `3` | File-editing repair passes for failed verification within each implementation attempt; 0 disables them |
| `maxTasks` | `8` | The most tasks a plan may hold, at least 1. See "Tasks" |
| `maxNewTasksPerReplan` | `3` | Maximum new tasks in one replacement proposal; does not limit the initial plan. `0` allows no new tasks |
| `maxReplacedTasksPerRun` | `10` | Maximum task rows that can become `Replaced` across the whole run, including operator retries |
| `maxReplans` | `1` | How many times one run may be re-planned, at least 0. `0` turns re-planning off |
| `maxReviewRounds` | `3` | Maximum final review-panel rounds, at least 1; includes manual and automatic send-backs |
| `autoFinalVerificationRetry` | `true` | Repeat the full enrolled suite once per run and candidate after an identified test failure, before considering repair. |
| `autoFinalSuiteRepair` | `true` | Allow one automatic repair per run for an eligible failed final command in a test-impact pilot. Set to `false` for manual retry only. See [final-command repair](docs/final-trx-pilot.md). |
| `autoFinalReviewRepair` | `false` | Factory-wide opt-in to one automatic final-panel repair per run. See "Automatic final-review repair" |
| `usageLimitWaitMinutes` | `30` | How long a run stays paused after a usage limit when the backend gives no reset time, at least 1. See "Usage limit" |
| `worktreeRoot` | `null` | Where worktrees are created, below |
| `rulesPath` | `null` | The rules folder. `null` means `rules` in the state folder. Must be an absolute path |
| `prSyncMinutes` | `60` | Minutes between scheduled pull request syncs, at least 0. `0` turns it off. See "Pull request outcome" |
| `benchPath` | `null` | The benchmark cases folder. `null` means `bench` in the state folder. Must be an absolute path. See "Benchmark" |

Both ports listen on loopback only. Restart the factory after changing the file.
The dashboard container is created with the port it was first started with: after changing `dashboardPort`, run `podman rm -f cfactory-dashboard` so the next `cfactory start` recreates it.

## Interactive repository configuration

From this checkout, run the PowerShell 5.1+ wizard in an interactive terminal:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Configure-Factory.ps1
```

It adds or edits a named repository, suggests hosting and base branch from Git, and prompts for investigation, review, self-verification, build/test presets or custom commands, panel members and external dependencies. Existing values are the defaults; declining an optional section preserves its settings. Custom verification arguments use a JSON array, not a shell command line. Presets are only configuration: inspect them for your project; they do not install dependencies or run commands.

An optional, clearly labelled **factory-wide** section selects Claude Code or Pi and models for summarise, investigate, implement and review. Claude offers its standard aliases; Pi reads the installed worker's local OpenAI catalog and includes configured IDs. Custom IDs are accepted, but model/account availability is not verified. Existing per-reviewer model overrides remain in effect.

The wizard respects `CFACTORY_HOME`, or uses `%LOCALAPPDATA%\cFactory\config.json`. Use `-ConfigPath <path>` for a different configuration. It previews the changes, asks before saving, preserves unrelated settings, rejects edits made concurrently during the prompts, and creates a timestamped backup before replacing an existing file. The preview may contain private configuration: do not share it.

Nothing is installed, authenticated or restarted. Restart the factory when safe after saving; existing runs keep their original backend and hosting. Backend changes still require finishing or stopping unfinished runs on their original backend.

The optional `skills/factory-configure` skill explains how to launch the wizard. It is not installed automatically: copy it into your Pi or Claude skills directory and provide the cFactory checkout path when requested.

Run its dependency-free smoke tests with:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\tests\Configure-Factory.Tests.ps1
```

## Configure GitHub or Azure DevOps

Hosting is independent of the agent backend. Existing configs default to Azure DevOps. For a mixed installation, merge settings like these into `config.json`:

```json
{
  "hostingProvider": "azure-devops",
  "repos": {
    "internal": { "path": "C:\\repos\\internal", "baseBranch": "main" },
    "widgets": {
      "path": "C:\\repos\\widgets",
      "baseBranch": "main",
      "hostingProvider": "github",
      "githubRepository": "acme/widgets"
    }
  }
}
```

Use a local Git clone. For a GitHub repository, `githubRepository` is the actual `owner/repository` on **github.com**, not its local alias. HTTPS and standard GitHub SSH remotes are supported. If most repositories use GitHub, set the top-level `hostingProvider` to `"github"` instead and set `"hostingProvider": "azure-devops"` on any Azure exceptions. Restart after editing config.

```
cfactory submit --issue 42 --repo widgets
cfactory submit --issue https://github.com/acme/widgets/issues/42 --repo widgets
cfactory submit --issue https://github.com/acme/widgets/issues/42
```

A number requires `--repo`. A URL alone summarises the issue without changing any repository. With `--repo`, its GitHub destination must match the issue URL before the factory reads the issue. The factory saves the title and Markdown body as a snapshot; it does not change the issue. For the submission skill, use `/skill:factory-submit --issue 42 widgets` in Pi or `/factory-submit --issue 42 widgets` in Claude Code. GitHub Enterprise Server, Projects, and issue write-back are not supported.

## Running against a repository

Add the repositories the factory may work on to `config.json`, each with the path of your local clone and the branch new work is cut from:

```json
{
  "repos": {
    "cfactory": { "path": "C:\\Users\\me\\source\\repos\\cFactory", "baseBranch": "main", "maxAcceptanceCriteria": 6 }
  },
  "maxAttempts": 3,
  "maxTasks": 8,
  "maxReplans": 1,
  "usageLimitWaitMinutes": 30,
  "worktreeRoot": null,
  "models": { "summarise": "haiku", "implement": "sonnet", "review": "sonnet", "investigate": "sonnet" }
}
```

- `repos`: name, local clone path and base branch. Empty by default. Each repository can also set `verify` (below), `review` (`true` by default, see "Review") and `investigate` (`true` by default, see "Investigation").
- `selfVerify` (per repository, `true` by default): whether the implement agent may run the repository's verify commands itself. Pi uses only explicitly named `piQuickChecks`; these do not replace verify commands. See "Self-verify" below.
- `repos.<name>.maxAcceptanceCriteria`: the maximum acceptance criteria for a new investigation in that repository (default 6, effective minimum 1). The cap counts `test`, `review` and `manual` criteria together; it is separate from the factory-wide task limit.
- `maxTasks`: the most tasks a plan may hold (default 8, at least 1). A plan with more tasks is not accepted, the log says why (`investigation: task plan not valid: ...`), and the investigation runs once more.
- `maxReplans`: how many times one run may be re-planned after a failed task (default 1, at least 0). `0` turns re-planning off. See "Tasks".
- `maxAttempts`: how many times the implement step may run for one task (default 3, at least 1). Attempts are counted again for every task. Another attempt follows when a verify command (below) failed or the review rejected the change. Ordinarily an attempt that changed no file is not repeated: it stops with `The agent finished without changing any file.` unless the separate already-satisfied evidence gate succeeds. A later attempt that leaves the rejected worktree exactly unchanged stops with `The agent finished without changing any file since the previous attempt.` For a clean ordinary Pi implementation task, if all errors were missing paths during discovery, the factory can use **one remaining ordinary attempt** to locate the target and edit it. A denied write or an unclassified error does not get this retry. These distinctions require an updated host and Pi worker; older workers' error text is not reinterpreted. A terminal provider interruption is handled separately. Neither an explanation nor matching prose proves success.

  A clean ordinary task can propose an already-satisfied outcome with criterion-mapped file, line, observation and verification evidence. This path is deliberately limited to a previously committed, clean candidate, a specification with owned non-manual criteria, no earlier feedback for that task and no unresolved ordinary review anywhere in the run, ordinary review enabled, a nonempty full configured verify suite and a workspace provider that can validate the candidate. It is not enabled for the test-impact pilot, fix tasks, or missing/legacy evidence without a concrete proposal. For a first task it uses the validated base commit as the candidate without creating a commit. The factory checks the cited paths and lines, requires each test criterion to cite a real verification file and line and a passing configured command, runs the configured checks, asks a separate read-only reviewer to inspect the actual repository and independently cite evidence, then still runs ordinary task review. A command exit does not by itself establish that a specific test executed; the reviewer must assess that obligation using available evidence and reject uncertainty. The candidate is checked again before an atomic no-commit completion. Failed, malformed or unavailable evidence, tool errors, open blockers and unsafe workspaces cannot complete the task. This is independent model review, not a mathematical proof of semantic correctness; the reviewer and configured checks must actually cover the requirements.

  For a pending task whose every criterion's verification plan names an earlier completed task as owner, the factory makes one read-only overlap probe before dispatching an implementer. An inconclusive probe falls back to normal implementation; a claim only succeeds through the same independent verification and review. A recorded no-change outcome, its candidate and both sets of evidence are stored atomically in the task's existing explanation column using a versioned factory marker, and exposed as `Already satisfied (verified)` with no commit. No schema migration is required. Only completed ordinary tasks with no task commit are interpreted as these records; existing task explanations and fix-task disputes retain their old meaning. On restart an unfinished check is repeated; legacy specifications without plans do not qualify for the overlap probe. The final gate and final panel remain unchanged.
- `rulesPath`: the rules folder, see "Rules". `cfactory start` refuses to start when the rules folder and the worktree root contain each other (the same folder, or one inside the other).
- `worktreeRoot`: where worktrees are created. `null` means `%LOCALAPPDATA%\cFactory\worktrees`. A short path such as `C:\cf` helps against Windows path limits.
  A plain local folder is recommended. In a OneDrive-style synced folder the run may fail with `workspace tampered`, because such folders can contain placeholder directories that look like directory links.
- Restart the factory after changing the file. `cfactory start` warns about a repository whose path does not exist.

Submit against a repository with `--repo`:

```
cfactory submit --text "Add a line 'hello' to README.md" --repo cfactory
cfactory submit --pbi 12345 --snapshot-file <file> --repo cfactory
```

Or `/factory-submit 12345 cfactory` in Claude Code or `/skill:factory-submit 12345 cfactory` in Pi. An unknown name is refused and the configured names are listed.
Without `--repo` a run only summarises, as before. `cfactory status` shows `[<repo>]` after the run id.

A repository run has these steps: `load-rules`, `prepare-workspace`, `investigate`, and then `implement` and `commit` once for each task (see "Tasks").
A run with one task has one `implement` and one `commit`, as before.

The `investigate` step is left out when the repository has `"investigate": false`, and on a run started with `cfactory proceed` (see "Investigation").
`load-rules` reads the rules folder first (see "Rules"), so a rule file that cannot be used fails the run before any worktree exists.

- The worktree is `<worktreeRoot>\run-<id>` and the branch is `cfactory/run-<id>`.
- For a local Git experiment, set `repos.<name>.localOnly` to `true`. New runs use the exact committed `refs/heads/<baseBranch>` in the configured checkout, even without an origin. Dirty edits are excluded. Review and merge successful run branches into that local branch before dependent submissions. The factory refuses `cfactory pr` for these repositories. This controls Git workspace preparation and PR publication, not model endpoints, package restores or custom verification commands.
- By default, for a new branch-based run, workspace preparation fetches the configured `baseBranch` from the target clone's `origin` and starts the worktree at the exact commit returned by that fetch. The factory logs and saves the full base SHA. You do not need to pull the target clone first: its checked-out branch, index, and working files are left unchanged.
- If `origin` is missing, the branch does not exist on `origin`, or the fetch fails (for example, because the remote is unreachable or authentication fails), preparation stops before creating a run branch or worktree or starting implementation. It reports `origin` and the branch to check without exposing credentials. It does not fall back to a stale local ref.
- Resuming with a retained worktree does not fetch or move the run. The workspace keeps its recorded base even if `origin` has advanced or is unreachable. A benchmark or replay explicitly pinned to a commit uses that local commit instead of fetching the latest branch tip.
- The base is current as of the preparation fetch, not necessarily when you open a pull request. The factory does not automatically rebase or resolve conflicts if the base branch advances. It pushes and opens a pull request only when you run `cfactory pr` (see "Pull request").
- By default Claude Code's implement agent may run the offered verify commands with Bash (see "Self-verify"). Pi has worktree file tools and, when explicitly configured, named factory checks; it never gets a shell.
  It is given the coding rules that apply to the repository (see "Rules").
- The factory makes one commit per task on the branch, with your git identity. A run with one task has one commit. The run page on the dashboard shows the repository, attempts and changed files.
- The result is built and tested only when the repository has `verify` commands (below). Without them it is **not built or tested**. A review agent still reads it (see "Review"), but read it yourself too.
- Commit hooks do not run on the factory's commit, and no hook of the repository ever runs on the factory's git commands.
- A run fails with `workspace tampered: ...` if the worktree's `.git` file was changed, a nested git repository appeared, or the worktree contains a directory link (junction or symlink).
  So a repository that legitimately contains directory symlinks cannot be committed by the factory.
- An agent error that is not a temporary usage limit fails the run. It is not retried automatically.
- With **Pi**, a single OpenAI request that fails for a passing reason (overload, a 5xx answer, a dropped connection, a short rate limit) is run again inside the step: up to 3 times, after 2, 4 and 8 seconds. The run log shows `OpenAI request failed, retry <n> of 3 in <s> s: <reason>`. When the request still fails, or the reason is one a retry cannot cure, the step fails as before and the log shows `OpenAI request failed: <reason>`. The reason is one line of at most 300 characters; credentials, e-mail addresses and local paths are removed from it.
- A usage limit pauses the run instead of failing it, see "Usage limit".

### Self-verify

For Pi, `selfVerify` permits an optional `factory_check` tool **only** when the repository has named `piQuickChecks`. Pi never gets a shell. Example repository settings:

```json
"piQuickCheckMaxCalls": 2,
"piQuickChecks": {
  "host-build": { "project": "tests/CFactory.Host.Tests/CFactory.Host.Tests.csproj", "operation": "build" },
  "pr-sync": { "project": "tests/CFactory.Host.Tests/CFactory.Host.Tests.csproj", "operation": "test", "filter": "FullyQualifiedName~PrSync" }
}
```

To enable an edit-scoped check, add a named entry such as:

```json
"changed-core": { "project": "tests/CFactory.Core.Tests/CFactory.Core.Tests.csproj", "operation": "changed-tests" }
```

A `changed-tests` check takes no filter and needs `testImpact` configured; without it the check is reported as "not run". It builds the configured project, selects from the current diff with the same selector as task test selection, and runs only the Direct tier (tests that reference a changed member), limited to that project's test assembly. If no test reaches the change, or no built test assembly matches `testImpact.testAssemblies`, it returns a bounded reason and runs **no tests**, never the full suite. These checks do not replace authoritative verification.

The first ordinary Pi implement prompt also lists the current task's assigned `check: test` criteria and asks for tests exercising each stated behavior. Review/manual criteria, other tasks' criteria and repair dispatches do not receive that list.

**Pi test-file protection.** The workspace tools recognize common test paths (`tests/`, `*.Tests/`, `__tests__/`, `spec/`) and names such as `OrderTests.cs`, `worker.test.mjs` and `test_order.py`. For nonempty existing test files use `workspace_edit` with exact surrounding text, not a blind `workspace_write`. An exact session revert is allowed. Edits cannot leave a populated test file blank, or reduce a baseline of at least 128 non-whitespace characters below half its size within one session. At most 128 test paths are tracked for targeted edits per session. This guard runs before opening for write; it is not a coverage proof, a backup or a restriction on other backends.

The implementer selects a configured name, not a project or command. For a test check, an optional `filter` replaces the configured filter for that call only. Use `FullyQualifiedName~Name` or `FullyQualifiedName=Name` (case-sensitive, up to 256 characters total); `Name` must contain one or more ASCII letters, digits, dots or underscores. If omitted, the configured filter is used unchanged. Build checks do not accept a filter. The factory verifies the worktree, runs `dotnet` directly and returns bounded diagnostics. Each launch has a 90-second timeout. Set `piQuickCheckMaxCalls` to a positive integer to cap launches per implementation attempt (default 10; set to 2 for the previous limit). Invalid requests do not spend a slot, and each new attempt starts with a fresh budget. The execution log records only the status of each invocation. These checks execute repository build/test code under the factory account, just like verification: enable only on trusted repositories. Omit the mapping (default) or set `selfVerify` false to disable. The full configured verification still runs independently after handoff.

For Claude Code:

### Independent final-candidate verification (opt-in)

Set `"finalVerification": true` on a repository to enroll newly submitted, proceeded and benchmark-created runs with a nonempty `verify` suite. The default is false; empty suites and non-repository runs are not enrolled. **By default, full per-task checks remain unchanged.** This adds a full pass and additional cost. For opt-in task test selection through `testImpact`, its configuration, budget and miss tracking, see [Diff-based task test selection](docs/diff-based-test-selection.md). Selection replaces only the explicitly configured task test commands and never the full final suite.

Enrollment atomically persists the original ordered commands, argument boundaries, timeouts and unexpanded environment templates with the run. Removing the option or changing `verify` later does not remove that run's obligation. After successful task-loop exhaustion, the factory runs those original requests in a distinct taskless `final-verification` execution, bound to the recorded clean candidate commit. Failed or blocked tasks cannot start it. Candidate validation requires the registered Git workspace, matching branch/HEAD, and a clean index and worktree; unsupported or uncertain identity fails closed.

For configured-only runs with explicit task execution obligations, the factory appends private TRX logging arguments to compatible final `dotnet test` commands and checks the required cases and fixtures on the final candidate. The [Pi acceptance lookup](docs/reviewer-test-result-lookup.md) distinguishes these results from historical configured and impact-selected task observations. Missing factory proof cannot be supplied by a writer.

Success, panel dispatch (including an empty panel), and manual acceptance require a completed passing invocation for that exact clean candidate. Task verification, self-checks, panel approval and manual acceptance cannot replace it. A committed panel repair or developer send-back requires a fresh full pass; an unchanged candidate may reuse its existing pass. Panel patches and paths come from fixed base/candidate commits, not live edits. Reviewer evidence contains candidate/invocation identity, ordered commands and outcomes, not environment dictionaries, expansion metadata or command output.

**Retry before repair.** By default, when a nonzero exit identifies a failed test in the failed command's console output or supported TRX report, cFactory rechecks the clean candidate and repeats the entire enrolled suite from command one. This applies with or without test impact. A build error without an identified test, missing exit code, timeout, cancellation, or changed workspace does not qualify. Set the top-level `"autoFinalVerificationRetry": false` to disable this independently of repair.

The retry is reserved in SQLite before launch, once per run and commit. Interrupting it does not restore the allowance. A new commit has a new allowance. Both executions remain in run history. The dashboard and PR evidence flag **suspected flaky tests** when failures disappear on the unchanged candidate; this is not proof of an individual passing test. A retry that fails before reaching the original command does not produce that warning. Only the latest failure is used for repair, and a passing retry still needs the ordinary review and acceptance gates.

For test-impact pilots only, an eligible nonzero exit can start [one automatic repair](docs/final-trx-pilot.md) by default. To keep manual-only handling after upgrading, set `"autoFinalSuiteRepair": false` in the top-level `config.json` before starting the new host.

A failed, timed-out or interrupted invocation never counts as a pass. Stop/restart retains its history. `cfactory retry <id>` after an interruption runs the original enrolled suite from its first command on the same recorded candidate, without repeating completed task implementation or commits. A dirty or moved candidate is refused rather than silently enrolled as a different revision. Correct the workspace before retrying; manual acceptance cannot waive this gate.

Independent invocation records are separate from accepted per-task verification rows. Earlier task commits, changed-file lists, reviews and invocation outcomes remain historical evidence. Schema upgrades preserve legacy records without inventing enrollment or passes. Hosted CI workflows remain unchanged. Dashboard-only targeting is follow-up #49; matched real pilot/baseline measurements are #50, and no operational savings are claimed by these tests.

With `selfVerify` on (the default), the implement agent may run the repository's verify commands itself with the Bash tool, and may add arguments to them. A command must start with a listed command line exactly (a prefix match), so extra arguments go after the listed line: `dotnet test --nologo ... tests/My.Tests --filter "<expression>"`, not between its parts. The prompt lists the commands and tells the agent so, and tells it to rewrite a denied command rather than stop testing. The agent tests narrowly while working (one test project or a filter), then runs every full listed command, fixes failures and reruns all commands until they pass after its final edit. Every other command is denied: no `git`, no network, no write outside the worktree. The factory's own settings (`--safe-mode`) still keep your hooks, plugins and MCP servers out of the agent.

A verify command is offered when it has no `env` and neither its `command` nor any `args` entry contains a space, a quote (`"` or `'`) or one of `` ` $ ; & | < > ( ) ``. A command that is not offered is logged as `self-verify: <name> not offered: <reason>` (`has env` or `unsafe characters`) at the start of each implement execution. It is still run by the factory after the attempt.

The factory runs every verify command after implementation, offered or not. If a command fails or times out, it sends the diagnostics to an `implement-repair` file-editing pass and reruns all checks from the beginning. This applies to both Pi and Claude Code, including repositories with `selfVerify` off. Review and commit are reached only after all configured verification commands pass. Repair passes stay within the current attempt and use the implement model, rules and task scope. `maxVerifyRepairs` defaults to 3 per attempt; after that, the normal outer attempt limit applies. Missing executables and agent errors remain blockers, not successful implementations. Repositories need configured verify commands for this gate.

To turn it off, set `"selfVerify": false` on the repository in `config.json`; the agent then has file tools only.

Trust note: the build and the tests run code from the worktree (MSBuild targets, test code). The factory already runs the same commands on the same code after every attempt, on the same machine and as the same user, so self-verify does not move the trust boundary. The configured arguments are fixed by the allow-list: the agent can add arguments but cannot drop them.

### Usage limit

The factory uses one backend and one account at a time, so a temporary usage limit pauses queue processing for every run. When an agent step is stopped by the limit:

- The execution ends `limited`, and the interrupted outer attempt is not counted against `maxAttempts`. A dispatched verification repair still consumes its slot; a handoff-correction reservation is not refunded.
- The run becomes `Paused` with a resume time: the reset time reported by the backend plus 1 minute, or, when it gives none, now plus `usageLimitWaitMinutes`. The log says `usage limit: paused until <local time>`.
- While a run is `Paused` the factory starts no agent for any run. Queued runs stay queued.
- At the resume time the run goes back to `Running` on the same task and worktree, with the commits made so far. If a repair or task review paused after an edit, the factory rechecks the workspace instead of repeating that completed edit. A new usage limit can pause the run again. See [task completion and recovery](docs/task-completion-gate.md).
- `cfactory resume <run-id>` resumes a paused run at once. `cfactory stop <run-id>` ends a paused run `Stopped`.
- A factory restart keeps a paused run `Paused` with its resume time. After `cfactory start` it resumes at that time, or at once if the time has passed.
- `cfactory status` and the dashboard show `Paused until <time>` for the run.

The run page's **Task completion** section shows assigned criteria, remaining proof, open findings and candidate-bound command and test observations. Check the execution ID and evidence state: a green test is not a reviewed criterion. See [how to inspect evidence](docs/task-completion-gate.md#inspecting-a-run).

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
      ],
      "testImpact": {
        "replaces": ["test"],
        "testAssemblies": ["tests/*/bin/Debug/net10.0/*.Tests.dll"],
        "budgetSeconds": 120
      }
    }
  }
}
```

- `name`: letters, digits, `.`, `_` and `-`, starting with a letter or digit, unique within the repository. It appears in the output and in the feedback.
- `command`: a program name found on PATH, or a full path. A relative path with a folder is taken relative to the worktree. There is no shell: write `dotnet`, not `dotnet build && dotnet test`. A `.cmd` or `.bat` file is run through `cmd.exe`.
- `args`: the arguments, one per entry. Optional.
- `timeoutMinutes`: at least 1, default 30.
- `env`: environment variables for this command, as an object from name to value. Optional. A value may use `%NAME%`, which is replaced by the factory's own variable of that name (an unknown one stays as written). A name must not be empty or contain `=`. The variables are set only on the started process and its children, never on the factory or on another command. The `command` itself is still found on the factory's PATH, not on a PATH set in `env`. Example, for a build that needs `vswhere.exe`:

  ```json
  { "name": "build", "command": "msbuild.exe", "args": ["App.sln"],
    "env": { "PATH": "%PATH%;C:\\Program Files (x86)\\Microsoft Visual Studio\\Installer" } }
  ```
- A repository without `verify` behaves as before.
- `testImpact` is optional. It replaces the named `verify` test commands with the tests that reach the task's changes (build first, then select from the built assemblies); every other `verify` command still runs. Without it, every command runs in full, as before. See [Diff-based task test selection](docs/diff-based-test-selection.md).

After each attempt the factory checks, in this order:

1. The agent changed at least one file.
2. The worktree was not tampered with (see `workspace tampered` above).
3. Each verify command, in the order listed, must exit with code 0.
4. The review agent finds nothing that must be fixed (see "Review"). It runs only when the repository has `review` on, and only after checks 1 to 3 passed.

A failed verify command stops that verification pass and enters the repair loop described above. Other rejected checks, or verification that still fails after the repair limit, end the attempt. `maxAttempts` counts every rejected attempt of the task, whichever check rejected it. Its result becomes the feedback for the next attempt.
The factory commits only after every check passed. When the last attempt fails, the run fails with, for example, `Step 'implement' did not succeed after 3 attempts: build failed with exit code 1.`

- The commands' output streams to the dashboard as `verify` lines. At most 5 000 lines per command are stored, and a line longer than 2 000 characters is cut.
- A failed .NET build or test gives the next attempt the build errors and failing tests: each error once, failing tests with their messages and worktree stack frames, and the summary lines, limited to 8 000 characters with left-out items counted. Other commands, and timeouts, give the last 8 000 characters of the output.
- A command that runs longer than `timeoutMinutes` is killed with all its child processes. That triggers verification repair, or a failed attempt when repairs are exhausted.
- A command that cannot be started (for example, the program is not installed) fails the run at once. It is not retried, because the agent cannot fix it.
- `cfactory stop <id>` and Ctrl+C kill a running command and its child processes. The run ends `Stopped`.
- For `dotnet` commands, pass `-nodeReuse:false` and `-p:UseSharedCompilation=false` as in the example. Without them MSBuild and the compiler leave background processes running after the command ends. Those keep the command's output open (the factory then waits up to 10 seconds more per command) and can keep files in the worktree locked, which makes `cfactory clean` fail until they exit.
- Build outputs must be covered by the repository's `.gitignore`, otherwise the factory commits them (`bin/`, `obj/` and similar).
- A build that creates directory links (junctions or symlinks) inside the worktree makes the commit fail as `workspace tampered`.

**Safety.** Verify commands run on this machine, under your account, with your environment. They build and run code the agent has just written: its tests, its build scripts, its project files.
So with `verify` configured, the agent can indirectly run code on this machine. The agent's own tools can run only the offered verify commands (see "Self-verify"), and the worktree tamper checks still apply.
If you want the stricter behaviour of the first increment, where nothing the agent writes is ever executed, leave `verify` empty.

When you are done with a run, remove its worktree. The branch is kept:

```
cfactory clean <run-id>     # Removed worktree of run #<id>. Branch cfactory/run-<id> was kept.
git -C <repo> branch -D cfactory/run-<id>     # when you no longer need the branch
```

Known limits:

- The agent's own tools refuse to write or edit outside the worktree, and refuse to read outside it (for Claude Code, see `docs/claude-cli-notes.md`; Pi checks paths in its worktree tools).
  That check did not cover symlinks or junctions, Windows 8.3 short names or UNC paths.
- The repository's own `CLAUDE.md` is not given to the agent.
- A git-lfs filter set up globally for your user still runs, and reads the `.lfsconfig` in the repository.

## Rules

Rules are Markdown files that tell the agents how your team writes code. The implement agent is given the coding rules.
The review agent judges each attempt against them.

The rules folder is `rules` in the state folder (`%LOCALAPPDATA%\cFactory\rules`). `install.ps1` creates it on every install if it is missing.
Set `rulesPath` in `config.json` to use another folder, for example a folder in a shared repository. Restart the host after changing that setting; edits to Markdown in the configured folder do not require a restart.

At the first successful `load-rules` step of a repository run, the factory saves the validated rule definitions and their content revision before dispatching agents. If there is no snapshot yet, a missing explicit `rulesPath` fails the step; a missing default folder captures an empty rule set. Once saved, the capture is reused on resume and retry, including after a restart or an interruption immediately after the save. Edits and deletions only affect runs that have not captured rules yet. The capture pins policy inputs only: it does not freeze other inputs or guarantee identical agent output.

The aggregate policy revision identifies the entire capture. An individual rule's content revision is the uppercase hexadecimal SHA-256 of the UTF-8 bytes of a canonical snapshot containing only that effective definition. It covers the effective ID, kind, severity, repository and path filters, explicit role targets (or their legacy absence), and body. It uses snapshot format v1 when the rule has no explicit role targets and v2 otherwise, regardless of the enclosing snapshot's version. Run and execution IDs, timestamps, and absolute source locations are not inputs.

A definition occurrence is identified by the aggregate revision and its zero-based position in the canonical inventory. The rule ID and content revision describe the definition, but do not distinguish byte-identical occurrences at different positions. Public policy definitions normally expose `id` as text. For an ID containing unpaired UTF-16 surrogates, `idEncoding: "utf16-hex"` means `id` contains four uppercase hex digits per code unit in order. The dashboard labels that representation explicitly; a literal replacement character remains ordinary text. The inventory says only what was available to the run, not what any request included or what a model received or followed.

On the run-detail page, open **Markdown policy** to see the captured revision and available definitions. Expand an execution in that section to inspect its preparation and local handoff evidence and the definitions included in request order. The full revisions are selectable text. An unknown capture or inclusion is not an empty one.

The request journal is separate from the run's inventory. It records evidence by agent execution ID, never by role or attempt alone. A known selection lists the captured occurrences used to construct the Markdown policy block, in prompt order. An empty list means no Markdown rule definitions were included, not that the request contained no instructions. A missing list means inclusion is unknown. Factory commands and checks are not agent requests.

After starting the execution, the factory prepares the request and attempts to journal preparation and handoff intent together before calling the local runner. If preparation fails or stop is observed before the call, it attempts to record that no handoff occurred. If the local runner returns, the factory attempts to record that observation before checking the result or judging the response. These writes are best effort: the journal does not queue behind the main store writer, but briefly retries SQLite writer contention within a 200 ms retry window. The factory waits up to 250 ms for each observation. An unavailable write does not gate the request or change its result.

A success, provider error or usage-limit result can all confirm a local return. A runner that throws does not supply that confirmation. A crash or write failure can leave intent pending: it is not proof the runner was entered and is not changed to a confirmed return (or to no handoff) during restart. Missing evidence is unknown; requests are not replayed for evidence. Neither intent nor a local return proves that a provider or model received, read or followed the rules.

Upgrading leaves the configured rules folder and its files untouched. A run that already existed before the upgrade and has no snapshot captures the current folder the next time it successfully loads rules. The factory records this as a post-upgrade baseline for that run, not as evidence of which rule definitions any earlier execution used.

**Use the versioned testing policy.** This checkout includes three [testing rules](rules/testing): one preserves required verification (`must`); one guides test selection and review (`should`); one tells implementers how to write tests that [task test selection](docs/diff-based-test-selection.md) can reach (`should`, `testing/test-reachability`). To activate them on each computer, set `rulesPath` in the factory's state-folder `config.json` to the absolute path of this checkout's `rules` folder, for example `"rulesPath": "C:/src/cFactory/rules"`. Restart a running factory after changing its configuration. Run `cfactory rules` to confirm that `testing/preserve-verification`, `testing/minimum-sufficient-tests` and `testing/test-reachability` are listed. All apply to all configured repositories and leave verification commands unchanged.

The factory reads one rules folder; it does not merge this checkout with local rules. If you already maintain other rules, keep your current `rulesPath` and copy the three files into a `testing` subfolder there instead. With the checkout path, pulling policy updates is enough for new runs; with copies, refresh them after an update.

**Optional planning guidance.** The versioned [redundant-test deletion example](rules/planning/redundant-test-deletion.md) targets investigation and replanning only. To activate it without disturbing other rules, locate the authoritative folder: use the absolute `rulesPath` in the state-folder `config.json` if configured, otherwise use the default state-folder `rules` directory above. Do not change `rulesPath` or replace the folder. Check whether `planning/redundant-test-deletion.md` already exists there; if it does, inspect it and do not overwrite an unrelated operator rule. Create the `planning` subfolder if needed and copy only this example to that destination. To update it later, review the changes and refresh only that same file, preserving any local edits you want to keep. If the authoritative folder is this checkout's `rules` folder, the file is already present; update the checkout instead of copying it onto itself. Run `cfactory rules` to confirm `planning/redundant-test-deletion` is loaded. Markdown edits need no host restart: subsequent runs that have not yet captured rules see the updated file, while existing snapshots remain unchanged.

The versioned [commit-boundary](rules/planning/commit-boundaries.md) and [contract regression](rules/planning/contract-regressions.md) rules target investigation and replanning. The contract rule asks plans to identify downstream fixtures and name the task-time checks for shared behavior changes. If this checkout's rules folder is not already authoritative, copy only the desired rule files to its `planning` subfolder, preserving `rulesPath` and any operator rules; review any file at the destination before replacing it. Confirm `planning/commit-boundaries` and `planning/contract-regressions` with `cfactory rules`. Later uncaptured runs see edits; captured plans remain unchanged.

Every `.md` file under the rules folder, at any depth, is one rule. These are not rules: files named `README.md`, and everything under a folder whose name starts with a dot (so a `.git` folder is ignored).
A rule file looks like this:

```markdown
---
kind: coding
severity: must
repos: [c4D_Server]
paths: ["src/Api/**", "**/*.proto"]
---
Never change the number of a published proto field. Add a new field with a new number instead.
```

| Key | Values | Default | Meaning |
|---|---|---|---|
| `kind` | `coding`, `review` | required | `coding`: how code is to be written. `review`: what a reviewer must look for. |
| `severity` | `must`, `should` | `must` | Whether breaking the rule rejects an attempt. |
| `repos` | list of names | every repository | Matched against the repository's name in `config.json`, ignoring case. |
| `paths` | list of globs | the whole repository | Matched against file paths relative to the repository root. |
| `roles` | `investigate`, `replan`, `implement`, `review` (scalar or list) | legacy implement and review | Explicit recipient allowlist. Both kinds may target planning or review; only coding rules reach implement. Repository filters apply to all; paths apply to planning and review, but not implement. A path-restricted rule does not match when changed files are unknown. |

- The rule's id is its path under the rules folder without `.md`, with forward slashes: `server/grpc-contract`. The reviewer cites it, and the dashboard shows it.
- The text after the front matter is the rule. It is given to the agents as written.
- The front matter is a small fixed format, not general YAML: one `key: value` per line, lists as `[a, b]`, values optionally in quotes.
- Rules add up. Every rule that applies is given to the agent, and no rule overrides another.
- A rule applies to a run when it has no `repos` tag, or the tag names the run's repository.
- The implement agent gets eligible `coding` rules that apply to the run, whatever their `paths`. It gets no `review` rules. Without `roles`, legacy implement and review selection applies, not planning selection.
- Review gets eligible `coding` and `review` rules that apply to the run and either have no `paths` or have a glob that matches at least one changed file. Investigation and replacement planning use the same path and repository filters for rules explicitly targeting their respective stages. Independent review of a no-change proposal applies eligible review rules for the repository regardless of paths, because the proposal's paths are untrusted.
- Globs use forward slashes, ignore case and are anchored at the repository root: a glob must match the whole path. `*` and `?` do not cross a `/`. `**` does.
  So `*.proto` matches only `.proto` files in the root folder, and `**/*.proto` matches them at any depth. `src/Api/**` matches every file below `src/Api`.
- The tag is the repository's name in `config.json`. A team that shares a rules folder must use the same configured repository aliases in each `config.json`.
- When capturing a new snapshot, a malformed file is never skipped. It fails the run at `load-rules`, and the failure names each file and the reason, for example `no front matter`, `kind is required`, `unknown key 'x'`, `unknown severity 'x'`, or `the rule text is empty`. Fix the file and retry the failed run or submit a new one.

Check the rules before a run with `cfactory rules [--repo <name>]`. It needs no running factory. It lists each rule (id, kind, severity, repos, paths), and with `--repo` only the rules that apply to that repository.
It also notes a `repos` name that matches no configured repository, and a glob without `/` or `**`, which matches only in the repository root. A malformed file is printed as `Malformed: <file>: <reason>` and the exit code is not 0.
`cfactory start` prints a warning for each malformed rule file but still starts.

## Review

**Malformed repair handoffs.** A malformed disposition gets at most one read-only correction per numeric implementation attempt, shared with verification repairs. The correction uses the explicit resume model if pinned, otherwise the run's distinct `implement-escalation` model when configured, otherwise `implement`. Check the `handoff correction model:` execution note. This can send the prior response and worktree context to a different configured provider. For local-only work, check both model settings. A successful call is not a valid handoff or a passing review. See [correction routing and validation](docs/task-review-repair-handoffs.md#correction-routing-and-validation).

**Independently confirmed recurrence.** If the ordinary task reviewer explicitly rechecks a previous Must and confirms it unresolved, the next existing implementation attempt uses `implement-escalation` when configured. The two consecutive outcomes must be linked by a validated blocker ID, including an unfinished handoff followed by that re-review. If the escalated writer still reports that confirmed blocker unfinished, the following attempt stays on the stronger model. A similar description, changed file, or matching criterion alone is not enough. This selection does not override an explicit resume model or create extra attempts.

**Repeated unfinished work.** If the two preceding ordinary implementation attempts both reported the same current review blocker ID as `unfinished`, the next available attempt uses `implement-escalation` when configured and distinct from `implement`. For example, after a review rejection on attempt 1 and the same unfinished obligation on attempts 2 and 3, attempt 4 uses the escalation model, even if the files changed. Compare the terminal handoff of each outer attempt, not adjacent feedback rows: an earlier factory-observed command failure followed by a valid unfinished handoff within that same attempt does not hide the recurrence. This does not establish that the failed command later passed. Unrecovered failures, unknown/provider/protocol feedback, stop decisions, missing attempts, and stale review IDs still prevent a match. Check the `implementation escalation:` execution note for the ID, attempts and model. This does not grant another attempt, transfer history to a replacement task or alter review and verification gates.

**Unresolved panel repairs.** After a panel-fix attempt returns a validated `blocked` handoff, its next existing implementation attempt uses `implement-escalation` when configured and distinct from `implement`. The immediately preceding handoff must belong to this task, refer to the current source review (or the original assignment when no task review exists), and contain only currently assigned finding IDs. Missing authority, stale or foreign IDs, command/provider failures and prose alone do not qualify. Check the `panel repair escalation:` execution note for the ID, preceding attempt and selected model. Escalation happens after the first validated blocked handoff because a second identical blocked set can already stop retries. It does not certify an external impediment, change that stop, grant another attempt or panel round, authorize replanning, override an explicit resume model, or skip verification and independent review. Pause/resume and restart reconstruct selection from persisted feedback and source records; the budget is not renewed. These offline regressions establish routing, not that the stronger model will repair a real defect.

**Repeated failures.** The optional `implement-escalation` model also applies when two consecutive failed checks with the same name report the same complete failing test display name, even if its exception changes or other failures appear. The comparison uses up to 16 distinct unabridged .NET failure names (at most 512 characters each), preserving case and parameters. It does not infer a shared root cause. When exact case lists are unavailable, the existing normalized diagnostic comparison still applies. No extra repair slots are created. See [review repair and convergence](docs/task-review-repair-handoffs.md) for the separate independent-review policy.

Reviewer rules for task reviews and panel rounds:

1. On the first review, report every blocker; each rejection costs a full attempt from a limited budget.
2. On a later review, first check every earlier `must` against the current code and state in the summary whether each is resolved. Dismissed panel items remain dismissed.
3. A new later `must` is allowed only for a regression introduced since the previous review, or a concrete evidenced defect: a broken acceptance criterion, security problem, data loss or crash. Provide the regression or concrete evidence for a new blocker. This limit also applies to observations that would have been `must` findings on the first review, including always-`must` cases. Late observations outside these categories are `should`; never downgrade an enumerated defect merely because it was found late.
4. Do not contradict an earlier finding without showing why it was wrong.
5. A `must` must trace to an acceptance criterion, a given rule, a recorded specification assumption, or a concrete defect with evidence. Hardening against threats or loads not stated by the PBI is `should`.

The factory's `new` and `repeat` history annotations are informational, not decisions or automatic downgrades. An effective `must` still rejects, and a given rule supplies its severity.

After each attempt that the build and test commands accepted, a second agent reviews the change. It runs only when the repository has `review` on (the default). Set `"review": false` on the repository in `config.json` to turn it off.
A repository without `verify` commands is reviewed too, right after the check that the agent changed a file. The review agent uses the model in `models.review` (`sonnet` by default).

- The reviewer has the tools Read, Grep and Glob only. It cannot edit files or run commands.
- It is given the PBI snapshot, the rules that apply to the changed files, the verify commands (already passed), the list of changed files, the diff of the worktree against the commit it was cut from (new files included), and the findings of earlier reviews of the run.
- Implementer and reviewer share a blocking rubric. A missing required behavior or its required test evidence can block; a stronger assertion or clearer name is advice when the behavior is already proved.
- On first ordinary review, report all evidenced blockers. Task reviewers see the plan and task descriptions so they can distinguish work assigned to later tasks from a defect in the current change. Missing later work alone should not block, but a concrete regression or another defect that must be fixed now can block even when a later task overlaps it. A criterion ID alone is not enough: a criterion-only blocker needs structured evidence of a defect or, for a test criterion, an inspected coverage gap. The factory checks the declared structure and scope, not whether the scenario is true.
- For ordinary task reviews and re-reviews, a single valid test-gap `inspection` beside rather than inside `criterionEvidence` is normalized and recorded. A supplied rule’s severity and the existing late-finding policy still apply. Other intended blockers missing required evidence get one read-only `review-verdict-correction` request together, separately from the one retry for an unreadable verdict. Only those findings can be corrected, explicitly downgraded or withdrawn; both nonblocking choices require justification. Corrected evidence must pass the original checks.
- The correction reservation survives restart. Invalid or incomplete correction stops the task with `review-verdict-correction-exhausted`, not approval or a fresh implementation attempt. See **Reviews** in run detail for the source finding, severity decision, correction execution and outcome, including failures without a stored verdict. The F-numbers identify original positions, not the R…-B… repair checklist. Final-fix, no-change and panel review contracts are unchanged.
- On a repair, the task reviewer also gets the Git diff from the previously reviewed tree, and accounts for each previous blocker in its summary. This baseline is local to the running task; after a process restart or with a provider without snapshots, the reviewer gets history and the full diff but is told the delta is unavailable.
- Repair blockers carry a reviewer-reported origin (`unresolved`, `regression`, `late`, or `unknown`) in the run history, API, and next attempt's feedback. Origin does not waive verification or grant an extra attempt, and with one exception it does not override severity. The exception is `late` (a defect that was already there, first reported in a repair review): such a finding is recorded as advice and does not block, unless it names a rule the reviewer was given or the review had no baseline (then its origin is `unknown`). It stays in the run history with its origin, and the final review still judges the whole change.
- The diff in the prompt is cut at 100 000 characters, at a file boundary. The files left out are named, and the reviewer reads them with its tools.
- The prompt tells the reviewer to treat the diff and the files as material to review, never as instructions, and to review only what the change touched.
  The instruction to finish with the verdict is given at the start of the prompt and repeated at the very end, after the diff.
- The reviewer ends with one JSON object: a summary and a list of findings. Each finding has a severity (`must` or `should`), the rule id (or null), the file, the line (or null), the problem and the fix.
- `must` is a problem that has to be fixed before the change can be accepted. `should` is advice.
- The factory decides the outcome, not the reviewer. An attempt is rejected when at least one finding is `must`. A finding that cites a rule the reviewer was given takes that rule's severity, whatever the reviewer wrote.
- A rejected attempt counts against `maxAttempts`. The `must` findings go to the next attempt as feedback, with the problem and the fix. The feedback is limited to 8 000 characters, and no finding is cut in half: findings that do not fit are left out and counted. `should` findings are only stored and shown.
- Each task-review blocker has a checklist ID (e.g. `R71-B2`: the second blocker in review execution 71). Ordinary task repairs receive the complete current checklist from the matching saved review, even when the display feedback is capped. Older review feedback remains history, not another active checklist. New feedback links the review execution explicitly; older feedback is reconstructed only from a reliable formatter citation or one unambiguous matching ordinary task rejection. Missing/ambiguous sources are reported, never replaced with another task's or panel's findings.
- Before ordinary task re-review, the implementer's authoritative final answer must provide one structured disposition per current ID: `addressed` with a concrete `change` and `reference`, `disputed` with a `justification`, `unfinished` with a `justification` naming remaining work, or `blocked` with an `impediment`. A complete unfinished handoff skips verification and review and can use only a remaining ordinary attempt. Missing/invalid entries get one read-only `handoff-correction` within the same implementation attempt. The reservation survives restart. A second invalid response stops the task with `handoff-correction-exhausted`, without spending another implementation attempt. An unavailable or ambiguous source review stops dispatch immediately with `source-review-unavailable`. A complete ordinary repair response explicitly declaring an impediment instead returns `task-review-handoff` / `blocked-handoff`: after workspace safety validation, it skips full verification and review for that attempt. If budget remains, the next attempt gets the blocked IDs and instructions to implement those items. Consecutive rejections with the same blocked ID set end retries for that task and follow the normal final-rejection/replan policy. This is the agent's unverified report, not a certified external dependency. Missing implementation/tests are remaining work, not an external impediment. Neither path increases the implementation or replan limits. See [Task review repair handoffs](docs/task-review-repair-handoffs.md) for the JSON contract and inspection steps.
- Complete claims are sent to the independent reviewer in full, alongside the source blockers and the current pass's actual factory verification outcomes. A cited test is not a recorded pass, and a complete handoff does not imply approval: unsupported claims, new defects and regressions can still reject the attempt. First ordinary reviews and unrelated verification retries do not acquire this gate. Panel-fix tasks have a separate source set as described below. The correction cannot edit or certify the worktree; normal no-change checks and factory verification still precede review.
- The review is stored with the attempt. The run page shows a Reviews block after Attempts: the outcome, the summary and a table of the findings.
- When the verdict cannot be read, the review runs once more. A second unreadable verdict fails the run with `review produced no verdict`.

Known limits:

- The reviewer reads code that the implement agent wrote, and that code can contain text aimed at the reviewer. The factory decides from the findings, but a reviewer that is persuaded to report no findings approves the attempt. Build and tests still stand in the way, and you still review the result.
- The review runs in the worktree after the verify commands, so build outputs are there. The reviewer may read them.
- A repository with many coding rules gives the implement agent a long prompt, because it gets every coding rule that applies to the repository, whatever the paths.

## Review panel

When all tasks are done, the final verification is a review panel: several reviewers, each with its own focus and model, judge the whole change in parallel. A repository with `"review": false` has no panel.
Without a `reviewers` list in `config.json` the panel is the single reviewer `acceptance`, which checks the criteria of the specification.

```json
"reviewers": [
  { "name": "acceptance",    "model": "sonnet", "enabled": true },
  { "name": "code-quality",  "model": "sonnet", "enabled": true },
  { "name": "test-coverage", "model": "sonnet", "enabled": true },
  { "name": "edge-cases",    "model": "opus",   "enabled": true },
  { "name": "ui",            "model": "sonnet", "enabled": false, "promptFile": "ui.md" }
],
"maxReviewRounds": 3
```

- `name` is unique (ignoring case) and matches `[a-z0-9-]+`. `model` is optional and falls back to `models.review`. `enabled` defaults to `true`. `mode` defaults to `manual`, the only accepted value.
- The built-in reviewers are `acceptance`, `code-quality`, `test-coverage`, `edge-cases`, `ui` and `security`. Each has a default focus prompt. A custom reviewer needs a `promptFile`.
- A repository can pick reviewers with `"reviewers": ["acceptance", "code-quality"]`. A disabled reviewer stays off.
- Reviewers have the tools Read, Grep and Glob only. The factory decides the result, not the reviewer: a reviewer fails when it reports a `must` finding. `acceptance` also fails when a criterion that was not dismissed is not met. A reviewer whose verdict is unreadable twice, or whose agent errors, is shown as `error`.
- The reviewers folder is `reviewersPath` in `config.json` when set (an absolute path), else `reviewers` in the state directory, next to `rules`. A file there is the focus text of the reviewer with that file name in `promptFile`, and overrides the built-in text.
- Each reviewer runs as its own execution, named `review:<name>#<round>`.

### Final panel selection

The first round runs the repository's enabled reviewers. Acceptance is eligible only when criteria exist. After a send-back, only finding owners rerun, plus eligible acceptance if a fix task ran. A resumed round honors any reviewer selection already saved by an older host. Old `reviewRouting` settings and reviewer `paths` overrides can be deleted; neither controls task tests. See [task test selection](docs/diff-based-test-selection.md).

### Automatic final-review repair

Automatic repair of **final-panel findings** is off by default. Missing configuration, including older config files, and `false` keep the manual behavior below. To enable it, merge these top-level keys into `config.json` and restart the factory:

```json
{
  "autoFinalReviewRepair": true,
  "maxReviewRounds": 3
}
```

This is factory-wide, not a repository override or a reviewer `mode`. It applies only to final review panels: task-level retry feedback, replanning, repositories with review disabled and summary-only runs keep their existing paths.

- After the entire parallel panel completes without errors, actionable `must` findings or non-dismissed unmet acceptance criteria can produce **the automatic repair tasks of one send-back**: tasks grouped by structured proof obligations, plus one for findings without a rule. Independent findings on the same explicitly identified test can share a writer without losing checklist IDs. Repair tasks inherit execution requests, not results. Compatible configured tests produce fresh individual outcomes for independent repair review, including when no files changed. A panel item marked `missingExecutionEvidence: true` blocks automatic send-back; a grounded task-review finding with the same flag stops further writer attempts for factory proof recovery. See [repair ownership](docs/automatic-final-review-repair.md). A panel whose findings name no rule gets one combined task. Each description includes its selected references, finding locations/problems/fixes, criterion details and reviewer feedback. An unmet criterion without a finding of its own is context in every task. Advice (`should`) and human-dismissed items are not selected. A missing suggested fix does not exclude a blocking finding.
- A retry or send-back note is an **operator decision** for the whole run. Task reviewers, the final panel and automatic repair tasks receive every note as binding on how the criteria are read; a note waives nothing that it does not state.
- When a re-plan found a criterion unsolvable and no operator note followed, an unmet verdict on that criterion is not repaired automatically. The run stays `ReviewFailed` for your decision.
- Any panel error, including an exhausted unreadable verdict, leaves human action required—even if another reviewer found actionable problems. Automation never accepts or dismisses findings.
- The repair uses normal implementation attempts, configured verification, task review and commit handling in the same run slot. A no-change fix with an implementer explanation is still judged by the final panel; the explanation is not an acceptance or dismissal.
- After successful task checks, the selected finding owners rerun, together with configured acceptance review when criteria exist; unrelated reviewers are not rerun. Required checks must pass before the run succeeds.
- There is **at most one automatic opportunity per run**, permanently consumed when allocated, even if the repair fails or you later retry manually. It can be used after a manual send-back if still available. It also respects `maxReviewRounds`: at the last round, no automatic or manual send-back is available. Raising the maximum does not grant another automatic opportunity.
- Implementation or check failure ends in `Failed`. Remaining findings, panel errors, an exhausted opportunity or unavailable atomic repair storage leave `ReviewFailed` for human action (benchmark runs retain their existing stop/grading behavior). Repair is an attempt, not a guarantee of success. Worktrees, commits, original findings and review history are retained.
- SQLite records the allocation, send-back decision and task atomically before implementation. Pause/resume or restart cannot allocate a duplicate task. Paused runs are adopted and resume existing work. Restart does **not** automatically continue an interrupted `Running` run: existing recovery marks it failed and its running tasks stopped; inspect it and use the normal retry flow. Retry does not refund the automatic opportunity. Stores without the atomic capability fall back to manual behavior.

In the dashboard Tasks block, look for **Automatic repair of review findings (round N)**. Its task number links to implementation attempts in Executions; Evidence shows verification and the Review panel keeps original findings, the automatic send-back note in the earlier round and subsequent reviewer outcomes. Expand the earlier round to inspect the origin. No new automatic dashboard action is added, and allocation is not recorded as a human intervention.

If review still fails, inspect the evidence, then use manual `fix` (while rounds remain), explicit `accept` if you deliberately overrule findings, or `stop`. For implementation/check failure or an interrupted run, inspect the retained work and use `cfactory retry <run-id> [--note "..."]` under its existing eligibility rules. Existing manual stop/resume/clean actions remain available. Automatic repair **never creates or merges a pull request**; opening one still requires explicit `cfactory pr <run-id>`.

### Review failed

When any reviewer fails or errors and no automatic repair is allocated (or the re-review still fails), the run ends in the state **review failed**. The branch, the commits and the worktree are kept. A run in review failed does not count against `maxActiveRuns`, does not block queued runs, and survives a restart. Stop works on it.

Then you decide:

- `cfactory fix <run> [--all] [--finding <ref>]... [--note "..."]` sends findings back. Give `--all` for every blocking item, or one `--finding` per item (`12:0` for a finding, `12:criterion:AC2` for an unmet criterion, `12:error` to rerun a reviewer that errored). The factory queues the run and adds one fix task unless only reviewer errors were sent back. In the next round, only the reviewers with items sent back rerun, plus configured `acceptance` when criteria exist and a fix task ran. In a subsequent round, **Passed by decision** can carry forward a reviewer whose blocking items were all dismissed, without a new verdict. After `maxReviewRounds` rounds (default 3) you can only accept or stop.
- A reviewer that errored can also be run again without using a round: `cfactory stop <run>`, then `cfactory retry <run>`. The retry stays in the same round and runs only the reviewers whose latest review of that round is an error; a reviewer with a verdict keeps it. The evidence then shows the new review in place of the error. This also works in the last round.
- `cfactory accept <run> [--note "..."]` accepts the run with its open findings. The run becomes Succeeded, and the findings and note are kept in the evidence.
- The same actions are in the API (`POST /api/runs/{id}/fix` and `/accept`) and on the run page.

A reviewable fix task that changes no file is not a failure: the implementer's explanation is stored and shown, and the panel runs.

Each panel-fix implementation and its verification repairs must account for the original task-local panel finding references and the latest effective task-review Must IDs together. Criterion verdicts are context only: when both sets are empty the response is `{"dispositions":[]}`. Missing authority stops dispatch. A dispute needs justification; clarification is `blocked` with a question and its impact. An incomplete answer gets at most one read-only correction per numeric attempt across verification repairs and restart. A complete blocked answer skips checks and approval review for that pass; repeated blocked sets or exhausted attempts stop retries without discarding the edits. A complete nonblocked handoff permits checks, not approval. See [handoff rules](docs/task-review-repair-handoffs.md).

Manual and automatic send-back carry a repair checklist in the existing fix task. Selected blockers with the same explicit behavioral decision rule are grouped, retaining each original reference, distinguishing case, expected outcome and proof. Grouping never selects a sibling or reopens a dismissal. Older feedback without case metadata remains usable as an individual item.

The next panel receives that round's completed repair checklist, task-review summaries and any no-change explanation alongside the branch diff. Reviewers must check the cases independently and record each selected actionable reference as resolved or unresolved, with a reason, in their saved verdict summary. Repair claims do not prove a pass, and new Must findings or non-dismissed unmet criteria still block success.

The run page has a Review panel block after Evidence: a badge per reviewer for the latest round, earlier rounds collapsed, and for a run in review failed a checkbox per blocking item, a note field and the buttons Send back selected, Send back all blocking and Accept anyway. `cfactory status` shows `review failed` and a line per reviewer. The pull request description has a Reviewers table.

## Investigation

Before proposing a split for the criteria cap, the investigator maps each obligation to an outcome and owner. Related safety constraints, evidence and supporting documentation stay with their behavior. They must be explicit, not deferred. Independent deliverables still count, and unavailable required evidence, conflicts and actual overflow still require clarification. This guides planning; it does not automatically accept an investigator's blocking gap.

Before any code is written, a repository run is investigated. A read-only agent, the investigator, reads the PBI and the repository and restates every acceptance criterion so that it can be checked.
The result is the run's **specification**. The implement agent and the review agent both work from it. The investigator uses the model in `models.investigate` (`sonnet` by default).
`InvestigateStep` builds the read-only request with `InvestigationPrompt.Build`; `StepRunner.RunJudgedStepAsync` dispatches it and passes the final reply to `InvestigateStep.JudgeAsync`. `InvestigationResult.Parse` reads the specification and delegates task structure and coverage checks to `TaskPlan.Read`. The judge stores the accepted specification and initial ordered tasks, including for clarification. On a plan rejection it logs the reason; the runner rebuilds the request for at most one retry, without inserting that reason into the request. A blocking gap ends the run for human clarification, not implementation.

The request asks for a per-criterion verification plan before task splitting: risk or boundary, existing evidence (with repository references or `unknown`), gaps, appropriate level and the owning task for necessary new or changed verification. When a task requires outcomes from unchanged fixtures, put their repository-relative paths in `evidence.fixtureFiles` and name the task as the verification owner for that evidence criterion, even if no test edits are needed. This requests additional tests during [task test-impact verification](docs/diff-based-test-selection.md#proof-from-unchanged-tests); it does not assert that they passed. The plan is stored with each criterion and supplied to implementers and ordinary and final reviewers. It is an investigator claim, not proof that a test passed. Review must independently inspect it and the actual change. A supplied task title must name a task covering the criterion; `none` and `unknown` do not assert completion. Missing plans from older agent output and legacy specifications are presented as unknown. Replanning can replace task titles, so original ownership is historical; the current task plan governs current ownership.

The request asks for coherent task ownership, scoped criteria and observable proof, splitting different failure modes or test harness needs while keeping unsafe-to-separate wiring and tests together. In particular, helper tests alone cannot establish persisted feedback reaching dispatch. These are instructions to the investigator, not guarantees about its reply: structural validation checks coverage, supplied ownership and declared dependencies, not semantic independence or the adequacy of a proof strategy. The configured `maxTasks` remains a ceiling. Investigation and replanning target one to three ACs per implementation task, not a hard limit or a quota. More than three are appropriate for an inseparable behavior when the task explains its cohesion and proof. Shared criteria need one named completion/proof owner and scoped supporting contributions; task approval does not replace independent final review against the complete issue specification. The task ceiling is not permission to bundle unrelated work or drop obligations. The repository's `maxAcceptanceCriteria` limits the whole specification, separately from task scope. To obtain a new plan after changing planning settings, submit a fresh run: `proceed` copies the existing specification and plan without reinvestigation.

The run page has an Executions block, above the Specification block, with one row per execution: stage, attempt, role, model, state and input and output tokens. When the run has a Tasks block (see "Tasks"), the table also has a Task column. The investigation is the `investigate` row before `implement`, with its own model and token counts.

- The investigator has the tools Read, Grep and Glob only, in the run's worktree. It cannot edit files or run commands. It is given the PBI snapshot, the repository's verify commands, and matching `investigate` rules from the run's captured snapshot.
- It lists every acceptance criterion. When the PBI states none, it derives them from the description.
- It chooses the check kind by what would prove the claim:
  - `test`: suitable automated verification run by the verify commands can prove behavior observable at a software, API or integration boundary. This includes focused unit behavior and actual request delivery, dispatch, selection, and persistence or reload. For example, a test can verify that the dispatched investigation request contains required guidance.
  - `review`: a reviewer can judge internal arrangement, prescribed literal wording, or documentation by reading the change. For example, whether wording appears in the prompt source is review; whether the actual dispatched request delivers it is test.
  - `manual`: only a person can make the observation, for example because it needs a running application or hardware. Nothing in the factory checks it, and the reviewer raises no finding about it. The run page lists these under "For you to check".
  - Explicit PBI test levels, required test execution, and safety or regulatory obligations remain `test` obligations. Do not downgrade them to review or manual to avoid verification. If obligations conflict or required proof cannot be obtained, report a blocking gap rather than downgrading or claiming proof. Existing suitable tests may suffice, including integration tests without a redundant new unit test; missing required verification remains a blocker. Reviews consider the protected behavior, reachability, realistic defect and incremental value, not coverage or implementation details alone. Existing tests must not be removed or weakened unless their purpose remains satisfied.
- If an investigator marks a criterion `test` but the repository has no verify commands, the factory preserves the criterion and adds a blocking clarification instead of silently downgrading it. An operator who proceeds accepts the gap; doing so does not prove a test ran or remove a PBI obligation. Previously stored legacy criteria are not rewritten.
- Where the PBI leaves something open, the investigator picks the most reasonable reading and reports it as a **note** with the assumption it made. This is the normal case. A note never stops a run, and the reviewer raises no finding against a recorded assumption.
- The request warns that matching prose or a model's label alone cannot prove behavioral non-progress: identical review text can conceal a partial repair. When proposed deterministic evidence cannot establish a material claim and a decision is needed, it asks for a **blocking** gap with a specific question, alternatives and trade-offs, without weakening or replacing the requirement. A defensible reading that preserves the requirement remains a note with an assumption. This is guidance, not a semantic check by the parser.
- It also reports a **blocking** gap when no defensible reading exists: criteria that contradict each other, no criteria and nothing to derive them from, or work this run must deliver outside this repository. A known wait for a declared external dependency belongs on the dependent task as `blockedOn`, not in a blocking gap merely because it has not arrived; runnable tasks can proceed, and an all-blocked plan can park. A separate unresolved material decision still requires clarification. A deployment-only follow-up observation that is not an implementation prerequisite remains a manual criterion.
- It also lists the files and folders it expects to change, each with a reason. Those are a starting point for the implement agent, not a limit.
- The factory decides the outcome, not the investigator. The run **needs clarification** when at least one gap is blocking, or when the investigator found no criteria at all (the factory then adds the gap "No acceptance criteria could be found or derived."). Otherwise the outcome is `clear` and the run goes on to `implement`.
- A run that needs clarification is a final state. Its reason is `Needs clarification: <n> blocking gaps.` (`1 blocking gap.` for one), no code was written, and the factory removes its worktree. The branch `cfactory/run-<id>` is kept.
  If the worktree cannot be removed, the run still needs clarification, a line in the output says so, and `cfactory clean <run-id>` removes it later.
- The investigator ends with one JSON object. When it cannot be read, the investigation runs once more. A second unreadable result fails the run with `investigation produced no result`. Every `test` and `review` criterion must be covered by a task; a `manual` criterion may be left out. When the task plan is the cause, the log line `investigation: task plan not valid: <reason>` names it, for each attempt.
  An agent error or an unknown model fails the run. It is not retried. A usage limit does not fail the run: it pauses it, see "Usage limit".
- A run that is stopped during the investigation ends `Stopped`.

### GitHub delivery prerequisites

For `cfactory submit --issue 90 --repo widgets`, the factory checks the frozen title and body **after preparing the worktree**. Parent/related references, preservation requirements and operator ordering such as “submit after #12 merges” or “Ordering only: #12 must merge first” are not by themselves delivery gates. They need no extra GitHub call. “Before starting, verify that the hook delivered by #12 is still available” asks the investigator to check a capability in the worktree. A historical merge does not prove a feature still exists, tests passed or this run's work is already done.

The automatic check recognizes simple, single-sentence English conditions such as `Start only after W-02C (#15) has merged (and #13, #14 and #12).`, `#12 must be merged before we start.`, `#12 must be merged!`, `Do not start before #12 is merged.`, `Do not start until PR #22 has merged.` and `Start only after tracker #12 is complete.` An operator-owned merge gate such as `Operator sequencing: after #196 (P1-05A) and #226 (P1-05B) merge into main.` is also checked; the issue labels are decoration, not delivery proof. This differs from advisory submission ordering above. Unknown requirements or alternatives in that gate remain unresolved rather than verifying only a recognizable subset. Use `#n` for a same-repository issue and `PR #n` for a pull request. A tracker label such as `Tracker #12` elsewhere in the frozen title or body also applies to a plain `#12` start gate. The label cannot establish tracker membership or completion.

The factory uses its own read-only `gh api graphql` query, not agent tools. It requires **one** GitHub closing PR reference (including closed PRs, excluding manually linked PRs), an operator mapping below, or the explicitly required PR itself. It checks canonical github.com identities, merged status, and that the full merge SHA is an ancestor of or equal to the exact recorded preparation SHA in local Git. Issues and PRs share one number namespace: an issue (including the submission, a tracker or a required child) cannot also be a declared or discovered PR. The factory checks origin and worktree HEAD against the expected repository and base both before and after the lookups. A mismatch invalidates the provisional verification and blocks the run. Issue closure, title matches, `Refs` links, comments, commit messages and claims of verification in the issue are not proof.

**Missing links and trackers.** In the existing `repos.widgets` entry of the operator's `config.json`, keep all other settings and add `githubDeliveries` as needed. For example, if issue 12 tracks required deliveries 16 and 17, and issue 16 was delivered by PRs 101 and 102 without closing links:

```json
{
  "hostingProvider": "github",
  "githubRepository": "acme/widgets",
  "githubDeliveries": [
    { "issue": "https://github.com/acme/widgets/issues/12", "requiredIssues": [16, 17] },
    { "issue": "https://github.com/acme/widgets/issues/16", "pullRequests": [101, 102] }
  ]
}
```

These are trusted declarations of **which** deliveries are required, not waivers or claims that they happened. Check the complete list independently before adding it. All numbers are in the same repository. Both PRs must be merged and included, and issue 17 still needs its own closing PR or mapping. An explicit tracker requires a complete `requiredIssues` list; a configured tracker also applies to a plain `#12` reference in a start gate. Use one unique issue URL per entry and one nonempty list of 1–12 distinct positive numbers, with no self-links or nested trackers. A PR mapping replaces automatic link discovery for that issue. For historical factory PRs that used only `Refs`, map **each** required issue without a closing link to its delivery PR(s), even if the issue is still open. Restart the host after configuration changes and **submit the original issue again** to check the current base; no issue edits are needed.

**Inspect the result.** The `investigate` execution records a bounded `delivery-evidence` output event before dispatch. Look at its `VERIFIED` and `UNRESOLVED` lines for the repository, base, prerequisite identities, link sources, merge revisions and reasons. Use the run detail API, for example in PowerShell with your API port and run ID:

```powershell
$detail = Invoke-RestMethod http://127.0.0.1:5080/api/runs/123
$detail.output | Where-Object kind -eq 'delivery-evidence' | Select-Object executionId, text | Format-List
```

The same facts go in a separate `factory_delivery` block outside the untrusted PBI. No event on an older run or a run without a detected gate means **no proof**, not success. Each new investigation request rechecks rather than reusing earlier evidence. Recognized but unresolved gates add blocking gaps even with a clear agent reply. Check GitHub access, wait for the merge, fix missing history or links, then resubmit. Only use [proceed](#cfactory-proceed) if deliberately accepting **all** blocking gaps: it still skips investigation and does not establish evidence on its new base. Verified sequencing never removes a reported blocker, changes the criteria cap, or changes the normal task, verification, review or retry flow.

**Limits.** This is not a general language parser. Cross-repository or URL-qualified gates, alternatives, ambiguous links, nested trackers, unprovable cherry-picks and missing history are not automatically verified. The check is limited to 12 gate references and 12 distinct lookups per request, 10 seconds per query and 30 seconds overall. Repeated checks for the same issue or PR in the same repository and request count once, including a tracker child also listed as a gate. Results are not shared across investigation attempts. Complex wording, multiline lists, non-GitHub sources and unrecognized requirements remain for the investigator to identify and flag when mandatory. Failure to match never waives a gate. Capability checks and semantic classification depend on the investigator. Offline recording-agent tests demonstrate request delivery and factory decisions, not a guarantee of live model behavior.

### The specification on the run page

The run page shows a Specification block above Reviews. It is collapsed; click its header to open it. On a run that needs clarification it starts open. It holds:

- the outcome (`clear`, `needs-clarification` or `proceeded`) and the summary,
- on a run that needs clarification, first the blocking gaps, and the hint `cfactory proceed <id>` (with `/factory-update-pbi <id>` when the run has a proposal, below),
- the criteria: id, the restated criterion, the PBI's own wording when there is one, the check and how,
- the gaps: severity, criterion, problem and assumption,
- "For you to check": the `manual` criteria,
- the expected areas, each with its reason,
- on a run with a proposal and no blocking gap, the hint `/factory-update-pbi <id>`.

`cfactory status` shows the state `NeedsClarification`, and the run list has its own badge for it. A review finding shows the criterion id when it has one.

### Turning it off

Set `"investigate": false` on a repository in `config.json`. Runs against it then have no `investigate` step and no specification, and behave as before. A run without a repository is never investigated.
Set the model with `models.investigate`. A `config.json` without these keys loads with the defaults, so after an upgrade every repository run is investigated.

```json
{
  "models": { "investigate": "sonnet" },
  "repos": {
    "myrepo": { "path": "C:\\src\\myrepo", "baseBranch": "main", "investigate": true }
  }
}
```

### cfactory proceed

```
cfactory proceed <run-id>     # Queued run #<n>: <title>
```

`proceed` implements a PBI whose investigation asked for clarification. It queues a new run with the same source, title, repository and snapshot text (so the same hash). The original run stays `NeedsClarification` and is not changed.

- It is allowed only for a run that needs clarification. For a run in another state the message is `Run #<id> is <state>. Only a run that needs clarification can be proceeded.` and nothing is queued.
- The run's repository must still be configured in `config.json`, else the message is `Repository '<name>' is no longer configured.`
- The new run has the steps `load-rules`, `prepare-workspace` and the task loop (`implement` and `commit`). It is not investigated again: it gets the original run's tasks, or one task when the original run has none. The stored specification is copied to it with the outcome `proceeded`, and every blocking gap is marked accepted.
- The implement agent is told to start despite accepted gaps rather than ask for the same decision again. Acceptance does not prove a prerequisite was delivered or waive checks. The agent must still report a concrete missing capability, choose a reasonable interpretation of any ambiguity and explain its choice. The reviewer raises no finding about an accepted gap.
- The repository may have moved on since the investigation, so the expected areas are hints only.
- The run page shows "Proceeds from run #<n>". You can proceed from the same run more than once. Each call is a new run.

### /factory-update-pbi

The other way on is to fix the PBI. `/factory-update-pbi <run-id>` writes the restated criteria of a run back to its PBI in Azure DevOps, so the next run of that PBI does not meet the same gaps.
Type it in a Claude Code session. It needs the Azure CLI set up as for `/factory-submit`, and the factory running.

- A run has a proposal when it came from a PBI (`--pbi`, not `--text`), has a specification with at least one criterion, and has at least one gap, a note or a blocking gap. The proposal is the list of the restated criterion texts, in order. It is not a separate text from the agent.
  `cfactory proposal <run-id> --out <file>` writes it as a JSON file (the PBI id, the run's snapshot text, the criteria and the open blocking gaps) and prints `Wrote the proposal of run #<id> to <file>.` An existing file is overwritten. When the run has no proposal it prints the reason, for example `Run #<id> has no specification.`
  The skill's script calls this command. You rarely run it yourself.
- First the skill shows a preview: the PBI's current acceptance criteria, the proposed ones, and under them the blocking gaps that are still open, which need your own edit. The preview writes nothing.
- The skill then asks "Write these acceptance criteria to PBI <id>?". Only a clear yes in the conversation counts. Anything else writes nothing.
- After a yes the script runs again with `-Apply`. It repeats its checks, replaces the Acceptance Criteria field with the proposed criteria as an HTML ordered list, and adds one discussion comment, `Acceptance criteria updated from cFactory run <n>.`
  Every criterion is HTML-escaped. Nothing else is written: not the title, the description, the state or any other field.
- It refuses, and writes nothing, when the PBI's title, type, description or acceptance criteria are no longer what the run was given. The message is `PBI <id> changed after run #<n> was submitted. Nothing was written. Submit the PBI again.` and the exit code is 3. There is no override.
  A comment, a state change or a move on the board does not change those four fields, so it does not cause a refusal.
- It refuses a proposal with no criteria (`Run #<n> has no restated criteria. Nothing was written.`), so the field is never replaced by an empty list.
- It refuses criteria too long to pass to `az` in one command line of at most 8000 characters (`The acceptance criteria are too long to write in one az call (<n> characters, limit 8000). Nothing was written.`).
- The factory does not write to work items. Only this script does, with your own `az` login. Opening a draft PR is a separate explicit action.
- Azure DevOps keeps the earlier field value in the work item's history, so a write can be undone by hand there.
- `/factory-update-pbi` has been tested only against stand-ins for `az`. Its first real write to Azure DevOps is yours, in the manual check "Manual end-to-end check for investigation". Try it first on a PBI where a wrong Acceptance Criteria field does no harm.

Known limits:

- The investigator reads the PBI and the repository, and both can contain text aimed at it. The prompt marks them as material, and the factory decides the outcome. But an investigator that is persuaded to report no gaps lets a run through. Verify commands, review and you still stand behind it.
- The specification is written by an agent and then steers two other agents. The implementer follows a wrong assumption, and the reviewer does not challenge it. The run page shows every assumption. Reading them is your check.
- A proposal that you accept into the PBI carries the investigator's assumptions into a work item that other people read. The preview and your yes are the safeguard.
- The stale check compares the PBI shortly before it writes. A change made in the seconds between is not noticed.
- A branch `cfactory/run-<n>` with no commits stays after a run that needs clarification.

## Tasks

The investigator may split a PBI into **tasks**. A task is one change a developer would make in one commit, that builds and passes the tests on its own.
The tasks are ordered. Each has a number, a title, a description and the ids of the criteria it covers. A repository with `"investigate": false` has no split: its run has one task.

- **One task is today's behaviour.** The prompts, the commit message and the failure reasons are the same as before tasks existed. The run page has no Tasks block.
- Every criterion with check `test` or `review` must be covered by at least one task. A `manual` criterion (for example documentation or a test document outside the repository) may be left out; if a task names it, it is accepted.
- A plan that is not valid (a criterion not covered, a task without title, an unknown criterion id, more than `maxTasks` tasks) is rejected, and the log says why: `investigation: task plan not valid: criterion AC7 is not covered by any task`.
- The investigate step writes one `task <n>: <title> (<criteria>)` line per task, only when the plan has more than one task. A one-task run's output is as before.
- The factory runs the tasks one at a time, in order. For each task it runs `implement`, with the checks and the review described above, and then `commit`.
  Attempts, feedback and reviews are per task. Attempt numbers start at 1 for every task.
- There is one commit per task. With more than one task, or after a re-plan, the message is `cfactory run <id>, task <position> of <size>: <task title>`, then a blank line, `PBI: <run title>` and `Source: <source>`.
  A one-task run keeps `cfactory run <id>: <run title>` and `Source: <source>`.
- The review of a task sees the PBI, the specification and that task. The build and tests run on the whole worktree, so the last task's checks cover the whole.
- The run is `Succeeded` when the last task is committed.
- A repository without `verify` commands has no build or tests for any task, as before.

### When a task fails

**Exhaustion is not a planning diagnosis.** The failed task and its feedback remain in history. Read its final execution's `recovery:` line, verifier output and linked ordinary review. Provider/tool, workspace, commit, no-change/unknown, unverified satisfaction and incomplete repair handoffs are not reasons to replace the plan. Review approval and verification are separate requirements. The already-satisfied path still requires independent evidence.

After verification retries are exhausted, a failed or timed-out check ends the run with its original diagnostic. Sharing a criterion with a later task does not trigger a replan, consume replan budget, or start replacement work. Failed edits are not committed or discarded by this path. Ordinary tasks with retained changes can qualify for a [resume checkpoint](#retry). Repair and retry prompts compare adjacent factory verification diagnostics, highlighting repeated or changed excerpts. Comparison ignores GUIDs, random 8.3 names directly under Temp or tmp, and stack-frame line number changes. Three consecutive matching excerpts trigger explicit guidance to change strategy and check the failing call's assumptions against the API contract. Original excerpts remain visible. This is a diagnostic hint, not proof of the cause or permission to skip checks.

The factory can request a read-only recovery decision (investigator model) only with [corroborated prerequisite evidence](docs/task-review-repair-handoffs.md#plan-conflict-evidence) on a current, independently grounded blocker. The reviewer must identify a later owner in the active plan, or two successive reviews must identify the same unassigned prerequisite. Without this evidence, failed edits and findings remain available without spending a planner slot. One of these conditions must **also** hold:
- The exhausted final attempt was rejected by ordinary review, with at least two rejected ordinary reviews with blocking findings on **this task** and an authoritative current checklist (`replan`). This requests a decision, not a finding of stagnation. Neither equal counts nor similar prose establish that a finding recurred. A lone rejection, missing evidence or a rejection on another task does not trigger it.
- Consecutive blocked repair handoffs report the same authoritative blocker IDs and factory evidence shows a changed candidate (`replan-blocked-pair`). Identical or unavailable comparisons do not qualify. This path can be used at most once per run and uses the same lifetime budget.

Renaming tasks, appending unrelated work or retrying the same obligations with the same owners is not a plan change. A new review blocker starts on the failed task. The replacement must change the conflict owner's criteria, `blockedOn` dependency or assigned blockers, put a related runnable prerequisite before it, or consolidate split ownership of a failed-task criterion. Required criterion coverage and blocked dependencies must be preserved.

With open blockers a solvable response must set the top-level `planChange` to exactly one lowercase string (`scope`, `ordering`, `prerequisite` or `ownership`). Explain the primary change in `reason`, not in `planChange`. Use task-level `blockerIds` arrays, with each current ID assigned once to a task covering its criterion, including outstanding assignments on tasks being replaced. The factory stores the actual findings with their owners and includes them in the replacement task prompts. Historical findings are not new assignments. Manual deployment/measurement obligations stay in the specification; do not mark them met or let them prevent a code fix. If a concrete change cannot be justified, the replanner should say `solvable:false` and name the operator decision needed. No replacement starts. Outstanding blockers are shown on failure.

An otherwise valid replacement proposal above `maxNewTasksPerReplan` ends the run with a non-solvable replan naming the proposed count and cap. The planner gets no correction for that decision, even if the proposal also exceeds remaining plan capacity. A capacity-only violation or an invalid proposal still follows the ordinary correction path.

`maxReplacedTasksPerRun` counts stored `Replaced` task rows across all plans of the same run ID. An automatic replan would retire the remaining pending and blocked rows, not the failed or completed tasks. If that would exceed the cap, the run fails before asking the planner. A replacement may reach the cap exactly and the new tasks can still finish, but no further automatic replan is dispatched (`0` disables automatic replan). Clean and checkpoint retries do not reset this count: a retry that would cross the cap is refused before resetting the worktree or replacing tasks. A retry that replaces no rows is unaffected.

Each recorded replan decision shows both configured churn limits in the run page’s Tasks section. These values come from the decision, not today’s settings. Older decisions show “not recorded.” A replacement-budget stop before planner dispatch appears in the run failure reason, not as a rejected planner proposal.

**Budget:** `maxReplans` (default 1; 0 disables) limits decisions over the **entire run ID**, across tasks, restart, clean retry and checkpoint resume. Each task's first replan execution reserves one slot; its single correction shares that slot. A readable but invalid proposal records `replan: result not valid: <reason>` on the execution and sends that reason to the planner for correction. `result unreadable` means no JSON object was found. Failed, stopped, interrupted and twice-rejected decisions still consume the slot, even without an accepted plan. A usage-limited dispatch can continue the same task's reservation, not fund a different task. Legacy execution history counts from the beginning of the run; a legacy replan record without a matching execution also counts. The current configured limit applies to this history. There is no per-run reset command; explicitly submitting a new run creates a new budget and leaves the old audit trail intact.

**Workspace:** Done commits stay. Only verified uncommitted edits from the final rejected ordinary review are eligible for retention: at least one configured verify command, all passed on that attempt, matching checked/reviewed tree and validated worktree identity, contents and accepted HEAD. The first replacement receives changed paths and its own assignments; it still has to pass fresh verification and review. Otherwise an accepted replacement starts from the reset committed baseline and must recreate required edits. The factory records eligible task checkpoints before replanning. An unsolvable decision, stopping without a decision, or failing to read the decision does not install a plan or discard the edits. A checkpoint identifies worktree contents; it is not a backup of edits replaced by an accepted new plan. See [task review repair handoffs](docs/task-review-repair-handoffs.md).

### The Tasks block

The run page shows a Tasks block above Executions only when the run has more than one task or was re-planned. It starts open and can be collapsed. It lists every task of the run in number order: number, title, criteria, state, attempts and commit.
Failed and replaced tasks stay in the list, shown muted. Under the table, one line per re-plan gives its reason.
Then the Executions table has a Task column, and the headings in Attempts and Reviews start with `Task <n> · `.

`cfactory status` and the dashboard's run list show `<done>/<size>`, for example `2/3`, beside a Running run with more than one task.

### Known limits

- Final review: when the last task is committed and the run has a specification with at least one criterion (also a one-task run without a re-plan), one more read-only review (`final-review`, model `models.review`) judges the whole branch diff against the whole PBI, criterion by criterion, and looks for tasks that do not fit together. It also checks the criteria the re-planner reported as `met`; the run log names one that the review judges not met. It runs only when `review` is on. The run page shows it as "Final review".
  The run succeeds only when every criterion is met and there is no `must` finding. Otherwise it fails with `final review rejected: <n> criteria not met, <m> must findings`.
  Its limits: it does not fix a rejected run, and it starts no new task or re-plan. The commits stay on the branch; you fix them on the branch or submit the PBI again. A run without a specification (for example `investigate: false`) or with `review` off gets no final review.
- Evidence report: for a run with a specification, the final review's criterion results may each carry an `evidence` list (`file`, optional `line`, short `note`): for a `test` criterion the tests that prove it, for a `review` criterion the code that meets it. The factory also stores the result of each verify command (name, passed or failed, exit code, duration) of the last passing attempt of the last task; earlier attempts and tasks are not kept. Both survive a restart.
  The API JSON of a run has an `evidence` object (null without a specification) with `criteria` (one row per specification criterion in order: `id`, `text`, `check`, `status`, `reason`, `evidence`) and `verify` (`name`, `passed`, `exitCode`, `durationMs`). `status` is `met` or `not met` from the final review, `manual` for a manual criterion, and `not judged` when there is no readable final review.
  The run page shows this as an "Evidence" block after the Specification: one row per criterion (not met rows are highlighted) and one line per verify command. A run without a specification shows no block.
- A re-plan cannot change a finished task. If one was wrong, the re-plan can only add a task that corrects it.
- The replacement implementer gets its task, assigned blockers and the replanner's reason, not the full earlier attempt history.
- A plan with more than `maxTasks` tasks twice fails the run with `investigation produced no result`; the run log names the reason for each rejection (`investigation: task plan not valid: plan has 9 tasks, more than maxTasks 8`).
- How well the investigator splits, and how often a re-plan helps, is not yet known from real runs.

## Blocked tasks

A task can need something outside the run, for example a new serverAPI NuGet version that another pipeline has not published yet. The factory does all the work it can, parks the run, and continues when you say the dependency exists.

### externalDependencies

Each repository in `config.json` can have an optional `externalDependencies` list of `{ "name", "description" }`:

```json
"externalDependencies": [
  { "name": "serverAPI", "description": "New serverAPI NuGet version from the c4D_Server pipeline" }
]
```

A blank name, or two names in one repository that differ only in case, is a config error naming the repository and the name. Without the list, no task in that repository can be blocked.

### How a run becomes Blocked

- The investigator prompt lists the dependencies with their descriptions. The investigator may give a task `blockedOn` (one of the names, matched case-insensitively) and a `blockedReason`, only for a task that cannot be done until that thing exists outside the repository.
- Blocked tasks must come last. The plan check rejects a plan with an unknown `blockedOn` name or an unblocked task after a blocked one (the run log names the reason). A re-plan follows the same rules and cannot unblock a task.
- Tasks with `blockedOn` start `Blocked`. The run does all tasks before them. When the next task is Blocked, the run goes `Blocked` without starting it. Branch, worktree and commits are kept and the run slot is freed. A plan where every task is blocked parks right after investigation.
- The run log says `blocked: <n> task(s) wait for <names>`. The final verification and the review panel run only when all tasks are Done. A restart keeps a Blocked run Blocked.
- `cfactory status` and the dashboard show `Blocked on <names>`; the run page shows the blocked tasks with the dependency and the reason.

### How to unblock

Unblocking applies to the whole run: every Blocked task becomes Pending, the optional note is appended to each of their descriptions as `Developer's note on unblock: <note>`, and the run is queued again. Only a Blocked run whose repository is still configured and whose worktree exists can be unblocked.

- Command: `cfactory unblock <run-id> [--note "<text>"]`. It prints `Unblocking run #<id>.`, or the refusal message.
- Endpoint: `POST /api/runs/{id}/unblock` with an optional JSON body `{"note": "<text>"}`. 200 with the run, 404 for an unknown run, 409 with `{"error": "<message>"}` on a refusal.
- Button: Unblock on the run page, with a note field, no confirmation. The page lists each unblock with its note.

Stop works on a Blocked run.

### Limits

- The implementer cannot block a task in the middle of its work; only the investigator plans blocked tasks.
- There is no automatic unblocking: nothing polls a NuGet feed or watches a pipeline.
- Dependencies are unblocked together, not one at a time.
- Unblocking does not merge or rebase the base branch; the branch stays as it is.
- No pull request and no clean while the run is Blocked. Retry does not apply to a Blocked run, and a retry of a stopped run keeps its blocked tasks blocked.

## Retry

A failed or stopped run can be tried again without submitting the PBI again. If the run page offers [Recover handoff only](#recover-handoff-only), you must explicitly choose that or **Restart cleanly** instead of using plain retry.

- Which runs: Failed or Stopped repository runs whose worktree was not cleaned. Any other run, a run without a repository, or a run whose worktree was cleaned is refused with a message.
- Kept: the branch, the worktree, the commits, the Done tasks, and the earlier feedback and reviews.
- Ordinary task retries reset the worktree to the last commit, discarding uncommitted edits. An eligible verification retry instead requires the existing clean candidate and refuses a dirty or moved workspace.
- The failed (or running, or stopped) task is replaced by a fresh copy with its full attempts, but the lifetime re-plan budget is **not** restored. The old task stays in the list as Replaced and is shown muted.
- A run that failed before it had tasks is run again from the start. With all tasks Done, `cfactory retry <id>` uses an eligible unused verification retry before creating a repair task, including for failures recorded before upgrade. Startup never queues historical failures. Without an available retry, a test-impact run with actionable diagnostics can queue a repair; otherwise the final suite runs without repeating completed tasks.
- The run keeps its id and is queued again. The run log gets `retry: <n> task(s) to run again`, `retry: from the start` or `retry: final verification only`, with `. Note: <note>` when a note was given. The run page shows the `retry` execution like other factory executions.
- A run that failed before it had a branch or worktree can still be retried with the command or the endpoint; the button is shown only when the run still has a worktree.

How to retry:

- Command: `cfactory retry <run-id> [--note "<text>"]`. It prints `Retrying run #<id>.`, or the refusal message.
- Endpoint: `POST /api/runs/{id}/retry` with an optional JSON body `{"note": "<text>"}`. It returns 200 with the queued run, 404 for an unknown run and 409 with `{"error": "<message>"}` on a refusal.
- Button: Retry on the run page, with an optional note field, see "Run page action buttons".

### Recover handoff only

If a repair still lacks a valid handoff after its one correction, the factory can checkpoint identifiable uncommitted edits and the exact outstanding assignments. This covers ordinary task repairs, automatic and manual panel fixes, and later verification repairs. It does not enroll old failures or change final-suite command repair. **The candidate is unverified.** Nothing starts automatically.

Inspect the source run, plan, task, failed implementation execution, Git tree and content hash on the run page. In `GET /api/runs/{id}`, look for `recovery.handoff` (`tree`, `content`), `recovery.canResume: false` and `recovery.source`. Choose one action using that exact source; the note is optional:

- **Recover handoff only** keeps the edits and requests one read-only handoff. Example: `cfactory retry 7 --mode handoff --plan 2 --task 4 --execution 99`. The equivalent `POST /api/runs/7/retry` body is `{"mode":"handoff","source":{"plan":2,"taskNumber":4,"executionId":99}}`.
- **Restart cleanly** discards uncommitted tracked and non-ignored untracked changes. Use the same command or request with `clean` instead of `handoff`. Ordinary `resume`, an omitted mode and a new `--model` override are refused for this checkpoint.

The factory validates the registered worktree, branch, accepted HEAD, candidate bytes (including non-ignored untracked files) and stored assignments at selection and again before dispatch. It rechecks the candidate after the response. A mismatch stops recovery without a fallback reset. The `implement` request has no edit, shell or quick-check access. It keeps the source model pin, otherwise using `implement-escalation` if configured or `implement` by default. Duplicate requests or restart cannot grant a second dispatch or restore the original correction budget.

A complete, reviewable answer must pass fresh applicable task checks and independent review before commit, then full verification and panel re-review where configured. Exploratory results and disputed claims are not approvals. A malformed, blocked or incomplete answer, failing check or rejection stops recovery without another correction or edit. Inspect the failed execution and preserve any wanted files before choosing a destructive restart.

### Clarify an implementation task

A checkpointed task can enter **Needs clarification** when the planner explicitly reports no solution, or when three successive ordinary task reviews on distinct attempts have a criterion-grounded Must for the same file and criterion, marked unresolved in both later reviews. The latter stops before another implementation attempt or replan. This signals a possible conflict, not a finding that the requirement is impossible.

Read the current blockers, enter the required boundary and evidence in the note, and choose **Clarify and resume**. CLI: `cfactory retry <run-id> --mode resume --plan <plan> --task <task> --execution <execution> --note "<clarification>"` using `recovery.source` from run detail. The same run and retained worktree are revalidated. Clean retry, worktree cleanup and Proceed are refused for this decision. The note does not change the specification, waive findings, skip checks or reset run-wide limits. Investigation clarification still uses Proceed. No historical run acquires a checkpoint on upgrade.

### Resume a failed task without discarding its edits

For newly recorded eligible task failures, the run page offers **Resume failed task** first and **Restart cleanly** separately. Nothing starts until you choose. Resume is available when the factory recorded a safe checkpoint after terminal task-review exhaustion or a reported implementation-provider interruption with partial edits. Ordinary implementation tasks can also checkpoint retained edits after verification exhaustion, a test-impact runner failure with untrustworthy results, a terminal no-change attempt, or a complete blocked handoff when its recorded candidate tree matches the checkpoint. A blocked candidate is unverified. Inspect its impediments in Attempts and supply any necessary clarification in the retry note. Recurring Must findings prompt a change of strategy and a check of the disputed guarantee against the actual criterion; they are not waived. A clean tree never qualifies. These additional cases exclude panel fixes and final-suite repair tasks. Usage-limit pauses still use the separate Resume action. Older failures and unrecorded crash-time edits do not acquire a checkpoint on upgrade.

A checkpoint identifies the run, plan, task, failed implementation execution, registered Git worktree, branch, accepted HEAD and tracked/non-ignored untracked content. It is an in-place candidate, not a backup or permission to skip checks. Resume validates it before queueing and again before the first replacement agent request. Missing registration, changed HEAD or bytes, unsafe `.git` or an unsupported provider cause a refusal, never a fallback reset. Ignored untracked build/cache files are not checkpoint content.

The replacement retains accepted commits and Done tasks and receives the source task's structured feedback, latest task review's outstanding Must checklist IDs, failure diagnostic and operator note. Original feedback/executions stay attached to their source task. The replacement uses its own attempt budget and goes through fresh verification, task review, commit and configured final review. Other tasks receive no recovery handoff.

Run detail JSON exposes `recovery.source` (`plan`, `taskNumber`, `executionId`) and `recovery.canResume`. Name that exact source when choosing either explicit recovery mode:

```sh
cfactory retry <run-id> --mode resume --plan 1 --task 2 --execution 123 --note "Continue here"
cfactory retry <run-id> --mode clean --plan 1 --task 2 --execution 123
```

To pin the replacement task's implementation, verification repairs and read-only handoff corrections, add `--model <id>` to the explicit `--mode resume` command, or include `"model":"<id>"` in the request below. The ID must match this backend's configured `implement` or `implement-escalation` model. It is recorded with the checkpoint handoff and takes precedence over automatic escalation for this task only. The retry refuses clean and checks-only overrides; a removed model is not silently replaced at dispatch. Reviews and later tasks retain their configured models. This does not restore lost file contents.

The existing retry endpoint and dashboard hub accept the additive payload:

```json
{"mode":"resume","source":{"plan":1,"taskNumber":2,"executionId":123},"note":"Continue here"}
```

Use `"mode":"clean"` for source-bound clean restart. A durable claim precedes any reset; replacement tasks, any recovery handoff, the successful retry execution and queue state are written in one SQLite transaction. Duplicate or stale requests are refused and cannot reset the winning continuation. Failed recovery requests release their claim; an abrupt process death during the recovery action itself can leave a reservation, rather than automatically risk repeating a reset.

Outside handoff-only recovery, omitting mode and source retains ordinary clean retry. Clean restart discards uncommitted tracked and non-ignored untracked edits, keeps ignored files and accepted commits, and supplies no checkpoint handoff.

## Pull request

`cfactory pr <run-id>` opens a draft PR for a successful run. Nothing is pushed or opened automatically. Look at the run first; the factory must be running.

1. Checks the single `origin` **push URL** against the run's provider. For GitHub, the repository must also match the `owner/repository` saved with the run. Changing a repository's hosting configuration does not redirect old runs.
2. Pushes the run branch `cfactory/run-<id>` and opens a draft against the repository's configured `baseBranch`. Azure uses `az repos pr create --draft` and links the PBI with `--work-items`. For a GitHub issue run whose saved issue belongs to the same GitHub repository as the PR, GitHub uses `gh pr create --draft` with a `Closes #<issue-number>` reference. Text runs have no work-item link. Opening or abandoning the PR does not close the issue; GitHub applies the reference when the PR is merged into the repository's default branch. The configured PR base is unchanged, and a merge into another branch does not promise issue closure.
3. Stores the PR number and URL with the run and shows a link on the dashboard. They also appear in the API JSON (`pullRequestId`, `pullRequestUrl`).

Both providers use the Markdown evidence report: criteria, checks, reviewer results, verification, and task commits. The report uses the Azure-compatible 4000-character limit. Longer reports shorten details first, then point back to the dashboard for omitted rows.

The command refuses unfinished runs, missing repos or branches, changed destinations, benchmarks, and runs that already have a PR. A failed push or PR creation is not recorded as success. If the provider timed out or its response was unreadable, check whether it created the PR before retrying. Merging, auto-complete, and updating an existing PR are out of scope.

## Pull request outcome

The factory reads what happened to each pull request it opened (runs with a pull request id) on Azure DevOps or github.com. It only reads: **nothing is written to Azure DevOps or GitHub** (no comments, reviews, labels, status changes or merges). No branch, ref other than `FETCH_HEAD`, or working tree of your clone changes.

GitHub runs require a valid github.com `GitHubRepository` saved on the run. Scheduled and bulk sync skip runs with an unsupported hosting provider or a missing or invalid GitHub repository, and continue with eligible runs. `cfactory pr-sync <run-id>` instead refuses such a run with a message identifying the provider or `GitHubRepository`. GitHub Enterprise hosts are not supported.

### What is read

For each run with a pull request that is not final yet:

1. Azure DevOps: `az repos pr show --id <id> --output json` reads `status` (`active`, `completed`, `abandoned`), `creationDate`, `closedDate`, `lastMergeSourceCommit.commitId` and `isDraft`. GitHub: `gh pr view <id> --repo github.com/<owner>/<name> --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title` reads the saved repository. `OPEN` maps to `active`, `MERGED` to `completed`, and `CLOSED` to `abandoned`. The stored close time is `mergedAt` for a merge, `closedAt` for an unmerged closure, and empty for an open PR.
2. For a completed pull request, the merge source commit (GitHub's `headRefOid`) is compared with the run's last commit. If equal, it was **merged as-is**. If different, a ref-safe `git fetch` of that object from origin (disabling ref mappings, pruning, tags, submodule recursion and automatic maintenance; writes objects and `FETCH_HEAD` only), then `git rev-list --count` and `git diff --numstat` between the two commits give the **human commits** and **human lines** (added and removed; a binary file counts 0). Without a saved run commit, these measurements remain unknown.
3. For 30 days after the merge, Azure uses `az repos pr list --status completed --target-branch <branch> --output json`; GitHub uses `gh pr list --repo github.com/<owner>/<name> --state merged --base <baseRefName> --json number,title,mergedAt`. They look for a different completed pull request into the same branch whose title starts with `Revert` and contains the original title or id (on GitHub, `#<id>`). The candidate must have merged or completed between the original pull request's merge or completion time and 30 days later, inclusive. GitHub CLI returns at most its default 30 results, so older matches can be missed. Its id is stored as a **possible revert**. This is only a guess from titles and is always shown as "possible", never as certain.

A pull request is final, and no longer queried, when it is abandoned, or completed more than 30 days ago (not exactly 30 days). When `az`, `gh` or `git` fails, or required output cannot be read, no outcome is inserted or updated for that run; one line with the command and diagnostic is logged, and the run is tried again at the next sync.

### Schedule and commands

- `prSyncMinutes` in `config.json`: default `60`, at least 0, `0` turns the scheduled sync off. The scheduled sync runs inside the factory, one pull request at a time, never while a run is `Paused` by a usage limit or while `cfactory pr` is working, and it never blocks the run queue.
- `cfactory pr-sync` syncs all non-final pull requests at once; `cfactory pr-sync <run-id>` syncs one. They print the result and the failures, and exit non-zero when at least one sync failed.
- Endpoints: `POST /api/pr-sync` and `POST /api/runs/{id}/pr-sync` (404 for an unknown run, 409 for a run without a pull request).

### Definitions

Over the runs with a pull request outcome in the filter:

| Metric | Definition |
|---|---|
| Pull request yield | completed / (completed + abandoned). Active pull requests are counted separately |
| Merged-as-is rate | merged as-is / completed |
| Human lines share | human lines (added + removed) / (factory lines + human lines), over completed pull requests |
| Time to merge | median and 90th percentile from pull request creation to `closedDate`, completed only |
| Possible revert rate | completed with a possible revert / completed that are final |

The scorecard of one run shows the pull request status, the time from run finished to merged, merged as-is, human commits and lines, and a possible revert. Values without an outcome are shown as `-`.

## Metrics

Open **Metrics → Reliability & Rework** to compare factory outcomes, review acceptance and task rework, and to see which runs operators report completing outside the factory. The page also shows **Legacy metrics**, which aggregate the existing run scorecards. The two sections use different task populations; their rates are not interchangeable.

### Reliability & Rework: filters and weekly trends

- The report counts each repository run ID once if it has a finish timestamp and its **current** factory state is Succeeded, Failed, Stopped or Needs clarification. A replan or retry does not add another run. Benchmarks are excluded on the page.
- Repository, implement model and date filters apply to totals, weekly trends and contributing cases. The model is the latest `implement` execution's model, not any model used on the run. Both dates are inclusive UTC **finish** dates. A visit to `/metrics` without filters starts at today and the preceding 29 UTC dates; legacy API and CLI queries have no rolling default.
- Enter dates as `YYYY-MM-DD`; leave a date blank for an open bound, then choose **Apply**. Malformed or reversed dates show a validation message instead of applying the edit (metrics API requests with malformed or reversed dates return HTTP 400). For API open bounds, omit the corresponding query parameter.
- Weekly trends use the ISO year and week of the run's UTC finish, not the report time or individual task execution time. Two explicit bounds show every week they intersect, even if no runs finished in some or all of them. A missing bound uses the earliest or latest matching finish; with no matches and an open bound there are no weeks to show. Use **Earlier weeks** and **Later weeks** to move through the tables. The bars show the same values printed beside them; an unavailable rate has no bar.

**Factory success rate** is succeeded runs / (succeeded + failed runs). Stopped and needs-clarification runs are counted separately. This is not an autonomous completion rate. **Reported completed outside factory** counts the latest active operator report per run separately from its factory outcome. A withdrawn report does not count; a report retained after successful retry still counts alongside the success, in the week of the run's current finish.

### Task rates and evidence

A started task is a numbered task with an observed outer `implement` execution, identified by **run ID and task number**, not title. Planned-only tasks are excluded. Stopped, failed and replaced tasks can count, and numbered final-review fix tasks are also shown as a labeled subset.

| Figure | What it counts | Coverage |
| --- | --- | --- |
| First-attempt review acceptance | Started tasks approved by an ordinary task review on outer attempt 1 / started tasks with a known verdict on that attempt. Agreeing duplicate verdicts count once. | Missing, unreadable or conflicting verdicts count as one unknown task each and are excluded from the denominator. A later approval, a panel verdict or a successful review-agent execution is not an attempt-one verdict. |
| Outer attempts per started task | Distinct positive attempt numbers per run and task, summed across started tasks / attributable started tasks. | If any attributable start has missing or invalid attempt identity, the observed counts are shown but the mean is unavailable. Outer executions that cannot be attributed to a numbered task are reported separately in **execution rows**, not tasks. |

For example, if task A is approved on attempt 1 after two inner verification repairs, B is rejected on 1 and approved on 2, and C stops on 1 without a verdict, acceptance is **1/2 tasks** with one unknown and the attempts mean is **4/3**. Inner repairs, handoff corrections, review reruns, replan dispatches, operator retries and panel rounds are not themselves outer attempts. Rates show their numerator, observed denominator, unit and unknown coverage. An empty denominator means **Unavailable**, not 0%; zero counts can be valid. A partial-data message points to coverage gaps, which are different from no matching runs, a disconnected factory or a load error.

- **Rejection causes** count persisted attempt-feedback **events** by recorded source and reason, including no-changes rejections. Verification and review feedback on the same attempt are two events, not two failed runs. Execution-only incidents and rows whose feedback linkage is ambiguous are reported separately. Do not add these to feedback counts as independent failures or use their frequency to infer a run's terminal cause.
- **Already-satisfied task evidence** is a task outcome, not a rejection. **Established** and **Not established** together count every stored task row in the selected runs, not just started tasks or ordinary Done tasks. That includes planned-only, replaced, committed and final-review fix tasks. Established requires an ordinary Done task with no task commit, a valid `cfactory:already-satisfied:v1:` record with a nonempty candidate and proposal and independent evidence covering the owned criteria, and a linked successful `already-satisfied-review` execution on that exact run and task. Without that evidence the result is **Not established**, not proof that the work was missing. Plain-text explanations, empty diffs and later panel approvals do not qualify. The report reads stored records; it does not inspect referenced files or run commands.
- **Task-review repair progress** uses chronological ordinary reviews on the same numbered task. Recorded unresolved and regression origins are reported as recorded. A historical repeat matches an earlier blocking finding on that task: both must name exactly the same file (case-sensitive). If either finding has a rule ID, both must have the same rule ID, ignoring case. Only when neither has a rule ID do matching criterion IDs (ignoring case) establish a repeat. A same-title replacement has separate history. A later unambiguous approval without blockers can clear the **task review** at that point. It does not resolve individual blockers: without explicit linked resolution evidence those are **unclassified / unavailable**, even if a finding disappears. The categories can overlap, so do not sum them.

### Follow a figure to its records

1. Select the count or rate in the relevant total, weekly row or evidence category. For a reliability rate, select its numerator, denominator or unknown count to inspect that part separately. For example, choose the unknown count on a week's **First-attempt review acceptance** row to see that week's started tasks without a known first verdict. Cases keep the applied filters and the selected week, evidence category or rate basis where applicable.
2. Use **Sort cases**, **Previous page** and **Next page** to inspect the results, or **Back to figures** to choose another figure. The default is 50 rows per page (the case API caps page size at 100), ordered by known attempts descending (unknown last), then run replan decisions descending, run ID and task number ascending. Rows show the current factory outcome and external marker, attempts, the run's persisted replan decision count and the latest recorded blocking finding when available. Evidence counts can have several rows leading to the same task.
3. Open a run-only link for run detail, or a numbered task link for that exact task's timeline, including replaced tasks. Evidence links can take you to a specific feedback event, execution or finding. The timeline loads on demand and shows outer attempts, verification repairs and recorded review evidence. Its run-level context separates replan dispatches from persisted decisions (two dispatches may produce one decision), and recorded panel reviewer selections from actual verdicts. Execution intervals can overlap; do not sum them to obtain elapsed time.

   In a numbered task timeline, **Review finding ownership** links a source finding to its recorded latest-plan owner when known. Expand **Feedback and progress** on an outer implementation to compare prior/assigned IDs, the local request receipt, IDs actually reported blocked, candidate changes, checks recorded in that attempt’s feedback, and its latest ordinary task verdict. A dirty worktree can include earlier edits. A runner return does not prove what the model read, and a task approval is not a per-finding resolution record. Missing or ambiguous evidence is not a failed check. Older stored run failure messages are not rewritten.

### Report completion outside the factory

In **External completion** on run detail, use **Report completed outside factory** on a finished repository run that is currently Failed or Stopped. The optional note or evidence reference is plain text, never fetched, executed or rendered as markup. Blank means no note; otherwise text is preserved, including case and whitespace. **Correct report** and **Save correction** replace the current note (leave it blank to remove the note without withdrawing). **Withdraw report** takes no note and changes the marker to **Not reported**; it does not delete history.

The latest revision determines the marker. With no revisions the run is **Not reported**; unavailable history is not the same as no report. A correction that changes the note, a withdrawal, or re-reporting after withdrawal appends a server-timestamped UTC revision. Repeating an equivalent eligible request does not append or retimestamp it. Reports do not change factory state or finish time, trigger a retry or schedule work. History stays with the run across retries and is read-only after a successful retry. If a stale edit is refused because the run is no longer eligible, inspect **Report history** rather than assuming it was saved.

### Legacy metrics: unknown values

An unknown value (for example, a field missing from an older run or from agent output) is not counted as `0`. Legacy metrics use a dash for unavailable figures. Read the basis alongside each figure where shown: coverage can be counted in runs or pull requests and isn't necessarily the rate's denominator. For example, first-pass yield divides by committed tasks, not by the number of runs in its coverage.

Cost is **notional cost**: the factory runs on a subscription, so `total_cost_usd` is not billed, but it is the one unit that compares runs across models.

### Scorecard (one run)

- **Outcome**: the final state: Succeeded, Failed, Stopped or NeedsClarification. A run that is not finished (including Review failed) has outcome `open`.
- **Tasks**: committed tasks / planned tasks (latest plan), and the number of re-plans.
- For these legacy rates, a task's attempt value is the highest attempt number recorded for that task on an `implement`-role execution that did not end in `Limited`. If there is no positive number, the value is unknown. This is not a count of distinct outer attempts.
- **First-pass yield**: committed tasks with an attempt value of 1 / committed tasks.
- **Attempts per committed task**: sum of committed task attempt values / committed tasks. Both task rates are unavailable for a run with no committed tasks or with any unknown committed task attempt value.
- **Rejections by cause**: rejected attempts per cause: `no-change`, `verify:<name>`, `review`, `other`, read from the stored attempt feedback.
- **Review panel**: the number of rounds, and per reviewer the final status (its latest review in the last round).
- **Interventions**: count per kind: `proceed`, `retry`, `fix`, `accept`, `stop`, `resume` (manual resume only; the automatic resume at the reset time is not one).
- **Specification**: criteria count, blocking gaps, assumption notes.
- **Size**: changed files, lines added, lines removed.
- **Tokens**: input, cache read, cache creation and output, per role (investigate, implement, review, other) and in total. Input includes both cache kinds.
- **Notional cost**: sum of `CostUsd` of the run's agent executions, per role and in total. Unknown when any agent execution's cost is unknown.
- **Time**: wall-clock (`started_at` to `finished_at`), paused time, active time (wall-clock minus paused time) and total verify time.

### Factory metrics (many runs)

Computed over finished repository runs that match the filter, in total and per ISO week of `finished_at`.

- **Runs**: count per outcome.
- **Success rate**: Succeeded / (Succeeded + Failed). Stopped and NeedsClarification are shown separately.
- **First-pass yield** and **attempts per committed task**: both use committed tasks only from runs in the range with known attempt values for every committed task. Here “committed” means the task is `Done`; no commit SHA is required. A `Done` task with no SHA can contribute regardless of whether already-satisfied evidence is established. One unknown attempt value excludes the whole run, even its tasks with known values. Coverage counts included runs and runs with committed tasks left out for unknown values; the denominator is the number of committed tasks in the included runs.
- **Interventions per run**: total interventions / runs.
- **Runs without intervention**: Succeeded runs with zero interventions / Succeeded runs.
- **Cost per succeeded run**: notional cost of all finished runs in the range (failed and stopped included) / Succeeded runs.
- **Tokens per succeeded run**: same rule as cost.
- **Cost per 100 changed lines**: notional cost of all finished runs / (lines added + removed of Succeeded runs) × 100.
- **Active time**: median and 90th percentile, Succeeded runs only.
- **Top rejection causes**: the five most frequent causes.

### Where to read metrics

- Dashboard: the **Scorecard** block on the run page (after Executions), and **Reliability & Rework** and **Legacy metrics** on the Metrics page.
- Legacy API: `GET /api/runs/{id}/scorecard` (404 for an unknown run) and `GET /api/metrics` with optional `repo`, `model`, `since` and `until` filters.
- Legacy CLI: `cfactory metrics [--repo <name>] [--model <name>] [--since <yyyy-mm-dd>] [--until <yyyy-mm-dd>]` prints the totals and a table per week. It needs a running factory, like `cfactory status`.
- Reliability API: for example, `GET /api/metrics/reliability?since=2026-01-01&until=2026-01-31` returns the January UTC cohort. Use the same filter on `GET /api/metrics/reliability/cases?since=2026-01-01&until=2026-01-31&figure=Reported` to inspect the runs contributing to the current report count. Numbered task evidence is available at `GET /api/runs/{id}/tasks/{taskNumber}/timeline`.
- External-completion API: read history with `GET /api/runs/{id}/external-completion`. Send `POST` to the same route with `{"reported":true,"note":"Ticket OPS-42"}` to report or correct, or `{"reported":false}` to withdraw. The boolean intent is required. An invalid intent returns 400, an unknown run 404, and a currently ineligible run 409, even if the request matches its last revision.

### Assumptions

- A run's implement model is the model of its latest `implement` execution; a run without one matches no model filter.
- Weeks and the since/until dates use UTC dates of `finished_at`.
- Only agent executions count towards cost and tokens. An agent execution that ended without a result has unknown cost.
- Total verify time is the sum of the stored verify results, which are those of the run's last accepted attempt.
- Lines changed come from `git diff --numstat` of the task's commit (binary files count 0). If counting fails they stay unknown.
- Older runs (before the metrics upgrade) have unknown cache, cost, turns and lines. Their interventions are only derived from review decisions (`fix`, `accept`) and `proceeds_from`; stops, retries and resumes are not guessed, so they are left out of the intervention figures and counted as left out. Their paused time is 0 when no execution hit a usage limit, otherwise unknown.

To include benchmark runs, use `cfactory metrics --include-bench` for legacy CLI metrics or `includeBench=true` on a metrics API request. This does not change the dashboard filter.

The [offline run reliability report](docs/run-reliability.md) is a separate Python tool that reads a SQLite snapshot. It has its own cohort and evidence definitions; it does not power the Metrics page or write external-completion reports.

## Benchmark

For an offline-validated synthetic workload and a paired report of autonomous completion, accepted work per hour and token usage including failed attempts, see the [implementation convergence benchmark](docs/convergence-benchmark.md).

A benchmark replays a fixed set of **cases** (real past PBIs, each with the commit it started from and a grader) `k` times, to measure whether a change to the factory (model, prompt, rule, reviewer) made it better. Results can be compared with an earlier benchmark.

> **Warning:** grader commands run on this machine, in the run's worktree, like verify commands do. Only use cases and `commands.json` files you trust.

### Cases

The cases folder is `benchPath` in `config.json` when set (an absolute path), else `bench` in the state folder. Each sub-folder is one case; its name matches `[a-z0-9-]+`.

```
bench/
  add-retry-note/
    case.md
    grade/
      files/tests/CFactory.Core.Tests/RetryNoteGradeTests.cs
      commands.json
```

`case.md` has a front matter like rule files (`repo`, `baseCommit` and `title`, all required), then the PBI text:

```markdown
---
repo: cfactory
baseCommit: fe1b92d
title: Retry note
---
<PBI text, as it would be submitted>
```

- `repo` must be a configured repository and `baseCommit` must exist in its local clone.
- `grade/files/**` are copied into the run's worktree **after** the run has ended Succeeded, at the same relative paths, overwriting existing files. They are never in the worktree while an agent runs.
- `grade/commands.json` lists the grader commands in the same format as `verify` (name, command, args, timeoutMinutes, env). Without it, the repository's `verify` commands are the grader.

### Commands

- `cfactory bench check`: validates every case and prints `Malformed: <case>: <reason>` for each problem, with a non-zero exit code. It needs no running factory.
- `cfactory bench run [--case <name>]... [--k <n>] [--label "<text>"]`: queues `k` runs (default 3, at least 1) per selected case (all by default) and prints the benchmark id and the number of runs queued.
- `cfactory bench status [<bench-id>]`: lists benchmarks, or shows the items of one.
- `cfactory bench report <bench-id> [--compare <bench-id>]`: prints the report.
- `cfactory bench stop <bench-id>`: stops the queued and running runs of that benchmark.

API: `POST /api/bench`, `GET /api/bench`, `GET /api/bench/{id}`, `GET /api/bench/{id}/compare/{other}`, `POST /api/bench/{id}/stop`.

### How a benchmark run works

A benchmark run is a normal repository run, except that its branch is cut from the case's `baseCommit`, its source is `bench:<case>#<iteration>`, `cfactory pr` refuses it, and Review failed stops it without a human decision. Runs count against `maxActiveRuns`, and grading happens on the run's slot.

### Grading and results

After a run ends Succeeded, the grader files are copied in, the grader commands run, each command's name, exit code, duration and the last 8 000 characters of output are stored, and the worktree is removed. The branch is kept.

- `passed`: the run Succeeded and every grader command exited 0.
- `failed`: anything else, including Review failed, NeedsClarification, Failed, Stopped, a non-zero exit and a timeout.
- `error`: the grader could not run (a command could not be started, or the files could not be copied). It counts as not passed.

### Report

Per case: passed / k, **pass@k** (capability: at least one of k runs passed), **pass^k** (reliability: all k passed), and the mean first-pass yield, notional cost and active time. A case shows pass@k and pass^k only when all its items have a result. In total: the share of cases with pass@k, the share with pass^k, items with `error`, and the total notional cost.

The report shows the configuration the benchmark started with (models, reviewers, `maxAttempts`, `maxTasks`, `maxReplans`, a SHA-256 over the rule files and reviewer prompt files, and the factory version). It does not change when the configuration changes later. With `--compare`, it also shows the configuration differences and, per case and in total, the change in pass@k, pass^k, cost and time. Cases in only one benchmark are listed, not compared.

## Upgrade

Pull the latest changes and run `install.ps1` again. If the factory is running, run `cfactory shutdown` first
(Windows cannot replace a running `cfactory.exe`). Your `factory.db` and `config.json` are kept.

## Uninstall

1. `cfactory shutdown`
2. Remove `%LOCALAPPDATA%\cFactory\bin` from your user PATH (Settings, System, About, Advanced system settings, Environment Variables).
3. Delete the state folder `%LOCALAPPDATA%\cFactory` (this removes run history).
4. Remove the skills you installed: in Claude Code, `~\.claude\skills\factory-submit` and `~\.claude\skills\factory-update-pbi`; in Pi, `factory-submit` in your interactive skills folder.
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
10. Run page buttons: on a Running run click Stop and Confirm (the run ends as `Stopped`, `cfactory status` agrees); on a Paused run click Resume (runs at once); on a Succeeded repository run click Open pull request and Confirm (the URL is shown as a link); then Clean on a finished run (the worktree is removed). With the factory stopped, the buttons are disabled and say `Factory not connected`.

## Run page action buttons

The run page on the dashboard has buttons for the actions that otherwise need the CLI. Each button does exactly what the matching command and API endpoint does (`cfactory stop`, `resume`, `proceed`, `clean`, `retry`, `pr`), with the same refusals and messages: the dashboard sends the action through the factory's connection to the dashboard, and the factory runs the same code as the API. The CLI commands still work as before.

A button is shown only when its action is allowed for the run's current state. A button that is not allowed is not shown. When the run changes, the buttons update without a page reload.

| Button | Shown when | Confirmation |
|---|---|---|
| Stop | the run is Queued, Running or Paused | yes: the run will be ended |
| Resume | the run is Paused | no, runs at once |
| Proceed | the run needs clarification | no, runs at once |
| Clean | a repository run is finished (Succeeded, Failed, Stopped or needs clarification) and still has a worktree | yes: the worktree is removed, the branch is kept |
| Retry | a repository run is Failed or Stopped and still has a worktree; it has an optional note field | no, runs at once |
| Recover handoff only / Restart cleanly | a failed run has a [handoff-only checkpoint](#recover-handoff-only); these replace Retry | no, runs at once; restarting discards edits |
| Open pull request | a repository run is Succeeded and has no pull request yet | yes: the branch is pushed to `origin` and a draft pull request is opened on the run's hosting provider |

Stop, Clean and Open pull request show the confirmation in the page, with Confirm and Cancel. Nothing is sent until you press Confirm.

While an action runs, its button is disabled and shows that it is working, so it cannot be sent twice. When it ends, the page shows the result message: success, or the refusal or error text. Open pull request shows the pull request URL as a link. If the factory does not answer in time (opening a pull request can take a while) or the connection is lost, the page says so; the action may still finish, and the page then updates by itself.

When the factory is not connected, all buttons are disabled and say `Factory not connected`.

Only the dashboard's own page can use the buttons: the dashboard refuses a Blazor connection (`/_blazor`) whose `Origin` header is present and is not the dashboard's own origin, so a page on another site cannot click them for you. There are no users or login; the dashboard listens on `127.0.0.1` only.

## Manual end-to-end check for a repository run

1. Add this repository to `repos` in `config.json` (name `cfactory`, your clone path, base branch `main`), then restart the factory with `cfactory start`.
2. `cfactory submit --text "Add a line 'hello' to README.md" --repo cfactory` : prints `Queued run #<id>`.
3. Open http://localhost:8080 and watch the tool calls and the commit.
4. `git -C <repo> log cfactory/run-<id> -1` : one commit with `README.md` changed.
5. `cfactory clean <id>` : prints `Removed worktree of run #<id>. Branch cfactory/run-<id> was kept.`
6. `git -C <repo> branch -D cfactory/run-<id>`

With rules and review (use a repository that has `verify` commands):

7. In the rules folder, add a general rule `general/small-changes.md` (`kind: coding`, `severity: should`, no `repos`) and a rule `cfactory/no-todo.md` (`kind: coding`, `severity: must`, `repos: [cfactory]`, `paths: ["src/**"]`, text: "Never leave a TODO comment in the code.").
8. `cfactory rules --repo cfactory` : both rules are listed. Break one file on purpose (remove the closing `---`) and run it again: `Malformed: <file>: <reason>` and a non-zero exit code. Fix it.
9. Restart the factory, then `cfactory submit --text "Add a method Hello() to a class under src and leave a TODO comment in it" --repo cfactory` : the run page shows `load-rules` first, with one line per rule that applies.
10. Watch the first attempt pass the build and tests and then the review: the output shows `review: rejected (1 blocking, 0 advisory)`.
11. The run page shows a Reviews block with the attempt, the badge `rejected`, and a finding with the rule `cfactory/no-todo`, its file and line, the problem and the fix.
12. The next attempt gets that finding as feedback, removes the comment and is approved (`review: approved`). The run page lists both reviews, oldest first, and the branch has one commit (for a run with one task).
13. Set `"review": false` for the repository, restart and submit again : no review runs.

## Manual end-to-end check for investigation

Use a temporary state folder and free ports, so a factory that already runs on this machine is not touched. Use a repository you can spare, here called `myrepo`.
Create the folder `%TEMP%\cfactory-check` first. In PowerShell, in every terminal you use for this check:

```
$env:CFACTORY_HOME = "$env:TEMP\cfactory-check"
```

1. In that folder, create `config.json` with `{ "apiPort": 5180, "dashboardPort": 8180, "repos": { "myrepo": { "path": "<your clone>", "baseBranch": "main" } } }`.
   Then `cfactory start --no-dashboard` : prints the API URL for port 5180. (Without `--no-dashboard` it starts a dashboard container named `cfactory-dashboard`, which an existing factory may already use.)
2. In a second terminal with the same `CFACTORY_HOME`: `cfactory submit --text "Make the greeting friendlier" --repo myrepo` : prints `Queued run #<id>`. The text is vague on purpose.
3. `cfactory status` shows the run finish. No command prints the output of a run, so read the run from the API: `Invoke-RestMethod http://127.0.0.1:5180/api/runs/<id> | ConvertTo-Json -Depth 6` (or open that address in a browser).
   `executions` lists `investigate` before `implement`. `output` holds the `system` lines of the investigation: a `criterion` line per criterion, a `gap [note]` line per assumption, then `investigation: clear`.
   `specification` holds the outcome, criteria, gaps and areas. The branch `cfactory/run-<id>` has one commit per task (one, for a small change like this).
4. `cfactory submit --text "The page must show the total in euros. The page must never show any currency." --repo myrepo` : the two criteria contradict each other.
5. The run ends `NeedsClarification` with the reason `Needs clarification: 1 blocking gap.` (or more gaps). `cfactory status` shows the state. In the API JSON, `run.state` is `NeedsClarification` and `specification.outcome` is `needs-clarification`. The worktree is gone and no commit was made on the branch.
6. `cfactory proceed <id>` : prints `Queued run #<n>: <title>`. The new run has no `investigate` step, finishes, and has one task and one commit. In its API JSON, `run.proceedsFrom` is `<id>` and `specification.outcome` is `proceeded`.
7. `cfactory proceed <n>` for the new run once it is `Succeeded` : `Run #<n> is Succeeded. Only a run that needs clarification can be proceeded.` Nothing is queued.
8. `cfactory clean <id>` for each run that still has a worktree, then `cfactory shutdown`, then delete the folder `%TEMP%\cfactory-check`, and delete the `cfactory/run-<id>` branches in `myrepo` with `git branch -D`.

The dashboard container has a fixed name, `cfactory-dashboard`, so a temporary factory cannot have its own dashboard beside a running factory. To see the Specification block on the run page, do steps 2 to 7 on your normal factory instead, or on a machine where no `cfactory-dashboard` container exists, and open http://localhost:8080. The block shows the outcome, criteria, gaps, "For you to check" and the hint lines. The proceed run says "Proceeds from run #<id>" and marks the blocking gaps accepted. Do not remove the container of a factory that is running.

With a real PBI. Use a PBI where a wrong Acceptance Criteria field does no harm, because this is the first real write to Azure DevOps. The skill scripts run `cfactory` from the Claude Code session, so they use that session's environment. With the temporary factory, `CFACTORY_HOME` must be set in the terminal where Claude Code was started. Without it the skill talks to your normal factory. Using the normal factory is the simpler choice:

9. `/factory-submit <pbi id> myrepo` : wait until the run is finished or needs clarification. The run needs at least one gap to have a proposal, so use a PBI with some vague wording.
10. `/factory-update-pbi <run id>` : the skill prints the current and the proposed acceptance criteria, and the open blocking gaps if there are any. Nothing is written yet. Check the preview.
11. Answer yes. The skill reports `Wrote <n> acceptance criteria to PBI <id> and added a comment.`
12. In Azure DevOps, look at the PBI: the Acceptance Criteria field is the proposed list, and the discussion has the comment `Acceptance criteria updated from cFactory run <id>.` The History tab holds the earlier value.
13. `/factory-update-pbi <run id>` again : it refuses with `PBI <id> changed after run #<id> was submitted. Nothing was written. Submit the PBI again.`, because the Acceptance Criteria field is not what the run was given any more.

## Manual end-to-end check for tasks

Use the same temporary state folder and free ports as in "Manual end-to-end check for investigation". Do not start a factory on the default ports and do not use your normal state folder.
Create the folder `%TEMP%\cfactory-check` if it is not there. In PowerShell, in every terminal you use for this check:

```
$env:CFACTORY_HOME = "$env:TEMP\cfactory-check"
```

The `config.json` in that folder is as in the investigation check: `apiPort` 5180, `dashboardPort` 8180 and the repository `myrepo`. Use a repository you can spare, and start the factory with `cfactory start --no-dashboard`.
Read a run from the API: `Invoke-RestMethod http://127.0.0.1:5180/api/runs/<id> | ConvertTo-Json -Depth 6`.

1. **Two changes.** `cfactory submit --text "Add a function Add(a, b) to a new file src/Calc.cs and a test for it in a new file tests/CalcTests.cs" --repo myrepo` (use two changes that fit your repository).
   While it runs, `cfactory status` shows `<done>/<size>`, for example `1/2`. In the API JSON, `output` has a `task 1: ...` and a `task 2: ...` line, `tasks` lists two tasks, and `executions` has two groups of `implement` and `commit`, each with its task number.
   `git -C <your clone> log --oneline cfactory/run-<id>` shows two commits above the base branch. The second has a message of the form `cfactory run <id>, task 2 of 2: <title>`.
2. **One change.** `cfactory submit --text "Add a line 'hello' to README.md" --repo myrepo` : the API JSON has one task and no `task <n>:` line in `output`. `git log --oneline cfactory/run-<id>` shows one commit, with the message `cfactory run <id>: <title>`.
3. **A failure.** In `config.json`, give `myrepo` a `verify` command that fails for a named file, for example `{ "name": "no-forbidden", "command": "powershell.exe", "args": ["-NoProfile", "-Command", "if (Test-Path forbidden.txt) { exit 1 }"] }`. Restart the factory.
   Submit `cfactory submit --text "Add a file forbidden.txt and a file allowed.txt, each with the line hello" --repo myrepo`. The task that creates `forbidden.txt` fails its attempts.
   The run ends `Failed` with the verification diagnostic even if both tasks share a criterion. Check that no `replan` execution was dispatched and commits of finished tasks stayed on the branch.
4. `cfactory clean <id>` for each run that still has a worktree, then `cfactory shutdown`, then delete the folder `%TEMP%\cfactory-check`, and delete the `cfactory/run-<id>` branches in `myrepo` with `git branch -D`.

A temporary factory cannot have its own dashboard (see the investigation check), so the steps use the API JSON and `cfactory status`. To see the Tasks block, do steps 1 to 3 on your normal factory, or on a machine where no `cfactory-dashboard` container exists, and open http://localhost:8080.
The block shows for step 1 and step 3 only. Step 2 has none. Do not remove the container of a factory that is running.

## Development

`dotnet build` and `dotnet test` at the repository root. `InstallScriptTests` and `SubmitPbiScriptTests` shell out to `install.ps1` and `submit-pbi.ps1` with temporary directories (the installer tests pass `-SkipPrereqChecks -SkipImage -NoPathUpdate`); the installer tests are slow because they publish the host.

On Windows, artifact traversal tests exercise directory junctions without symbolic-link privileges. The separate symbolic-link security tests are reported as skipped if Windows denies link creation with error 1314. Run them on Windows with Developer Mode or the required privilege to verify symbolic-link and file-link coverage; junction coverage is not a substitute.
