# cFactory — AI Software Factory: Vision and Slice 1 (Infrastructure) Design

Date: 2026-11-24
Status: awaiting approval

## 1. Intent and why

Today a developer implements a PBI in one long interactive Claude Code session.
The only automatic check is that the agent tries to build. The developer spends
most of their time watching the session and checking the result against the
PBI's acceptance criteria, then runs review sessions by hand, then asks Claude
to open a PR. PR review by a second developer is mostly line-by-line code review.

cFactory replaces the middle of that flow. A developer hands a PBI to a local
"factory"; the factory splits it into small tasks, runs each task in a fresh
agent context, has separate agents verify and review each task, retries with
feedback on failure, verifies the whole, writes an evidence report that maps
each acceptance criterion to proof, and opens a PR. Humans still review and
merge the PR, wait for CI, and fill in the Definition of Done. The evidence
report is meant to lift PR review from "read every line" to "check the proof".

This is an internal tool. It will be built in small increments, used early, and
improved based on use — including using the factory on its own code.

## 2. The whole picture (context for later slices — NOT in scope now)

Target code: two Azure DevOps git repos, Windows only.
- `c4D_Server` — C# gRPC server on SQL Server.
- `c4D` — clients and tools, mostly C#, some C++.
- A separate pipeline publishes the serverAPI NuGet (gRPC contract).
- Automatic checks available today: build and unit tests.

Intended pipeline for one PBI, to be built slice by slice:

1. **Intake.** Developer submits a PBI. Factory stores a frozen snapshot with a
   hash. Agents never modify the PBI; the hash is how that is checked.
2. **Investigation.** Before any code: which repo(s) and areas must change, and
   is each acceptance criterion checkable? If not, the run stops as
   "needs clarification" with the gaps listed; a human fixes the PBI or tells
   the factory to proceed anyway.
3. **Specification per repo.** Factory derives one specification per affected
   repo (factory-owned, derived from the read-only PBI).
4. **Task split.** Each specification becomes small implementation tasks.
5. **Per task:** implement in own context and own git worktree → verify
   (build, tests) → review, by different agents in separate contexts. On
   failure the reason goes back to the orchestrator, which starts a new attempt
   with that feedback. Default 3 attempts, then "needs human". Blocked tasks
   are rescheduled. Tasks run sequentially at first; parallel later.
6. **Whole-implementation verify and review.**
7. **Evidence report**, one row per acceptance criterion with proof (tests,
   build output, diff references; later screenshots from a running app). Shown
   on the dashboard.
8. **PR** with the evidence report. Humans review and merge.

Other agreed directions:
- **Rules infrastructure.** Coding rules and review rules as separate files,
  each tagged with what it applies to (repo, path, change type). Investigation
  selects which rules each task agent and reviewer receives. No "everyone reads
  everything" rule file. Mechanism in an early slice, content over time.
- **Cross-repo PBIs.** First handling: do the server specification, park the
  client specification as "blocked: waiting for NuGet". Full handling later.
- **Models.** Different Claude models for different roles, from configuration.
- **Usage limits.** Company Claude subscription; the factory pauses and resumes
  on a usage limit, and the dashboard shows token usage per run.
- **Distribution.** Later move into the organisation's tools repo with a CI
  pipeline on local build agents publishing artifacts.
- **Future:** PBI-to-requirement links; team-wide dashboard view; action
  buttons on the dashboard; evidence feeding the DoD fields.

## 3. Slice 1: infrastructure up and running

### Goals

At the end of slice 1 a developer can:

1. Run `install.ps1` in a clone of this repo and get a working factory and
   dashboard.
2. Run `cfactory start`; the factory process runs on the host.
3. In any Claude Code session type `/factory-submit <pbi-id>`; the PBI appears
   in the dashboard queue and the factory starts it as soon as a slot is free.
4. See on the dashboard (in podman, `http://localhost:8080`): Queue, Active
   runs, Finished, and for a run its status, model, duration, and live agent
   output.
5. See one real headless Claude Code agent run end to end for each submitted
   item, with the model taken from configuration.

### Non-goals for slice 1

No investigation, task splitting, worktrees, verify/review agents, retries,
rules, evidence report, or PR creation. No changes to c4D or c4D_Server. No
dashboard actions (monitor only). No CI or artifact publishing. No team view.

### Anti-goals

- Agents being able to change the PBI snapshot.
- A factory that cannot run when the dashboard is down.
- State that lives inside the podman VM.
- A slice-1 structure that has to be thrown away to add the real pipeline.

### Constraints

- Windows 11 developer machines. Factory and agents run on the host, because
  the target code builds only on Windows with the developer's local toolchain.
- C# / .NET, target `net10.0` (pin with `global.json`). The team maintains
  this in the language they know.
- Dashboard runs in podman (Linux container) for easy upgrade.
- Claude Code CLI, headless (`claude -p`), using the developer's existing
  subscription login. No API keys.
- Local only: bind to localhost; no authentication in slice 1.

### Approaches considered

**A. Factory owns state; dashboard is a viewer — chosen.**
`cfactory.exe` on the host runs the API, the worker that launches agent
processes, and SQLite. The dashboard is a separate ASP.NET app in podman with
no data of its own; it shows what the factory sends it. Two programs to build, but the
factory works with the dashboard down, the dashboard upgrades by replacing the
container, and all state is one file on the host. A team view can be added
later by letting several factories connect to one dashboard.

**B. Dashboard container owns state; factory is a worker.** Shortest path to a
team-wide dashboard, but the factory cannot run without the container and the
state sits inside the podman VM. Rejected.

**C. One program, no container.** Least work, but loses the easy container
upgrade the user asked for and ties dashboard releases to factory releases.
Rejected.

Chosen by the user: A.

### Architecture

```
 Claude Code session                Host (Windows)                     podman
 ┌──────────────────┐   ┌────────────────────────────────────┐   ┌──────────────┐
 │ /factory-submit  │   │ cfactory.exe                       │   │ Dashboard    │
 │  fetch PBI (az)  │──▶│  CLI: start|submit|status|stop     │   │ ASP.NET      │
 │  cfactory submit │   │  ── HTTP API (127.0.0.1:5080)      │   │ Blazor Server│
 └──────────────────┘   │  Dashboard link (outbound SignalR)─│──▶│ :8080        │
                        │  Scheduler (queue → slots)         │   │              │
                        │  Agent runner ─▶ claude -p (child) │   └──────────────┘
                        │  SQLite  %LOCALAPPDATA%\cFactory   │
                        └────────────────────────────────────┘
```

Decided by the user:
- Factory per developer on the host; dashboard in podman; approach A.
- C# / .NET.
- SQLite for local state.
- Submission through a Claude Code skill; dashboard shows a queue of planned
  implementations and a list of active runs.
- Install by cloning the repo and running a script.

My calls (open to correction):
- **Dashboard never touches the SQLite file.** Podman on Windows runs in a
  WSL2 VM, and SQLite locking across that file mount is unreliable.
- **The factory connects out to the dashboard, not the other way round.** The
  factory API listens on `127.0.0.1` only (used by the `cfactory` commands).
  A container cannot reach host loopback under podman's default WSL2
  networking, and widening the bind would expose an unauthenticated API with
  `submit`, `stop`, and `shutdown` to the network. Instead the dashboard
  publishes its port to `localhost:8080`, and the factory keeps one outbound
  two-way connection (SignalR) to it: it sends the current state on connect,
  pushes every change, and answers the dashboard's requests for detail (for
  example a run's output) over the same connection. The dashboard holds state
  in memory only. No firewall rule, no admin rights, no `.wslconfig` change,
  no authentication needed. The factory retries the connection in the
  background and works normally while the dashboard is down. Later, several
  factories connecting to one dashboard gives the team view.
  First build step is a short check that host → `localhost:8080` → container
  works on this podman setup.
- **The skill fetches the PBI, not the factory.** The skill, running in the
  developer's Claude session, fetches title, description, and acceptance
  criteria from Azure DevOps (same way the existing `fetch-pbi` skill does, via
  `az`), then calls `cfactory submit` with the id and the snapshot. Slice 1
  therefore needs no DevOps code in the factory. `cfactory submit --text "..."`
  also exists for ad-hoc and test submissions.
- **Snapshot is immutable.** Stored once with a SHA-256 hash; the API has no
  operation that updates it.
- **One active run at a time** by default (`maxActiveRuns`, configurable).
- **Dashboard is monitor-only**; all actions go through the `cfactory` command.
- **Blazor Server** for the dashboard (C# only, live updates built in).
- **Slice-1 "pipeline" is one stage**: a single agent run whose prompt asks the
  model to summarise the submitted PBI snapshot in a few lines (read-only, no
  tools that write). It proves process launch, model selection, output
  streaming, and status handling. The pipeline is modelled as an ordered list
  of stages from the start so later slices add stages rather than restructure.

### Components

| Project | Kind | Responsibility |
|---|---|---|
| `CFactory.Core` | library | Domain: Run, Stage, AgentExecution, states, scheduler logic, configuration model. No I/O. |
| `CFactory.Agents` | library | Launch `claude -p --output-format stream-json --model <m>`, parse the event stream, report output, result, token usage, exit status. Behind an `IAgentRunner` interface so tests use a fake. |
| `CFactory.Storage` | library | SQLite persistence (runs, stages, agent executions, output events). |
| `CFactory.Host` | exe `cfactory` | CLI commands; `start` hosts the API, scheduler, and runner. |
| `CFactory.Dashboard` | ASP.NET Blazor Server | Viewer; hosts the SignalR hub the factory connects to; state in memory only. Containerfile included. |
| `CFactory.Contracts` | library | API DTOs and hub messages shared by Host and Dashboard. |
| `skills/factory-submit` | Claude Code skill | Fetch PBI, call `cfactory submit`. Installed to the user's skills folder by `install.ps1`. |
| `install.ps1` | script | Check prerequisites (.NET 10 SDK, podman, `claude` logged in, `az`), build and publish `cfactory` to a per-user folder on PATH, build the dashboard image, install the skill, write default config. |

### Data and states

Run: `Queued → Running → Succeeded | Failed | Stopped`. (Later slices add
`NeedsClarification`, `NeedsHuman`, `Blocked`, `Paused`.)

A run has: id, source (PBI id or "text"), title, snapshot, snapshot hash,
timestamps, state, ordered stages. A stage has agent executions; an agent
execution has role, model, state, start/end, token usage, exit info, and an
append-only list of output events.

On factory start, any run left `Running` by a crash is marked `Failed` with
reason "factory restarted"; queued runs remain queued.

### Configuration

`%LOCALAPPDATA%\cFactory\config.json`, created with defaults by the installer:
API port, dashboard port, `maxActiveRuns`, path to `claude`, and a role→model
map (slice 1 has one role, `summarise`; later roles such as investigate,
implement, verify, review are added to the same map).

### Commands

- `cfactory start` — run the factory in the foreground; also starts the
  dashboard container if it is not running (`--no-dashboard` to skip).
- `cfactory submit --pbi <id> --title <t> --snapshot-file <path>` /
  `cfactory submit --text "<prompt>"`.
- `cfactory status` — queue, active, recent finished.
- `cfactory stop <run-id>` — stop a queued or running run (kills the agent
  process).
- `cfactory shutdown` — stop the factory.

### Error handling

- `claude` missing, not logged in, or exiting non-zero: execution and run
  `Failed`, with the error text stored and shown on the dashboard.
- Usage limit reported by Claude: slice 1 marks the run `Failed` with a clear
  reason. Pause-and-resume is a later slice.
- Factory not running when `submit` is called: the command fails with a clear
  message telling the developer to run `cfactory start`; the skill relays it.
- No factory connected to the dashboard: it shows "factory not connected";
  the factory keeps retrying the connection.

### Testing

- Unit tests for scheduler and state transitions (Core) with a fake agent
  runner.
- Parser tests for the Claude stream output using recorded sample output.
- Storage tests against a temporary SQLite file.
- API tests in-process (submit → queued → running → finished with the fake
  runner).
- One manual end-to-end check, documented in the README: install, start,
  submit via the skill and via `--text`, watch the dashboard.

### Left to the builder

Exact API routes and DTO shapes, table layout, CLI parsing library, dashboard
page layout and styling beyond the three lists and a run detail view, test
framework choice, log format, and the wording of the slice-1 agent prompt.

## 4. Increment order after slice 1 (proposal, each gets its own design)

1. Worktrees and a real implement stage against a target repo.
2. Verify stage (build, unit tests) and retry with feedback.
3. Review stage in a separate context; rules infrastructure.
4. Investigation and task splitting; "needs clarification".
5. Whole-implementation verify/review and evidence report on the dashboard.
6. PR creation with evidence report.
7. Usage-limit pause/resume, blocked-task rescheduling, cross-repo handling.
8. Distribution through the tools repo and CI.
