# cFactory Slice 1 (Infrastructure) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A locally installed factory process that accepts submitted PBIs, queues them, runs one real headless Claude Code agent per run, and shows queue, active and finished runs with live output on a dashboard in podman.

**Architecture:** `cfactory.exe` on the Windows host owns SQLite state, a loopback-only HTTP API, a scheduler and the agent runner. The dashboard is a Blazor Server app in a podman container with no durable data; the factory connects *out* to it over SignalR and pushes state. A Claude Code skill fetches a PBI and calls `cfactory submit`.

**Tech Stack:** .NET 10 (`net10.0`), ASP.NET Core minimal API, Blazor Server, SignalR (+ `Microsoft.AspNetCore.SignalR.Client`), `Microsoft.Data.Sqlite` (plain SQL, no EF), `System.CommandLine`, xUnit, podman, Claude Code CLI 2.x, PowerShell.

**Spec:** `docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md` (section 3 is in scope; sections 2 and 4 are context only).

## Global Constraints

- Target framework `net10.0`; `global.json` pins SDK `10.0.404` with `rollForward: latestFeature`.
- Windows 11 host. Factory and agents run on the host; only the dashboard runs in podman.
- Factory HTTP API binds `127.0.0.1` only. Default port `5080`. No authentication.
- Dashboard container publishes `127.0.0.1:8080:8080`. Container name `cfactory-dashboard`, image `cfactory-dashboard:local`.
- State lives in `%LOCALAPPDATA%\cFactory\` (`factory.db`, `config.json`, `bin\`). Nothing durable in the container.
- Dashboard never opens the SQLite file and never calls the factory; the factory connects to the dashboard hub.
- PBI snapshot is immutable: stored once with SHA-256 (UTF-8 bytes, lowercase hex). No code path updates it.
- Agents are launched as `claude -p` child processes using the developer's existing login. No API keys.
- Default `maxActiveRuns` = `1`. Default role→model map: `{ "summarise": "haiku" }`.
- Run states: `Queued → Running → Succeeded | Failed | Stopped`.
- The pipeline is an ordered list of stages, even though slice 1 has one stage.
- Dashboard is monitor-only.
- All timestamps UTC via injected `TimeProvider`.
- Nullable enabled, warnings as errors, in every project (`Directory.Build.props`).

## Review Focus

1. **PBI text with non-ASCII, HTML, quotes, newlines, or >32 KB** (DevOps descriptions are HTML, often Swedish): stored and hashed byte-exact, and reaches the agent intact. Expect: prompt goes to `claude` on stdin, never on the command line. → tests in Task 2 (hash) and Task 4 (stdin).
2. **`cfactory stop` on a running run:** expect the whole process tree dies (Claude spawns child processes) and the run ends `Stopped`, not `Failed`. → Task 4 and Task 5.
3. **`cfactory submit` / `status` / `stop` when the factory is not running:** expect a one-line message `Factory is not running. Start it with: cfactory start` and exit code 2, no stack trace. → Task 6.
4. **Second `cfactory start` while one runs:** expect message `Factory is already running on port 5080.` and exit code 3. → Task 6.
5. **Dashboard or factory restarts mid-run:** expect the factory to reconnect and resend full state; dashboard shows `Factory not connected` meanwhile and recovers without a page reload. → Task 7.

Also covered: unknown or malformed lines in Claude's output stream are skipped, not fatal (Task 4).

## File Structure

```
global.json  Directory.Build.props  .gitignore  .gitattributes  CFactory.sln  README.md  install.ps1
src/CFactory.Core/        domain, interfaces, scheduler, config (no I/O packages)
src/CFactory.Contracts/   DTOs + hub method names shared by Host and Dashboard
src/CFactory.Storage/     SqliteRunStore
src/CFactory.Agents/      ClaudeStreamParser, ClaudeAgentRunner, ProcessLauncher
src/CFactory.Host/        Program (CLI), FactoryApp (API), DashboardLink, FactoryClient
src/CFactory.Dashboard/   Blazor Server app, FactoryHub, FactoryStateStore, Containerfile
skills/factory-submit/SKILL.md
tests/CFactory.Core.Tests/  tests/CFactory.Storage.Tests/  tests/CFactory.Agents.Tests/
tests/CFactory.Host.Tests/  tests/CFactory.Dashboard.Tests/
docs/claude-cli-notes.md  (flags and sample output recorded in Task 4)
```

Project references: Storage→Core; Agents→Core; Contracts→(none); Host→Core, Storage, Agents, Contracts; Dashboard→Contracts only.

---

### Task 1: Solution scaffold and container connectivity check

**Files:**
- Create: `global.json`, `Directory.Build.props`, `.gitignore` (dotnet template), `.gitattributes` (`* text=auto`, `*.ps1 eol=crlf`, `*.sh eol=lf`), `CFactory.sln`, all `src/*` and `tests/*` project files, `src/CFactory.Dashboard/Containerfile`, `src/CFactory.Dashboard/Program.cs`

**Interfaces:**
- Produces: buildable solution with the projects and references listed above; a dashboard image that answers `GET /healthz` with `ok`.

- [ ] **Step 1:** Create the solution, the six `src` projects (`classlib` ×4, `console` for Host with `<AssemblyName>cfactory</AssemblyName>`, `blazor --interactivity Server --empty` for Dashboard) and five xUnit test projects, with the references above. `Directory.Build.props`: `net10.0`, `Nullable=enable`, `TreatWarningsAsErrors=true`, `ImplicitUsings=enable`.
- [ ] **Step 2:** In Dashboard `Program.cs` add `app.MapGet("/healthz", () => "ok")`.
- [ ] **Step 3:** Write `Containerfile` (build context = repo root): stage `mcr.microsoft.com/dotnet/sdk:10.0` runs `dotnet publish src/CFactory.Dashboard -c Release -o /app`; final stage `mcr.microsoft.com/dotnet/aspnet:10.0`, `ENV ASPNETCORE_URLS=http://+:8080`, `EXPOSE 8080`, `ENTRYPOINT ["dotnet","CFactory.Dashboard.dll"]`.
- [ ] **Step 4:** Run `dotnet build` and `dotnet test`. Expected: build succeeds, 0 failures.
- [ ] **Step 5:** Connectivity check. Run:
  ```
  podman build -t cfactory-dashboard:local -f src/CFactory.Dashboard/Containerfile .
  podman run -d --rm --name cfactory-dashboard -p 127.0.0.1:8080:8080 cfactory-dashboard:local
  curl -s http://localhost:8080/healthz
  podman stop cfactory-dashboard
  ```
  Expected: `ok`. **If this fails, stop and report** — the architecture depends on host → `localhost:8080` → container.
- [ ] **Step 6:** Commit: `chore: scaffold solution and dashboard container`.

---

### Task 2: Core domain and configuration

**Files:**
- Create: `src/CFactory.Core/Model.cs`, `RunTransitions.cs`, `PbiSnapshot.cs`, `FactoryConfig.cs`, `Abstractions.cs`
- Test: `tests/CFactory.Core.Tests/PbiSnapshotTests.cs`, `RunTransitionsTests.cs`, `FactoryConfigTests.cs`

**Interfaces — Produces (namespace `CFactory.Core`):**

```csharp
public enum RunState { Queued, Running, Succeeded, Failed, Stopped }
public enum ExecutionState { Running, Succeeded, Failed, Stopped }

public sealed record PbiSnapshot(string Text, string Sha256) {
    public static PbiSnapshot Create(string text);      // SHA-256 of UTF-8 bytes, lowercase hex
    public bool IsIntact();                             // recompute == Sha256
}
// Source: "pbi:<id>" or "text"
public sealed record Run(long Id, string Source, string Title, PbiSnapshot Snapshot, RunState State,
    string? FailureReason, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);
public sealed record AgentExecution(long Id, long RunId, string Stage, string Role, string Model,
    ExecutionState State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    int InputTokens, int OutputTokens, string? Error);
// Kind: "text" | "tool" | "system" | "error"
public sealed record OutputEvent(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);

public static class RunTransitions { public static bool CanTransition(RunState from, RunState to); }

public sealed record FactoryConfig {
    public int ApiPort { get; init; } = 5080;
    public int DashboardPort { get; init; } = 8080;
    public int MaxActiveRuns { get; init; } = 1;
    public string ClaudePath { get; init; } = "claude";
    public Dictionary<string,string> Models { get; init; } = new() { ["summarise"] = "haiku" };
    public static string DefaultDirectory { get; }      // %LOCALAPPDATA%\cFactory
    public static FactoryConfig Load(string path);      // missing file → defaults; camelCase JSON
    public void Save(string path);
    public string ModelFor(string role);                // throws InvalidOperationException naming the role if absent
}

public sealed record AgentRequest(string Role, string Model, string Prompt, string WorkingDirectory);
public sealed record AgentOutput(string Kind, string Text);
public sealed record AgentResult(bool Success, string? Error, int InputTokens, int OutputTokens);
public interface IAgentRunner {
    // Throws OperationCanceledException when ct is cancelled (after killing the process).
    Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct);
}
public interface IStage { string Name { get; } string Role { get; } string BuildPrompt(Run run); }
public interface IRunStore {
    Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot);
    Task<Run?> GetRunAsync(long id);
    Task<IReadOnlyList<Run>> ListRunsAsync();                       // oldest first
    Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null); // sets StartedAt/FinishedAt
    Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model);
    Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error);
    Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text);   // assigns next Seq
    Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId);
    Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId);
    Task<int> FailInterruptedRunsAsync(string reason);              // Running → Failed; returns count
}
public interface IRunNotifier {
    Task RunChangedAsync(Run run);
    Task ExecutionChangedAsync(AgentExecution execution);
    Task OutputAppendedAsync(long runId, OutputEvent output);
}
```

- [ ] **Step 1: Write failing tests**
  - `Create_hashes_utf8_bytes`: `PbiSnapshot.Create("abc").Sha256 == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"`.
  - `Create_preserves_text_exactly`: input `"<div>Åtgärd \"x\"</div>\r\n\tline2"` → `Text` equal ordinal; `IsIntact()` true.
  - `IsIntact_false_when_text_differs`: `new PbiSnapshot("abd", hashOf("abc")).IsIntact()` false.
  - `Transitions`: theory — allowed: Queued→Running, Queued→Stopped, Running→Succeeded, Running→Failed, Running→Stopped. Everything else (including any transition out of Succeeded/Failed/Stopped and same→same) false.
  - `Load_missing_file_gives_defaults`: ApiPort 5080, DashboardPort 8080, MaxActiveRuns 1, ClaudePath "claude", `ModelFor("summarise") == "haiku"`.
  - `Save_then_Load_roundtrips` with `MaxActiveRuns = 3` and an extra model entry.
  - `ModelFor_unknown_role_throws` with message containing the role name.
- [ ] **Step 2:** Run `dotnet test tests/CFactory.Core.Tests`. Expected: FAIL (types missing).
- [ ] **Step 3:** Implement the types above.
- [ ] **Step 4:** Run tests. Expected: PASS.
- [ ] **Step 5:** Commit: `feat(core): domain model, snapshot hashing, config`.

---

### Task 3: SQLite storage

**Files:**
- Create: `src/CFactory.Storage/SqliteRunStore.cs`, `Schema.cs`
- Test: `tests/CFactory.Storage.Tests/SqliteRunStoreTests.cs`

**Interfaces:**
- Consumes: `IRunStore`, domain records (Task 2).
- Produces: `public sealed class SqliteRunStore(string dbPath, TimeProvider time) : IRunStore, IAsyncDisposable` with `public Task InitializeAsync()` (creates directory, tables `runs`, `executions`, `output_events`; `PRAGMA journal_mode=WAL`; `PRAGMA foreign_keys=ON`).

Notes: enums stored as text; timestamps as ISO-8601 UTC text. No `UPDATE` statement may touch `runs.snapshot_text` or `runs.snapshot_sha256`. Writes are serialised with a `SemaphoreSlim`.

- [ ] **Step 1: Write failing tests** (each uses a temp file db and `FakeTimeProvider`)
  - `AddRun_returns_queued_run_with_snapshot`: State Queued, Id > 0, `GetRunAsync` returns equal Source/Title/Snapshot, `Snapshot.IsIntact()`.
  - `Snapshot_roundtrips_special_text`: the Task 2 special string, plus a 100 000-char string.
  - `SetRunState_sets_timestamps`: →Running sets StartedAt = now; →Succeeded sets FinishedAt; →Failed stores reason.
  - `SetRunState_rejects_illegal_transition`: Succeeded→Running throws `InvalidOperationException`.
  - `ListRuns_is_oldest_first`.
  - `Execution_lifecycle`: Add → Running; Finish(Succeeded, 10, 20, null) → tokens and FinishedAt set; `ListExecutionsAsync` returns it.
  - `AppendOutput_assigns_increasing_seq_per_execution`: 1,2,3; second execution starts at 1.
  - `FailInterruptedRuns_only_touches_running`: one Queued, one Running, one Succeeded → returns 1; Running is now Failed with the reason; its Running executions are Failed too; others unchanged.
  - `Data_survives_reopen`: dispose, new store on same file, run still there.
- [ ] **Step 2:** Run `dotnet test tests/CFactory.Storage.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implement `SqliteRunStore` with `Microsoft.Data.Sqlite`.
- [ ] **Step 4:** Run tests. Expected: PASS.
- [ ] **Step 5:** Commit: `feat(storage): sqlite run store`.

---

### Task 4: Claude agent runner

**Files:**
- Create: `docs/claude-cli-notes.md`, `src/CFactory.Agents/ClaudeStreamParser.cs`, `ClaudeAgentRunner.cs`, `ExecutableResolver.cs`
- Test: `tests/CFactory.Agents.Tests/ClaudeStreamParserTests.cs`, `ClaudeAgentRunnerTests.cs`, `tests/CFactory.Agents.Tests/Samples/*.jsonl`, `tests/CFactory.Agents.Tests/FakeClaude/` (tiny console project used as a stand-in executable)

**Interfaces:**
- Consumes: `IAgentRunner`, `AgentRequest`, `AgentOutput`, `AgentResult`.
- Produces:
  ```csharp
  public abstract record ClaudeEvent;
  public sealed record ClaudeOutput(AgentOutput Output) : ClaudeEvent;
  public sealed record ClaudeResult(bool IsError, string? ErrorText, int InputTokens, int OutputTokens) : ClaudeEvent;
  public static class ClaudeStreamParser { public static IReadOnlyList<ClaudeEvent> ParseLine(string line); } // never throws
  public static class ExecutableResolver { public static (string FileName, string ArgumentPrefix) Resolve(string nameOrPath); }
  public sealed class ClaudeAgentRunner(string claudePath, IReadOnlyList<string> extraArgs) : IAgentRunner;
  public static class ClaudeArgs { public static IReadOnlyList<string> ReadOnlyIsolated { get; } } // recorded in Step 1
  ```

- [ ] **Step 1: Record the real CLI.** Run `claude --help` and a real call from an empty temp directory, prompt on stdin:
  `echo "Reply with the single word: ready" | claude -p --output-format stream-json --verbose --model haiku > sample-success.jsonl`
  Find in `--help` (CLI 2.1.331) the flags that (a) give the agent no tools, and (b) stop the developer's own settings, hooks, plugins and skills from loading into the agent session — the developer's machine has session hooks that would otherwise inject text into every agent. Record a second sample with those flags, and one failure sample (`--model does-not-exist`). Save samples under `Samples/`, and write `docs/claude-cli-notes.md` with: exact command line chosen, the isolation and no-tool flags, the event types seen and which JSON fields carry assistant text, tool use, the final result, error flag and token usage. Put the chosen flags in `ClaudeArgs.ReadOnlyIsolated`. **If no flag gives isolation, stop and report.**
- [ ] **Step 2: Write failing parser tests**
  - `Success_sample_yields_text_then_result`: parsing every line of `sample-success.jsonl` yields ≥1 `ClaudeOutput` with Kind `"text"` whose text contains `ready`, and exactly one `ClaudeResult` with `IsError == false`, `InputTokens > 0`, `OutputTokens > 0`.
  - `Failure_sample_yields_error_result`: `IsError == true`, `ErrorText` non-empty.
  - `Garbage_lines_are_skipped`: `""`, `"not json"`, `"{\"type\":\"future_thing\"}"`, `"{"` → empty list, no exception.
  - `Tool_use_block_maps_to_tool_output` (hand-written line in the recorded shape): Kind `"tool"`, Text contains the tool name.
- [ ] **Step 3:** Run `dotnet test tests/CFactory.Agents.Tests`. Expected: FAIL. Implement `ClaudeStreamParser` with `System.Text.Json`. Re-run: PASS.
- [ ] **Step 4: Write failing runner tests** using `FakeClaude` (args select behaviour: `echo-stdin` prints one assistant-text line containing stdin then a success result line; `fail` prints to stderr and exits 1; `hang` spawns a child of itself and sleeps):
  - `Prompt_is_passed_on_stdin_intact`: 50 000-char prompt with `"`, `%`, `&`, `Å`, newlines → output text equals prompt; result Success.
  - `Arguments_include_model_and_stream_flags`: FakeClaude `print-args` → contains `-p`, `--output-format`, `stream-json`, `--verbose`, `--model`, `sonnet`.
  - `Nonzero_exit_without_result_is_failure`: Success false; Error contains stderr text and exit code.
  - `Missing_executable_is_failure`: path `no-such-claude` → Success false; Error contains `not found`.
  - `Cancellation_kills_process_tree`: start `hang`, cancel after output begins → `OperationCanceledException` within 5 s; neither parent nor child PID is alive.
  - `Resolver_wraps_cmd_files`: a temp `x.cmd` on PATH → FileName `cmd.exe`, prefix `/c "<full path>"`; an `.exe` → itself, empty prefix.
- [ ] **Step 5:** Implement `ClaudeAgentRunner`: `ProcessStartInfo` with `ArgumentList`, redirected stdin/stdout/stderr (UTF-8), `WorkingDirectory = request.WorkingDirectory`, write prompt to stdin then close; read stdout line by line through the parser, calling `onOutput` per `ClaudeOutput`; result from the `ClaudeResult`, else from exit code and stderr; on cancellation `Kill(entireProcessTree: true)`. Usage-limit text needs no special handling in slice 1 — it surfaces as the error text.
- [ ] **Step 6:** Run tests. Expected: PASS.
- [ ] **Step 7:** Commit: `feat(agents): claude headless runner and stream parser`.

---

### Task 5: Scheduler and pipeline

**Files:**
- Create: `src/CFactory.Core/RunScheduler.cs`, `src/CFactory.Core/Stages/SummariseStage.cs`
- Test: `tests/CFactory.Core.Tests/RunSchedulerTests.cs`, `tests/CFactory.Core.Tests/Fakes.cs` (`InMemoryRunStore`, `FakeAgentRunner` with controllable completion, `RecordingNotifier`)

**Interfaces:**
- Consumes: Task 2 interfaces.
- Produces:
  ```csharp
  public sealed class RunScheduler(IRunStore store, IAgentRunner runner, IReadOnlyList<IStage> stages,
      FactoryConfig config, IRunNotifier notifier, string workRoot) {
      public Task<Run> SubmitAsync(string source, string title, string snapshotText); // validates, stores, notifies, wakes loop
      public Task<bool> StopAsync(long runId);          // false if unknown or already finished
      public Task RunLoopAsync(CancellationToken ct);   // first calls FailInterruptedRunsAsync("factory restarted")
  }
  public sealed class SummariseStage : IStage { /* Name "summarise", Role "summarise" */ }
  ```
  `SubmitAsync` throws `ArgumentException` for empty title or empty snapshot text.
  Per run: verify `Snapshot.IsIntact()` (else Failed, reason `PBI snapshot hash mismatch`); set Running; for each stage in order: add execution with `config.ModelFor(stage.Role)`, run agent in working directory `<workRoot>\run-<id>` (created empty), append each output, finish execution; first failing stage fails the run with the agent's error; all stages succeed → Succeeded. Every state change goes to the notifier. An exception in one run fails that run and never ends the loop.
  `SummariseStage.BuildPrompt`: instructs the model to summarise the PBI below in at most five lines and list its acceptance criteria as it finds them, without proposing changes; then the snapshot text between `<pbi>` tags.

- [ ] **Step 1: Write failing tests**
  - `Submitted_run_goes_queued_running_succeeded`: notifier saw states in that order; one execution, role `summarise`, model `haiku`, tokens from fake result.
  - `Runs_start_in_submission_order`.
  - `Only_MaxActiveRuns_run_at_once`: MaxActiveRuns 1, submit 2, hold the first → second stays Queued; release → second runs. Repeat with MaxActiveRuns 2 → both Running.
  - `Agent_failure_fails_run_with_reason`: fake returns `Success=false, Error="boom"` → Run Failed, FailureReason contains `boom`; execution Failed.
  - `Agent_exception_fails_run_and_loop_continues`: first run's runner throws; second run still succeeds.
  - `Output_is_stored_and_notified_in_order`.
  - `Stop_queued_run`: → Stopped, never started; returns true.
  - `Stop_running_run_cancels_agent`: fake observes cancellation; Run Stopped (not Failed); execution Stopped.
  - `Stop_finished_or_unknown_returns_false`.
  - `Loop_start_fails_interrupted_runs`: store pre-seeded with a Running run → Failed `factory restarted`; a pre-seeded Queued run is then executed.
  - `Tampered_snapshot_fails_run`: in-memory store returns a run whose text does not match its hash → Failed `PBI snapshot hash mismatch`, runner never called.
  - `Two_stages_run_in_order_and_second_skipped_after_failure` (pipeline is a list).
  - `Submit_rejects_empty_title_or_text`.
  - `Prompt_contains_snapshot_text`.
- [ ] **Step 2:** Run `dotnet test tests/CFactory.Core.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implement. Use a `Channel`/`SemaphoreSlim` wake signal, a `Dictionary<long, CancellationTokenSource>` for running runs.
- [ ] **Step 4:** Run tests. Expected: PASS.
- [ ] **Step 5:** Commit: `feat(core): run scheduler and summarise stage`.

---

### Task 6: Factory host — API and CLI

**Files:**
- Create: `src/CFactory.Contracts/Dtos.cs`, `src/CFactory.Host/FactoryApp.cs`, `FactoryClient.cs`, `Commands.cs`, `Program.cs`, `CompositeNotifier.cs`
- Test: `tests/CFactory.Host.Tests/ApiTests.cs`, `CliTests.cs`

**Interfaces:**
- Consumes: `RunScheduler`, `SqliteRunStore`, `ClaudeAgentRunner`, `ClaudeArgs.ReadOnlyIsolated`, `FactoryConfig`.
- Produces (namespace `CFactory.Contracts`):
  ```csharp
  public sealed record RunDto(long Id, string Source, string Title, string State, string? FailureReason,
      string SnapshotSha256, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
      string? Model, int InputTokens, int OutputTokens);   // Model/tokens: from the run's executions (last model, summed tokens)
  public sealed record ExecutionDto(long Id, long RunId, string Stage, string Role, string Model, string State,
      DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int InputTokens, int OutputTokens, string? Error);
  public sealed record OutputEventDto(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);
  public sealed record RunDetailDto(RunDto Run, string SnapshotText, IReadOnlyList<ExecutionDto> Executions, IReadOnlyList<OutputEventDto> Output);
  public sealed record SubmitRequest(string Source, string Title, string SnapshotText);
  public sealed record FactoryStateDto(string MachineName, IReadOnlyList<RunDto> Runs);
  ```
  API (Kestrel on `http://127.0.0.1:{ApiPort}` only):
  `GET /api/health` → 200 `{ "status": "ok" }` · `POST /api/runs` (SubmitRequest) → 201 RunDto, 400 on empty title/text · `GET /api/runs` → RunDto[] · `GET /api/runs/{id}` → RunDetailDto | 404 · `POST /api/runs/{id}/stop` → 200 | 404 unknown | 409 already finished · `POST /api/shutdown` → 202, then stops running agents (runs become Stopped) and exits.
  `public static class FactoryApp { public static WebApplication Build(FactoryConfig config, IRunStore store, IAgentRunner runner, IEnumerable<IRunNotifier> notifiers, string workRoot); }` — test seam; registers `RunScheduler` loop as a hosted service.
  `public sealed class DtoMapper` with `ToDto` methods, used by Task 7.
  CLI (`System.CommandLine`), exit codes: 0 ok, 1 error, 2 factory not running, 3 already running:
  - `cfactory start [--no-dashboard]` — foreground; prints `Factory running. API http://127.0.0.1:5080  Dashboard http://localhost:8080`. Unless `--no-dashboard`: if container `cfactory-dashboard` is not running, `podman start cfactory-dashboard`, falling back to `podman run -d --name cfactory-dashboard -p 127.0.0.1:{DashboardPort}:8080 cfactory-dashboard:local`; a podman failure prints a warning and the factory continues.
  - `cfactory submit --pbi <int> --title <text> --snapshot-file <path>` → Source `pbi:<id>`; `cfactory submit --text "<text>"` → Source `text`, title = first 60 chars of first line, snapshot = text. Prints `Queued run #<id>: <title>`.
  - `cfactory status` — three sections `Queue`, `Active`, `Finished` (last 10), one line per run: `#id  title  model  state  duration`.
  - `cfactory stop <run-id>` · `cfactory shutdown`.

- [ ] **Step 1: Write failing API tests** (`FactoryApp.Build` with temp SQLite, `FakeAgentRunner`, `WebApplicationFactory`-style in-process client or random free port):
  - `Health_ok`; `Submit_returns_201_and_run_becomes_succeeded` (poll `GET /api/runs/{id}`); `Submit_empty_title_400`; `Get_unknown_404`;
  - `Detail_includes_snapshot_text_executions_and_output`;
  - `Stop_running_returns_200_and_state_stopped`; `Stop_finished_409`; `Stop_unknown_404`;
  - `Listens_on_loopback_only`: configured server addresses are exactly `http://127.0.0.1:<port>`;
  - `No_route_modifies_snapshot`: `PUT`/`PATCH`/`POST /api/runs/{id}` → 404 or 405.
- [ ] **Step 2: Write failing CLI tests** (invoke the command tree in-process with captured console):
  - `Submit_without_factory_exits_2_with_message` — output is exactly `Factory is not running. Start it with: cfactory start`, no stack trace. Same for `status` and `stop 1`.
  - `Start_when_port_in_use_exits_3` — message `Factory is already running on port 5080.` (when `GET /api/health` answers; if the port is held by something else: exit 1, `Port 5080 is in use by another program.`).
  - `Submit_text_prints_queued_line`; `Submit_pbi_reads_snapshot_file_as_utf8` (file with `Å` and HTML → detail text identical); `Submit_missing_snapshot_file_exits_1`.
  - `Status_groups_runs`.
- [ ] **Step 3:** Run `dotnet test tests/CFactory.Host.Tests`. Expected: FAIL.
- [ ] **Step 4:** Implement. `start` wiring: config from `%LOCALAPPDATA%\cFactory\config.json`, db `factory.db`, work root `work\`, runner `new ClaudeAgentRunner(config.ClaudePath, ClaudeArgs.ReadOnlyIsolated)`.
- [ ] **Step 5:** Run tests. Expected: PASS.
- [ ] **Step 6:** Real-agent check: `dotnet run --project src/CFactory.Host -- start --no-dashboard`, then in a second shell `... -- submit --text "Add a logout button. AC: user is returned to login screen."` and `... -- status`. Expected: run reaches `Succeeded`, model `haiku`, and `GET http://127.0.0.1:5080/api/runs/1` shows summary text in `output`.
- [ ] **Step 7:** Commit: `feat(host): factory API and cfactory CLI`.

---

### Task 7: Factory ↔ dashboard link

**Files:**
- Create: `src/CFactory.Contracts/HubContract.cs`, `src/CFactory.Host/DashboardLink.cs`, `src/CFactory.Dashboard/FactoryHub.cs`, `src/CFactory.Dashboard/FactoryStateStore.cs`
- Modify: `src/CFactory.Host/Commands.cs` (register `DashboardLink` as notifier + hosted service), `src/CFactory.Dashboard/Program.cs` (`AddSignalR`, `MapHub<FactoryHub>(HubContract.Path)`, singleton store)
- Test: `tests/CFactory.Dashboard.Tests/FactoryStateStoreTests.cs`, `tests/CFactory.Host.Tests/DashboardLinkTests.cs` (hosts the real hub in-process on a free port)

**Interfaces:**
- Consumes: DTOs and `DtoMapper` (Task 6), `IRunNotifier`, `IRunStore`.
- Produces:
  ```csharp
  public static class HubContract {
      public const string Path = "/factoryhub";
      // factory → dashboard (hub methods)
      public const string FactoryState = "FactoryState";       // (FactoryStateDto)
      public const string RunChanged = "RunChanged";           // (RunDto)
      public const string OutputAppended = "OutputAppended";   // (long runId, OutputEventDto)
      // dashboard → factory (client result invocation)
      public const string GetRunDetail = "GetRunDetail";       // (long runId) → RunDetailDto?
  }
  // Host
  public sealed class DashboardLink(Uri dashboardUrl, IRunStore store) : BackgroundService, IRunNotifier;
  // Dashboard
  public sealed class FactoryStateStore {
      public bool FactoryConnected { get; }
      public string? MachineName { get; }
      public IReadOnlyList<RunDto> Queue { get; }      // Queued, oldest first
      public IReadOnlyList<RunDto> Active { get; }     // Running
      public IReadOnlyList<RunDto> Finished { get; }   // newest first
      public event Action? Changed;
      public event Action<long, OutputEventDto>? OutputAppended;
      public void SetConnected(string connectionId, FactoryStateDto state);
      public void SetDisconnected(string connectionId);
      public void Apply(RunDto run);
      public void Append(long runId, OutputEventDto output);
      public Task<RunDetailDto?> GetRunDetailAsync(long runId);   // null when no factory connected
  }
  ```
  `DashboardLink`: `HubConnectionBuilder().WithUrl(new Uri(dashboardUrl, HubContract.Path)).WithAutomaticReconnect(<retry forever, capped at 10 s>)`; own retry loop for the initial connect; on every (re)connect sends `FactoryState` built from `ListRunsAsync`; `ExecutionChangedAsync` re-sends the owning run as `RunChanged` (tokens/model changed); notifier calls while disconnected are dropped silently and never throw or block the scheduler; handles `GetRunDetail` via `connection.On<long, RunDetailDto?>`. Dashboard URL = `http://localhost:{DashboardPort}`.
  `FactoryHub`: forwards to the store; `OnDisconnectedAsync` → `SetDisconnected`. One factory at a time in slice 1: a newer connection replaces the older.

- [ ] **Step 1: Write failing store tests:** `Starts_disconnected_and_empty`; `SetConnected_partitions_runs_into_three_lists_in_order`; `Apply_moves_run_between_lists_and_raises_Changed`; `Apply_unknown_run_adds_it`; `SetDisconnected_keeps_last_runs_but_flags_disconnected`; `SetDisconnected_from_stale_connection_is_ignored`; `GetRunDetail_returns_null_when_disconnected`.
- [ ] **Step 2: Write failing link tests** (real hub + store hosted in-process, `InMemoryRunStore`):
  - `Connect_sends_full_state`; `RunChanged_reaches_store`; `Output_reaches_store_in_order`;
  - `Detail_request_roundtrips` (store → factory → store);
  - `Notifier_does_not_throw_or_block_when_dashboard_is_down` (no server listening; each call returns within 100 ms);
  - `Reconnects_and_resends_state_after_dashboard_restart`: stop the hub host, add a run to the store, start a new hub host on the same port → new store shows the run within 15 s and `FactoryConnected` true;
  - `Dashboard_flags_disconnect_when_factory_stops`.
- [ ] **Step 3:** Run both test projects. Expected: FAIL. Implement. Re-run: PASS.
- [ ] **Step 4:** Commit: `feat: factory-to-dashboard signalr link`.

---

### Task 8: Dashboard pages

**Files:**
- Create: `src/CFactory.Dashboard/Components/Pages/Home.razor`, `RunDetail.razor`, `Components/RunTable.razor`, `Components/Layout/MainLayout.razor`, `wwwroot/app.css`
- Test: `tests/CFactory.Dashboard.Tests/HomePageTests.cs`, `RunDetailPageTests.cs` (bUnit)

**Interfaces:**
- Consumes: `FactoryStateStore` (Task 7).
- Produces: `/` and `/runs/{id:long}`.

Layout (text only, no charts):

```
cFactory — <MachineName>                         ● Factory connected | ○ Factory not connected
Active runs
  #2  PBI 12345  Add logout button     haiku   Running    0:12
Queue
  #3  PBI 12377  Export report         —       Queued
Finished
  #1  text       say hello             haiku   Succeeded  0:08   1 204 tokens
```

Rows link to the detail page. Detail page: header (title, source, state, failure reason if any, snapshot hash first 12 chars, model, tokens, duration), collapsible "PBI snapshot" (rendered as plain text, never as HTML), and "Agent output" as a monospace log that appends live and auto-scrolls. State shown as text plus colour, not colour alone. Both pages subscribe to store events and call `InvokeAsync(StateHasChanged)`; unsubscribe in `Dispose`. Running durations tick once per second.

- [ ] **Step 1: Write failing bUnit tests**
  - `Home_shows_not_connected_banner_when_disconnected` (text `Factory not connected`).
  - `Home_lists_runs_under_correct_headings`; `Home_shows_empty_text_per_section` (`No active runs`, `Queue is empty`, `Nothing finished yet`).
  - `Home_updates_when_store_changes` (Apply a Queued→Running run; row moves without re-render call from test).
  - `Detail_shows_failure_reason`; `Detail_appends_live_output`; `Detail_unknown_run_shows_not_found`;
  - `Detail_snapshot_is_html_encoded`: snapshot `<script>alert(1)</script>` → markup contains `&lt;script&gt;`.
- [ ] **Step 2:** Run `dotnet test tests/CFactory.Dashboard.Tests`. Expected: FAIL. Implement pages. Re-run: PASS.
- [ ] **Step 3:** Rebuild image, run `cfactory start`, submit two `--text` runs, open `http://localhost:8080`. Expected: runs move Queue → Active → Finished live; detail page streams output; stopping the factory flips the banner to `Factory not connected`, restarting restores it without reload.
- [ ] **Step 4:** Commit: `feat(dashboard): queue, active, finished and run detail pages`.

---

### Task 9: Submit skill, installer, README

**Files:**
- Create: `skills/factory-submit/SKILL.md`, `install.ps1`, `README.md`
- Test: `tests/CFactory.Host.Tests/InstallScriptTests.cs` (runs `install.ps1 -CheckOnly` and `-WhatIf` style checks via `pwsh`)

**Interfaces:**
- Consumes: `cfactory submit` (Task 6), image and container names (Global Constraints).
- Produces:
  - `install.ps1 [-CheckOnly] [-SkipImage]`. Steps, each printing `[ok]`/`[missing]` with a fix hint: .NET SDK 10 (`dotnet --list-sdks`), `podman` and a running podman machine, `claude` on PATH and logged in (a `claude -p` one-word call succeeds), `az` with the `azure-devops` extension (warning only — needed just for the skill). Then: `dotnet publish src/CFactory.Host -c Release -r win-x64 --self-contained false -o "$env:LOCALAPPDATA\cFactory\bin"`; add that folder to the **user** PATH if absent; build image `cfactory-dashboard:local`; remove any existing `cfactory-dashboard` container so the next `cfactory start` recreates it from the new image; copy `skills/factory-submit` to `$HOME\.claude\skills\factory-submit`; write default `config.json` only if none exists. Never needs admin rights. Re-running upgrades in place and keeps `factory.db` and `config.json`. `-CheckOnly` checks prerequisites and changes nothing; exit 1 if a required one is missing.
  - Skill `factory-submit`: frontmatter `name: factory-submit`, description stating it submits an Azure DevOps PBI to the local cFactory and is used for `/factory-submit <pbi-id>`. Body instructs the session to: (1) take the PBI id from the arguments, ask if absent; (2) fetch with `az boards work-item show --id <id> --output json`, reading `System.Title`, `System.Description`, `Microsoft.VSTS.Common.AcceptanceCriteria`, `System.WorkItemType`; (3) write a snapshot file in the system temp folder, UTF-8, in this exact layout and with field contents copied unchanged (no summarising, no reformatting):
    ```
    # PBI <id>: <title>
    Type: <work item type>

    ## Description
    <description as returned>

    ## Acceptance Criteria
    <acceptance criteria as returned>
    ```
    (4) run `cfactory submit --pbi <id> --title "<title>" --snapshot-file "<path>"`; (5) report the queued run number and `http://localhost:8080`; relay any error line unchanged (for example the "Factory is not running" message). It must not edit the work item.
  - `README.md`: what cFactory is (three lines), prerequisites, install, daily use (`cfactory start`, `/factory-submit 12345`, dashboard URL, `status`, `stop`, `shutdown`), where state lives, config keys, upgrade (pull, re-run `install.ps1`), the manual end-to-end check below, and a pointer to the design doc.

- [ ] **Step 1: Write failing tests:** `CheckOnly_changes_nothing_and_reports_each_prerequisite` (output has a line for dotnet, podman, claude, az; no files created under a redirected `LOCALAPPDATA`); `Install_with_SkipImage_publishes_exe_writes_config_and_installs_skill` (redirected `LOCALAPPDATA` and `HOME`); `Reinstall_keeps_existing_config_and_db`.
- [ ] **Step 2:** Run. Expected: FAIL. Write `install.ps1` and the skill. Re-run: PASS.
- [ ] **Step 3: Manual end-to-end check** (also written into README):
  1. `powershell.exe -ExecutionPolicy Bypass -File install.ps1` → all `[ok]`.
  2. New terminal: `cfactory start` → prints API and dashboard URLs.
  3. `cfactory submit --text "say hello"` → `Queued run #1`; dashboard shows it finish.
  4. In a Claude Code session: `/factory-submit <a real PBI id>` → run appears in Queue then Active then Finished; detail page shows the PBI snapshot and a summary listing its acceptance criteria.
  5. Submit three items quickly → one Active, two in Queue.
  6. `cfactory stop <id>` on the active one → `Stopped`; no `claude` process left (`Get-Process claude` empty or unchanged from before).
  7. Ctrl+C the factory during a run, `cfactory start` again → that run is `Failed: factory restarted`; queued runs proceed.
  8. `cfactory shutdown` → factory exits; dashboard shows `Factory not connected`.
- [ ] **Step 4:** Commit: `feat: factory-submit skill, installer and README`.

---

## Spec coverage

| Spec item | Task |
|---|---|
| Goal 1 install | 9 |
| Goal 2 `cfactory start` | 6 |
| Goal 3 skill submit, queue, starts when slot free | 5, 6, 9 |
| Goal 4 dashboard lists, status, model, duration, live output | 7, 8 |
| Goal 5 real agent, model from config | 4, 6 |
| Immutable snapshot + hash | 2, 3, 5, 6 |
| Factory works with dashboard down | 7 |
| State on host only | 3, 7 |
| Loopback only; factory connects out | 1, 6, 7 |
| Pipeline as stage list | 5 |
| Crash recovery | 3, 5 |
| Config file | 2, 6, 9 |
| Commands | 6 |
| Error handling list | 4, 6, 7, 8 |
| Testing list | 2–9 |
