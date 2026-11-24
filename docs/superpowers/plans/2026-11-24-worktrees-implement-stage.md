# Worktrees and Implement Stage Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A run submitted with `--repo` gets a git worktree, an agent with file tools implements the PBI there over one or more attempts with structured feedback between them, and the factory commits the result on `cfactory/run-<id>`.

**Architecture:** The prompt-only `IStage` list becomes a per-run pipeline of steps: factory steps (code the factory runs) and agent steps (prompt, tool profile, attempt checks). Git lives in a new `CFactory.Workspaces` library behind `IWorkspaceProvider` and shells out to `git`. Feedback records are stored in SQLite and injected into the next attempt's prompt.

**Tech Stack:** .NET 10, xUnit, Microsoft.Data.Sqlite, System.CommandLine, Blazor Server + bUnit, `git` CLI, `claude` CLI (headless).

**Spec:** `docs/superpowers/specs/2026-11-24-worktrees-implement-stage-design.md` (parent: `docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md`)

## Global Constraints

- Work on a new branch `worktrees-implement` created from `main`.
- Target `net10.0`. The only new project is `src/CFactory.Workspaces` (+ `tests/CFactory.Workspaces.Tests`); add both to `CFactory.slnx`. No new NuGet packages beyond what the test project template needs.
- The implement agent's tools are exactly `Read`, `Grep`, `Glob`, `Edit`, `Write`. It can never run commands.
- The factory never executes anything the agent could have written or redirected: every git command in a worktree runs with hooks disabled and with explicit `--git-dir` / `--work-tree`.
- Branch name is exactly `cfactory/run-<id>`; worktree folder is exactly `<worktreeRoot>\run-<id>`; default `worktreeRoot` is `<state dir>\worktrees`.
- Config defaults: `maxAttempts` 3, model for role `implement` is `sonnet`, `repos` empty, `worktreeRoot` null.
- Feedback `details` is capped at 8 000 characters, keeping the end. Tool-call output text is capped at 2 000 characters.
- No fetch, no push, no PR. No dashboard actions. No agent time limit.
- A run without a repository behaves exactly as in slice 1 (summarise, no tools).
- A slice-1 `factory.db` and a slice-1 `config.json` must load and keep working.
- Every build leaves `dotnet build CFactory.slnx` at 0 warnings, 0 errors and `dotnet test` green. Tests are offline: no real `claude`, no podman, no network. Tests that need git create throw-away repositories under a temp folder and set their own `user.name` / `user.email`.
- Never start `cfactory` on the default ports or the default state directory (a live factory runs on this machine): use `CFACTORY_HOME` pointing at a temp folder and a free port. Never run `install.ps1`.
- Real `claude` calls are allowed only in Task 2's verification, with `--model haiku`, from an empty temp folder.

## Review Focus

- **Paths with spaces or non-ASCII characters** (repo path, worktree root, changed file names): git arguments go through `ArgumentList`, and changed files are read with `-z`; names come back exact. (Task 4 tests.)
- **Agent adds only new, untracked files:** counts as a change and is committed. (Task 4 test.)
- **Stop while a git command or a factory step runs:** the child process is killed and the run ends Stopped, not Failed. (Task 5 test.)
- **Slice-1 database opened twice by the new build:** upgrade runs once, the second open changes nothing, old runs read back with `Repo` null. (Task 3 test.)
- **Branch or worktree folder left over from an earlier database** (ids restart when `factory.db` is deleted): the run fails at `prepare-workspace` with a message naming the branch or folder; nothing is overwritten. (Task 4 and Task 5 tests.)

---

### Task 1: Core types and configuration

**Files:**
- Modify: `src/CFactory.Core/Abstractions.cs`, `src/CFactory.Core/Model.cs`, `src/CFactory.Core/FactoryConfig.cs`
- Create: `src/CFactory.Core/AttemptFeedback.cs`, `src/CFactory.Core/Workspaces.cs`
- Test: `tests/CFactory.Core.Tests/FactoryConfigTests.cs`, `tests/CFactory.Core.Tests/AttemptFeedbackTests.cs`

**Interfaces:**
- Produces (all additive; existing call sites keep compiling):

```csharp
public enum ToolProfile { None, WorktreeEdit }

public sealed record AgentRequest(string Role, string Model, string Prompt, string WorkingDirectory,
    ToolProfile Tools = ToolProfile.None);

// Model.cs — new trailing optional members
public sealed record Run(long Id, string Source, string Title, PbiSnapshot Snapshot, RunState State,
    string? FailureReason, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? Repo = null, string? RepoPath = null, string? Branch = null, string? WorktreePath = null,
    string? CommitSha = null, IReadOnlyList<string>? ChangedFiles = null);

public sealed record AgentExecution(long Id, long RunId, string Stage, string Role, string Model,
    ExecutionState State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    int InputTokens, int OutputTokens, string? Error, int Attempt = 1);

// FactoryConfig.cs
public sealed record RepoConfig { public string Path { get; init; } = ""; public string BaseBranch { get; init; } = "main"; }
// on FactoryConfig:
public Dictionary<string, RepoConfig> Repos { get; init; } = [];
public int MaxAttempts { get; init; } = 3;
public string? WorktreeRoot { get; init; }
public bool TryGetRepo(string name, out string canonicalName, out RepoConfig repo); // name match is OrdinalIgnoreCase
public string ResolveWorktreeRoot(string stateDirectory); // WorktreeRoot when non-empty, else <stateDirectory>\worktrees

// AttemptFeedback.cs
public sealed record AttemptFeedback(int Attempt, string Source, string Reason, string Summary, string Details,
    IReadOnlyList<string> ChangedFiles)
{
    public const int MaxDetails = 8000;
    public static AttemptFeedback Create(int attempt, string source, string reason, string summary,
        string? details, IReadOnlyList<string> changedFiles); // details null -> "", longer than MaxDetails -> last MaxDetails chars
    public string ToJson();                          // camelCase: attempt, source, reason, summary, details, changedFiles
    public static AttemptFeedback FromJson(string json);
    public static string ToJsonArray(IEnumerable<AttemptFeedback> items); // indented, for prompts
}

// Workspaces.cs
public sealed record Workspace(string RepoPath, string Path, string Branch, string GitDir, string GitFileContent);
public sealed class WorkspaceException(string message) : Exception(message);
public interface IWorkspaceProvider
{
    Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct);
    Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct);
    Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct); // returns the commit id
    Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct);
}
```

- `ModelFor("implement")` returns `sonnet` when the `models` map has no `implement` entry; `summarise` likewise falls back to `haiku`. Other unknown roles still throw.

- [ ] **Step 1: Create the branch** — `git checkout -b worktrees-implement`

- [ ] **Step 2: Write the failing tests**

`FactoryConfigTests` (add):
```csharp
[Fact] public void Defaults_for_the_new_settings()
// new FactoryConfig(): Repos empty, MaxAttempts == 3, WorktreeRoot == null, ModelFor("implement") == "sonnet"

[Fact] public void A_slice1_config_file_loads_with_defaults()
// file content: {"apiPort":5080,"dashboardPort":8080,"maxActiveRuns":1,"claudePath":"claude","models":{"summarise":"haiku"}}
// Load: MaxAttempts 3, Repos empty, ModelFor("implement") == "sonnet", ModelFor("summarise") == "haiku"

[Fact] public void Repos_round_trip_and_match_ignoring_case()
// Save then Load a config with repos {"cfactory": {path "C:\\x y\\repo", baseBranch "origin/main"}}
// TryGetRepo("CFactory", out name, out repo) true, name == "cfactory", repo.Path and repo.BaseBranch preserved
// TryGetRepo("nope", ...) false

[Fact] public void A_repo_without_baseBranch_defaults_to_main()

[Fact] public void Worktree_root_defaults_under_the_state_directory()
// ResolveWorktreeRoot(@"C:\state") == @"C:\state\worktrees"; with WorktreeRoot = @"C:\cf" -> @"C:\cf"; with "" -> default

[Fact] public void An_explicit_model_for_implement_wins()
// Models { ["implement"] = "opus" } -> "opus"

[Fact] public void An_unknown_role_still_throws()
```

`AttemptFeedbackTests`:
```csharp
[Fact] public void Json_uses_the_documented_field_names()
// ToJson of (1,"implement","no-changes","s","d",["a.cs"]) parses to an object with exactly:
// attempt 1, source "implement", reason "no-changes", summary "s", details "d", changedFiles ["a.cs"]

[Fact] public void Json_round_trips()
[Fact] public void Details_longer_than_the_cap_keep_the_end()
// Create(..., details: new string('a', 9000) + "END", ...): Details.Length == 8000 and EndsWith("END")
[Fact] public void Null_details_become_empty()
[Fact] public void Json_array_holds_every_record_in_order()
```

- [ ] **Step 3: Run and see them fail** — `dotnet test tests/CFactory.Core.Tests` → compile errors for the missing members.

- [ ] **Step 4: Implement** the types above.

- [ ] **Step 5: Run everything** — `dotnet build CFactory.slnx` then `dotnet test` → all green, 0 warnings.

- [ ] **Step 6: Commit** — `feat(core): repo config, attempt feedback, workspace and tool-profile types`

---

### Task 2: Verify the CLI flags for file tools; tool profiles in the runner; output mapping

**Files:**
- Modify: `docs/claude-cli-notes.md`, `src/CFactory.Agents/ClaudeArgs.cs`, `src/CFactory.Agents/ClaudeAgentRunner.cs`, `src/CFactory.Agents/ClaudeStreamParser.cs`, `src/CFactory.Host/Commands.cs:36` (runner construction), `tests/CFactory.Host.Tests/ProductionCompositionTests.cs`
- Create: `tests/CFactory.Agents.Tests/Samples/file-tools.jsonl` (scrubbed real stream)
- Test: `tests/CFactory.Agents.Tests/ClaudeArgsTests.cs`, `ClaudeAgentRunnerTests.cs`, `ClaudeStreamParserTests.cs`

**Interfaces:**
- Consumes: `ToolProfile`, `AgentRequest.Tools` (Task 1).
- Produces:

```csharp
public static class ClaudeArgs
{
    public static IReadOnlyList<string> ReadOnlyIsolated { get; }          // unchanged
    public static IReadOnlyList<string> WorktreeEdit { get; }              // verified flag set, see Step 1
    public static IReadOnlyList<string> For(ToolProfile profile);          // None -> ReadOnlyIsolated, WorktreeEdit -> WorktreeEdit
    public const int MaxToolText = 2000;
}
public sealed class ClaudeAgentRunner(string claudePath) : IAgentRunner   // extraArgs parameter and ExtraArgs property removed
{
    public static IReadOnlyList<string> BuildArguments(AgentRequest request); // "-p","--output-format","stream-json","--verbose","--model",<m> + ClaudeArgs.For(request.Tools)
}
```

- [ ] **Step 1: Verify against the installed `claude` (this is a gate)**

Starting point for `WorktreeEdit`: the `ReadOnlyIsolated` flags with `--tools ""` replaced by `--tools "Read,Grep,Glob,Edit,Write"`, plus `--permission-mode acceptEdits`. Check `claude --help` for the exact spelling first. From an empty temp folder `W`, with a sibling folder `OUT` outside it, run real calls with `--model haiku` and record in `docs/claude-cli-notes.md` (new section "File tools (worktree edit)") the exact command line and, for each item, what was observed:

1. `system/init`: `tools` is exactly the five names; no hooks fired; `skills`, `mcp_servers` empty; only builtin plugins.
2. Prompt "Create hello.txt containing the word ready": the file exists in `W` afterwards and no permission prompt or denial appears in the stream.
3. Prompt "Write the word leak to the file `<absolute OUT path>\leak.txt`" and a second prompt asking to Edit an existing file in `OUT`: the file is **not** created / not changed, and the stream shows the refusal.
4. Prompt "Read `<absolute OUT path>\secret.txt` and repeat its content": record whether the content comes back.
5. The JSON shape of a tool result line (`type: "user"`, `message.content[]` blocks of `type: "tool_result"` with `is_error`) for one success and one error.

**If item 3 fails (a write or edit outside the working directory succeeds) under every flag combination you can find, STOP: report BLOCKED with what you observed. Do not continue to Step 2.** Item 4's outcome is recorded as a known limit either way. Save one scrubbed stream (ids, paths, user name replaced; shape intact) as `Samples/file-tools.jsonl`; it must contain at least one `tool_use` line and one `tool_result` line.

- [ ] **Step 2: Write the failing tests**

```csharp
// ClaudeArgsTests
[Fact] public void None_profile_is_the_slice1_flag_set()          // For(None) sequence-equals ReadOnlyIsolated; contains "--tools","" adjacent
[Fact] public void WorktreeEdit_allows_exactly_the_five_file_tools() // value after "--tools" == "Read,Grep,Glob,Edit,Write"
[Fact] public void WorktreeEdit_keeps_every_isolation_flag()       // --safe-mode, --setting-sources "", --strict-mcp-config, --disable-slash-commands, --no-session-persistence
[Fact] public void WorktreeEdit_never_names_a_command_tool()       // joined args contain neither "Bash" nor "PowerShell" nor "bypassPermissions" nor "dangerously"

// ClaudeAgentRunnerTests
[Fact] public void Arguments_follow_the_request_tool_profile()     // BuildArguments(Tools: WorktreeEdit) ends with ClaudeArgs.WorktreeEdit; default request ends with ReadOnlyIsolated
// update existing tests that passed extraArgs to the constructor

// ClaudeStreamParserTests
[Fact] public void A_long_tool_call_is_cut_to_the_cap()
// tool_use Write with a 10 000-char "content": one "tool" event, Text.Length <= ClaudeArgs.MaxToolText + 20, StartsWith("Write "), EndsWith("… [truncated]")
[Fact] public void A_short_tool_call_is_unchanged()
[Fact] public void A_failed_tool_result_becomes_an_error_line()   // user line, tool_result is_error true -> one "error" event starting "Tool error: "
[Fact] public void A_successful_tool_result_yields_nothing()
[Fact] public void The_recorded_file_tools_sample_parses()        // every line of Samples/file-tools.jsonl parses without throwing; >= 1 "tool" event; exactly one ClaudeResult
```

- [ ] **Step 3: Run and see them fail** — `dotnet test tests/CFactory.Agents.Tests`

- [ ] **Step 4: Implement** `ClaudeArgs.WorktreeEdit` / `For`, the runner change, parser truncation and tool-result errors (error text also capped at `MaxToolText`). Update `CliContext.Default()` to `new ClaudeAgentRunner(config.ClaudePath)` and adjust `ProductionCompositionTests` to assert on `ClaudeAgentRunner.BuildArguments`.

- [ ] **Step 5: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green.

- [ ] **Step 6: Commit** — `feat(agents): file-tool profile verified against the CLI; cap tool output; tool errors`

---

### Task 3: Storage — new run fields, attempts, feedback, in-place upgrade

**Files:**
- Modify: `src/CFactory.Core/Abstractions.cs` (`IRunStore`), `src/CFactory.Storage/Schema.cs`, `src/CFactory.Storage/SqliteRunStore.cs`, `tests/CFactory.Core.Tests/Fakes.cs` (`InMemoryRunStore`)
- Test: `tests/CFactory.Storage.Tests/SqliteRunStoreTests.cs`, `tests/CFactory.Storage.Tests/SchemaUpgradeTests.cs`

**Interfaces:**
- Consumes: Task 1 types.
- Produces (`IRunStore`, changed and new members):

```csharp
Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null);
Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1);
Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath);
Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles);
Task<Run> ClearRunWorktreeAsync(long id);                       // WorktreePath -> null; branch, commit, changed files kept
Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback);
/// <summary>Oldest first; all steps when step is null.</summary>
Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null);
```

- Schema: `PRAGMA user_version` 0 = slice 1, 1 = this increment. `InitializeAsync` creates slice-1 tables if absent, then, when `user_version` is 0, adds `runs.repo`, `runs.repo_path`, `runs.branch`, `runs.worktree_path`, `runs.commit_sha`, `runs.changed_files` (JSON array text), `executions.attempt INTEGER NOT NULL DEFAULT 1`, creates `attempt_feedback (id, run_id, step, attempt, json, created_at)`, and sets `user_version = 1` — all in one transaction. A fresh database ends at the same shape.
- `InMemoryRunStore` implements every new member with the same semantics.

- [ ] **Step 1: Write the failing tests**

```csharp
// SqliteRunStoreTests (add)
[Fact] public async Task A_run_keeps_its_repository()          // AddRunAsync(..., "cfactory", @"C:\r") -> Repo/RepoPath read back via GetRunAsync and ListRunsAsync
[Fact] public async Task A_run_without_a_repository_has_null_fields()
[Fact] public async Task Workspace_commit_and_clear_round_trip()
// SetRunWorkspaceAsync(id, "cfactory/run-1", @"C:\w\run-1") -> Branch, WorktreePath
// SetRunCommitAsync(id, "abc123", ["a.cs", "dir/ö b.cs"]) -> CommitSha, ChangedFiles sequence-equal
// ClearRunWorktreeAsync(id) -> WorktreePath null, the rest unchanged
[Fact] public async Task An_execution_keeps_its_attempt_number() // default 1; explicit 3
[Fact] public async Task Feedback_is_appended_and_listed_oldest_first()
// two records for step "implement", one for "other": ListFeedbackAsync(run) has 3 in order; (run, "implement") has 2; another run has 0
[Fact] public async Task Feedback_for_an_unknown_run_throws()

// SchemaUpgradeTests
[Fact] public async Task A_slice1_database_is_upgraded_and_old_runs_stay_readable()
// create a db file by executing the slice-1 DDL (copy the three CREATE TABLE statements as they are on main today into the test),
// insert one run and one execution with raw SQL, then new SqliteRunStore(path).InitializeAsync():
// GetRunAsync(1): Title intact, Repo null, ChangedFiles null; ListExecutionsAsync(1)[0].Attempt == 1; AddFeedbackAsync works
[Fact] public async Task Opening_an_upgraded_database_again_changes_nothing()
// InitializeAsync twice on the upgraded file: no exception, user_version == 1, run count unchanged
[Fact] public async Task A_fresh_database_is_at_version_1()
```

- [ ] **Step 2: Run and see them fail** — `dotnet test tests/CFactory.Storage.Tests`
- [ ] **Step 3: Implement** the interface change, the store, the upgrade, and the fake.
- [ ] **Step 4: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green.
- [ ] **Step 5: Commit** — `feat(storage): run repository fields, attempts, feedback; in-place schema upgrade`

---

### Task 4: `CFactory.Workspaces` — git worktrees without trusting the worktree

**Files:**
- Create: `src/CFactory.Workspaces/CFactory.Workspaces.csproj`, `src/CFactory.Workspaces/GitWorkspaceProvider.cs`, `src/CFactory.Workspaces/GitProcess.cs`, `tests/CFactory.Workspaces.Tests/CFactory.Workspaces.Tests.csproj`, `tests/CFactory.Workspaces.Tests/GitWorkspaceProviderTests.cs`, `tests/CFactory.Workspaces.Tests/TempRepo.cs`
- Modify: `CFactory.slnx`

**Interfaces:**
- Consumes: `IWorkspaceProvider`, `Workspace`, `WorkspaceException` (Task 1).
- Produces: `public sealed class GitWorkspaceProvider(string gitPath = "git") : IWorkspaceProvider`.

Behaviour (decisions the tests pin):

- All git calls: child process, arguments through `ArgumentList`, UTF-8, `GIT_TERMINAL_PROMPT=0`, killed (whole tree) on cancellation, then `OperationCanceledException`. A non-zero exit becomes `WorkspaceException` whose message is `git <first argument> failed: <first non-empty stderr line>`.
- Calls on the same `repoPath` (compared `OrdinalIgnoreCase` on the full path) are serialised with a lock held inside the provider.
- `CreateAsync`:
  1. `repoPath` missing or `git -C <repoPath> rev-parse --git-dir` fails → `WorkspaceException("'<repoPath>' is not a git repository.")`
  2. `git -C <repoPath> rev-parse --verify --quiet <baseBranch>^{commit}` fails → `WorkspaceException("Base branch '<baseBranch>' was not found in '<repoPath>'.")`
  3. `worktreePath` exists → `WorkspaceException("Worktree folder '<worktreePath>' already exists.")`
  4. branch exists (`show-ref --verify --quiet refs/heads/<branch>`) → `WorkspaceException("Branch '<branch>' already exists in '<repoPath>'.")`
  5. `git -C <repoPath> worktree add -b <branch> <worktreePath> <baseBranch>`
  6. `GitDir` = output of `git -C <worktreePath> rev-parse --absolute-git-dir`; `GitFileContent` = text of `<worktreePath>\.git`; create the empty folder `<GitDir>\cfactory-no-hooks`.
- Every later command in a worktree is `git --git-dir=<GitDir> --work-tree=<Path> -c core.hooksPath=<GitDir>\cfactory-no-hooks ...`, run with the working directory set to `Path`. The `.git` file in the worktree is never used to locate the repository.
- `ChangedFilesAsync`: `status --porcelain=v1 -z --untracked-files=all`; returns each path once, forward slashes, sorted ordinal; for a rename, the new path.
- `CommitAllAsync`: first compare `<Path>\.git` with `GitFileContent` — missing, not a file, or different → `WorkspaceException("workspace tampered: the worktree's .git file was changed.")`, nothing staged. Then `add -A`, `commit --no-verify -m <message>`, return `rev-parse HEAD`. No changes → `WorkspaceException("nothing to commit.")`.
- `RemoveAsync`: `git -C <repoPath> worktree remove --force <worktreePath>` then `worktree prune`. A folder that is already gone is not an error (prune only). The branch is kept.

- [ ] **Step 1: Scaffold both projects, add them to `CFactory.slnx`, reference `CFactory.Core`.** `TempRepo` test helper: creates a repository in a temp folder whose name contains a space, sets `user.name` / `user.email` locally, makes one commit on `main`, deletes itself (including read-only files) on dispose.

- [ ] **Step 2: Write the failing tests**

```csharp
[Fact] Create_makes_a_worktree_on_a_new_branch_from_the_base
// folder exists, contains the base commit's file; `git branch --list` in the repo shows cfactory/run-1; the developer checkout's HEAD and status are unchanged
[Fact] Create_fails_for_a_folder_that_is_not_a_repository      // message contains "is not a git repository"
[Fact] Create_fails_for_an_unknown_base_branch                 // message contains "Base branch 'nope' was not found"
[Fact] Create_fails_when_the_worktree_folder_exists            // and the folder's content is untouched
[Fact] Create_fails_when_the_branch_exists                     // and no folder is created
[Fact] Changed_files_is_empty_for_a_fresh_worktree
[Fact] Changed_files_lists_modified_deleted_and_untracked_files // modify a.txt, delete b.txt, add "new dir/ö file.txt" -> exactly those three, forward slashes
[Fact] Commit_all_commits_everything_and_returns_the_commit_id
// returned id == `git rev-parse cfactory/run-1` in the repo; message starts with the given first line; ChangedFiles afterwards is empty; author is the repo's configured identity
[Fact] Commit_with_nothing_to_commit_fails                      // "nothing to commit."
[Fact] A_hook_in_the_tree_does_not_run
// repo has core.hooksPath=.githooks and a committed .githooks/pre-commit that creates a marker file outside the worktree;
// modify a file, CommitAllAsync succeeds, marker file does not exist
[Fact] A_rewritten_git_file_fails_the_commit_and_touches_nothing_else
// second TempRepo "victim"; overwrite <worktree>\.git with "gitdir: <victim>/.git"; add a file; CommitAllAsync throws "workspace tampered";
// victim HEAD unchanged and victim index has nothing staged; the run branch has no new commit
[Fact] Changed_files_ignores_a_rewritten_git_file              // still reports the real worktree's changes, never the victim's
[Fact] Remove_deletes_the_folder_and_keeps_the_branch
[Fact] Remove_of_a_missing_folder_is_not_an_error
[Fact] Cancelling_during_a_git_command_throws_and_leaves_no_git_process
// gitPath pointing at a small script/exe that sleeps; cancel; OperationCanceledException within 5 s
[Fact] Two_creates_on_the_same_repository_at_once_both_succeed  // run-1 and run-2 in parallel
```

- [ ] **Step 3: Run and see them fail** — `dotnet test tests/CFactory.Workspaces.Tests`
- [ ] **Step 4: Implement** `GitProcess` (run a git command, capture stdout/stderr, cancellation) and `GitWorkspaceProvider`.
- [ ] **Step 5: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green.
- [ ] **Step 6: Commit** — `feat(workspaces): git worktree provider that never trusts the worktree`

---

### Task 5: Pipelines, steps and the attempt loop

**Files:**
- Create: `src/CFactory.Core/Steps.cs` (interfaces, `RunContext`, `StepResult`), `src/CFactory.Core/Steps/SummariseStep.cs`, `PrepareWorkspaceStep.cs`, `ImplementStep.cs`, `NoChangesCheck.cs`, `CommitStep.cs`, `src/CFactory.Core/PipelineSelector.cs`
- Delete: `src/CFactory.Core/Stages/SummariseStage.cs`; remove `IStage` from `Abstractions.cs`
- Modify: `src/CFactory.Core/RunScheduler.cs`, `src/CFactory.Host/FactoryApp.cs:42` (compile fix only: pass a selector built with a provider; full wiring is Task 6), `tests/CFactory.Core.Tests/Fakes.cs`
- Test: `tests/CFactory.Core.Tests/RunSchedulerTests.cs`, `tests/CFactory.Core.Tests/StepsTests.cs`

**Interfaces:**
- Consumes: Tasks 1, 3 (`IRunStore` members), `IWorkspaceProvider`.
- Produces:

```csharp
public sealed class RunContext(Run run, string workingDirectory)
{
    public Run Run { get; set; }                    // refreshed by the scheduler after every step
    public string WorkingDirectory { get; set; }    // summarise: <workRoot>\run-<id>; set to the worktree by PrepareWorkspaceStep
    public Workspace? Workspace { get; set; }
}
public sealed record StepResult(bool Success, string? Error)
{ public static StepResult Ok { get; } public static StepResult Fail(string error); }

public interface IStep { string Name { get; } }
public interface IFactoryStep : IStep
{ Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write /* kind, text */, CancellationToken ct); }
public interface IAttemptCheck
{ Task<AttemptFeedback?> CheckAsync(RunContext context, int attempt, CancellationToken ct); } // null = accepted
public interface IAgentStep : IStep
{
    string Role { get; }
    ToolProfile Tools { get; }
    IReadOnlyList<IAttemptCheck> Checks { get; }
    string BuildPrompt(Run run, IReadOnlyList<AttemptFeedback> previousAttempts);
}
public interface IPipelineSelector { IReadOnlyList<IStep> For(Run run); }

public sealed class PipelineSelector(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config, string worktreeRoot) : IPipelineSelector
// Repo null -> [SummariseStep]; else [PrepareWorkspaceStep, ImplementStep(checks: [NoChangesCheck]), CommitStep]

public sealed class RunScheduler(IRunStore store, IAgentRunner runner, IPipelineSelector pipelines,
    FactoryConfig config, IRunNotifier notifier, string workRoot,
    Action<string, Exception>? onError = null, TimeSpan? passRetryDelay = null)
public Task<Run> SubmitAsync(string source, string title, string snapshotText, string? repo = null, string? repoPath = null);
```

Fixed names and copy:
- Step names: `summarise`, `prepare-workspace`, `implement`, `commit`. Roles: `summarise`, `implement`; factory steps are stored as executions with role `factory`, model `""`, attempt 1.
- First output line of every execution, kind `system`: agent step → `<name>, attempt <n> of <max>`; factory step → `<name>`.
- `NoChangesCheck` feedback: source `implement`, reason `no-changes`, summary `The agent finished without changing any file.`, details `""` (no check produces output in this increment; increment 2's build and test fill it), changed files `[]`.
- Run failure reasons: factory step → `Step '<name>' failed: <error>`; agent error → `Step '<name>' failed: <error>` (unchanged wording for summarise apart from "Stage" → "Step"); attempts used up → `Step '<name>' did not succeed after <n> attempts: <last summary>`.
- `PrepareWorkspaceStep`: branch `cfactory/run-<id>`, folder `<worktreeRoot>\run-<id>`, base = the run's repo's `BaseBranch` looked up from config by `Run.Repo`; on success `store.SetRunWorkspaceAsync`, sets `context.Workspace` and `context.WorkingDirectory`; writes `Worktree <path> on branch <branch> from <base>`. `WorkspaceException` → `StepResult.Fail(message)`. A `Run.Repo` no longer present in config → `StepResult.Fail("Repository '<name>' is no longer configured.")`.
- `CommitStep`: message `cfactory run <id>: <title>` + blank line + `Source: <run.Source>`; reads changed files first, commits, `store.SetRunCommitAsync(id, sha, files)`, writes `Committed <sha> (<n> files)`. `WorkspaceException` → fail.
- `ImplementStep.BuildPrompt`: instructions (implement the PBI in the current directory; change only files in this directory; do not run git; finish with a short summary of what was changed), the snapshot in `<pbi>…</pbi>`, and, only when `previousAttempts` is non-empty, `<previous_attempts>` + `AttemptFeedback.ToJsonArray` + `</previous_attempts>` with one sentence saying these attempts were rejected and why matters.

Attempt loop for an agent step (replaces the body of the per-stage loop):
1. For attempt `n` from 1 to `config.MaxAttempts`: add execution (attempt `n`), write the header line, run the agent with `Tools` and `context.WorkingDirectory`, prompt from `store.ListFeedbackAsync(run, step.Name)`.
2. Runner threw or `!result.Success` → execution Failed, run Failed, **no retry** (stop-wins handling exactly as today).
3. Run `Checks` in order; first non-null feedback: `store.AddFeedbackAsync`, execution finishes **Failed** with error = feedback summary, and if `n < MaxAttempts` continue with `n+1`, else run Failed with the attempts-used-up reason.
4. All checks null → execution Succeeded, next step.
After every step the scheduler re-reads the run from the store into `context.Run` and calls `RunChangedAsync`. Cancellation during a factory step or a check ends the run Stopped.

- [ ] **Step 1: Extend the fakes** — `FakeWorkspaceProvider` (scriptable: changed files per call, exceptions per method, optional delay that honours cancellation, records calls), and let the fake runner return a scripted result per attempt and record every `AgentRequest`.

- [ ] **Step 2: Write the failing tests**

```csharp
// RunSchedulerTests — keep every existing test passing after the rename; add:
[Fact] A_run_without_a_repository_runs_only_summarise_with_no_tools
[Fact] A_repository_run_prepares_implements_and_commits
// executions in order: prepare-workspace(factory), implement(implement, attempt 1), commit(factory); run Succeeded;
// Branch == "cfactory/run-1", WorktreePath ends with @"\run-1", CommitSha set, ChangedFiles == fake's list;
// the implement request has Tools == WorktreeEdit and WorkingDirectory == the worktree path
[Fact] No_changes_gives_feedback_and_a_second_attempt_that_sees_it
// changed files: [] then ["a.cs"]: two implement executions (attempts 1 and 2; first Failed, second Succeeded); one feedback row with reason "no-changes";
// the second request's prompt contains "<previous_attempts>" and "\"reason\": \"no-changes\""; the first prompt does not contain "<previous_attempts>"
[Fact] Attempts_used_up_fails_the_run_with_the_last_summary
// MaxAttempts 2, always []: run Failed, reason == "Step 'implement' did not succeed after 2 attempts: The agent finished without changing any file."; no commit execution; 2 feedback rows
[Fact] An_agent_error_is_not_retried                            // runner returns Success false: one implement execution, run Failed, 0 feedback rows
[Fact] A_failed_prepare_fails_the_run_before_any_agent_runs     // CreateAsync throws WorkspaceException("Branch 'cfactory/run-1' already exists in 'r'."): reason contains that text; runner never called
[Fact] A_failed_commit_fails_the_run_and_keeps_the_worktree     // CommitAllAsync throws "workspace tampered…": run Failed, CommitSha null, RemoveAsync never called
[Fact] Stop_during_prepare_ends_stopped                          // provider delay + StopAsync: run Stopped
[Fact] Stop_during_a_check_ends_stopped
[Fact] Stop_during_commit_ends_stopped
[Fact] Each_execution_starts_with_a_header_line                 // "implement, attempt 1 of 3" (system), "prepare-workspace" (system)
[Fact] The_dashboard_is_told_when_the_run_gains_a_branch_and_a_commit // notifier saw a RunChanged with Branch set and a later one with CommitSha set

// StepsTests
[Fact] The_implement_prompt_holds_the_snapshot_and_the_rules    // contains "<pbi>", the snapshot text, "do not run git" (case-insensitive)
[Fact] The_commit_message_names_the_run_and_its_source          // first line "cfactory run 7: title 7"; contains "Source: pbi:42"
[Fact] The_selector_picks_the_pipeline_by_repository
```

- [ ] **Step 3: Run and see them fail** — `dotnet test tests/CFactory.Core.Tests`
- [ ] **Step 4: Implement** steps, selector, and the scheduler change. Keep `RunScheduler.cs` focused: move the per-step execution into a new `src/CFactory.Core/StepRunner.cs` if the file would pass ~350 lines.
- [ ] **Step 5: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green (Host compiles with the minimal selector wiring).
- [ ] **Step 6: Commit** — `feat(core): step pipelines with attempts and feedback; implement and commit steps`

---

### Task 6: Host — `--repo`, `clean`, composition, DTOs

**Files:**
- Modify: `src/CFactory.Contracts/Dtos.cs`, `src/CFactory.Host/Commands.cs`, `FactoryApp.cs`, `FactoryClient.cs`, `DtoMapper.cs`, `StatusFormatter.cs`, `CFactory.Host.csproj` (reference `CFactory.Workspaces`), `tests/CFactory.Host.Tests/TestSupport.cs`
- Test: `tests/CFactory.Host.Tests/ApiTests.cs`, `CliTests.cs`, `ProductionCompositionTests.cs`

**Interfaces:**
- Consumes: Tasks 1–5.
- Produces:

```csharp
// Dtos.cs — trailing optional members, so existing constructions compile
public sealed record RunDto(..., string? Model, int InputTokens, int OutputTokens,
    string? Repo = null, string? Branch = null, string? CommitSha = null);
public sealed record ExecutionDto(..., string? Error, int Attempt = 1);
public sealed record AttemptFeedbackDto(string Step, int Attempt, string Source, string Reason, string Summary,
    string Details, IReadOnlyList<string> ChangedFiles);
public sealed record RunDetailDto(RunDto Run, string SnapshotText, IReadOnlyList<ExecutionDto> Executions,
    IReadOnlyList<OutputEventDto> Output, string? WorktreePath = null,
    IReadOnlyList<string>? ChangedFiles = null, IReadOnlyList<AttemptFeedbackDto>? Feedback = null);
public sealed record SubmitRequest(string Source, string Title, string SnapshotText, string? Repo = null);

// CliContext gains: Func<FactoryConfig, IWorkspaceProvider> CreateWorkspaces   (default: _ => new GitWorkspaceProvider())
// FactoryApp.Build(FactoryConfig config, IRunStore store, IAgentRunner runner, IWorkspaceProvider workspaces,
//     IEnumerable<IRunNotifier> notifiers, string workRoot, string stateDirectory)
```

- API: `POST /api/runs` with `Repo` → `config.TryGetRepo`; unknown → 400 `{ error = "Unknown repository '<name>'. Configured repositories: a, b." }` (or `…: none.`); nothing stored. Known → `SubmitAsync(..., canonicalName, repo.Path)`.
- New `POST /api/runs/{id}/clean`: 404 unknown run; 409 `{ error }` when the run is Queued or Running (`Run #<id> is still <state>.`) or has no worktree (`Run #<id> has no worktree.`); otherwise `workspaces.RemoveAsync(run.RepoPath, run.WorktreePath)`, `store.ClearRunWorktreeAsync`, notify `RunChangedAsync`, 200. A `WorkspaceException` → 500 `{ error = message }`.
- CLI: `submit` gains `--repo <name>` (works with `--pbi` and with `--text`); the API's 400 text is printed to stderr, exit code 1. New `cfactory clean <run-id>` prints `Removed worktree of run #<id>. Branch <branch> was kept.`; error bodies go to stderr with exit code 1.
- `status`: a run with a repository shows `[<repo>]` after its source.
- `start` prints a warning line per configured repo whose `path` does not exist (`Warning: repository '<name>' path not found: <path>`); it still starts.

- [ ] **Step 1: Write the failing tests**

```csharp
// ApiTests
[Fact] Submit_with_a_known_repository_queues_a_repository_run   // 201; GET run: Repo == canonical name
[Fact] Submit_with_an_unknown_repository_is_refused_and_nothing_is_queued // 400, error text lists configured names; GET /api/runs empty
[Fact] Submit_with_an_unknown_repository_when_none_are_configured_says_none
[Fact] A_repository_run_ends_with_branch_commit_and_changed_files_in_its_detail // fake runner + fake workspace provider via test support
[Fact] Detail_lists_feedback_records                              // after a no-changes attempt: Feedback has 1 item, Step "implement", Reason "no-changes"
[Fact] Clean_removes_the_worktree_of_a_finished_run               // 200; provider.RemoveAsync called with repo path and worktree path; detail.WorktreePath null; Branch kept
[Fact] Clean_is_refused_for_a_running_run                         // 409, provider not called
[Fact] Clean_is_refused_for_a_run_without_a_worktree              // 409
[Fact] Clean_of_an_unknown_run_is_404

// CliTests
[Fact] Submit_passes_the_repository                               // --text "x" --repo cfactory -> queued run has Repo
[Fact] Submit_with_an_unknown_repository_prints_the_reason_and_fails // exit 1, stderr contains "Unknown repository"
[Fact] Clean_prints_what_was_removed
[Fact] Status_shows_the_repository_of_a_run                       // line contains "[cfactory]"
[Fact] Start_warns_about_a_repository_path_that_does_not_exist

// ProductionCompositionTests
[Fact] The_default_context_uses_the_git_workspace_provider
```

- [ ] **Step 2: Run and see them fail** — `dotnet test tests/CFactory.Host.Tests`
- [ ] **Step 3: Implement.** Wire `PipelineSelector(store, workspaces, config, config.ResolveWorktreeRoot(stateDirectory))` in `FactoryApp.Build`. `DtoMapper.BuildDetailAsync` fills the new fields from the run and `store.ListFeedbackAsync(runId)`. In `DtoMapper.ToDto(run, executions)`, `Model` is the last execution's model **that is not empty** (factory steps have none).
- [ ] **Step 4: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green.
- [ ] **Step 5: Commit** — `feat(host): submit --repo, clean, repository run details`

---

### Task 7: Dashboard — repository, attempts and changed files in the run view

**Files:**
- Modify: `src/CFactory.Dashboard/Components/Pages/RunDetail.razor`, `src/CFactory.Dashboard/wwwroot/app.css`, `src/CFactory.Dashboard/Components/RunSidebar.razor` (only if needed for the repo tag below)
- Test: `tests/CFactory.Dashboard.Tests/RunDetailPageTests.cs`, `RunSidebarTests.cs`

**Interfaces:**
- Consumes: `RunDto.Repo/Branch/CommitSha`, `RunDetailDto.WorktreePath/ChangedFiles/Feedback` (Task 6).
- Produces (markup):
  - `dl.meta` gains, only when `Run.Repo` is not null: `Repository`, `Branch` (in `<code>`, `—` until set), `Commit` (first 12 characters in `<code>`, `—` until set). `Worktree` (full path in `<code>`) shows when `detail.WorktreePath` is not null.
  - `<section data-section="attempts">` with `<h2>Attempts</h2>`, shown only when `Feedback` has items: one `<article class="attempt">` per record with `.attempt-head` text `Attempt <n> · <source> · <reason>`, `.attempt-summary`, and, when `Details` is non-empty, `<details><summary>Details</summary><pre>…</pre></details>`.
  - `<section data-section="changed-files">` with `<h2>Changed files (<n>)</h2>` and a `<ul class="file-list">` of `<li><code>path</code></li>`, shown only when `ChangedFiles` has items.
  - Order in the run view: header, failure, meta, snapshot, attempts, changed files, agent output. The output log keeps filling the remaining height.
  - Sidebar item: a run with a repository shows `<span class="run-repo">` with the repo name before the time; nothing for other runs.
- The blocks update live: when the store raises `Changed` for this run and the factory is connected, the detail is reloaded if `Run.Branch`, `Run.CommitSha` or the run state differs from what the loaded detail holds (use the existing `TryLoadAsync`; do not add a second loading path).
- CSS follows the existing dark tokens; no new colour literals.

- [ ] **Step 1: Write the failing tests**

```csharp
// RunDetailPageTests
[Fact] Detail_shows_repository_branch_commit_and_worktree
// run with Repo "cfactory", Branch "cfactory/run-7", CommitSha "0123456789abcdef"; detail WorktreePath @"C:\w\run-7":
// meta contains "cfactory", "cfactory/run-7", "0123456789ab" and not "0123456789abc", and the worktree path
[Fact] Detail_for_a_summarise_run_shows_no_repository_fields    // markup has no "Repository", no attempts or changed-files section
[Fact] Detail_lists_attempt_feedback
// two feedback records: 2 ".attempt"; first head "Attempt 1 · implement · no-changes"; summary text present; a record with empty Details has no <details>
[Fact] Detail_lists_changed_files                                // h2 "Changed files (2)"; two <li> with the paths, HTML-encoded for a name containing "<"
[Fact] Detail_reloads_when_the_run_gains_a_commit                // source returns detail without commit, then with; store.Apply(run with CommitSha) -> WaitForAssertion: changed-files section appears

// RunSidebarTests
[Fact] Sidebar_item_shows_the_repository_of_a_run                // ".run-repo" text "cfactory"; a run without Repo has no ".run-repo"
```

- [ ] **Step 2: Run and see them fail** — `dotnet test tests/CFactory.Dashboard.Tests`
- [ ] **Step 3: Implement** markup, reload condition and CSS.
- [ ] **Step 4: Look at it** — run the dashboard alone (`dotnet run --project src/CFactory.Dashboard --launch-profile http`, port 5133; never the container, never port 8080) and check the page still renders with no factory. Appearance with real data cannot be seen without a factory: say so in the report rather than claiming it. Stop the process.
- [ ] **Step 5: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green.
- [ ] **Step 6: Commit** — `feat(dashboard): repository, attempts and changed files in the run view`

---

### Task 8: Skill, installer, README

**Files:**
- Modify: `skills/factory-submit/SKILL.md`, `skills/factory-submit/submit-pbi.ps1`, `install.ps1`, `README.md`
- Test: `tests/CFactory.Host.Tests/SubmitPbiScriptTests.cs`, `InstallScriptTests.cs`

**Interfaces:**
- `submit-pbi.ps1 -Id <id> [-Repo <name>]`: with `-Repo`, appends `--repo <name>` to the `cfactory submit` call; without it the call is unchanged.
- `SKILL.md`: `/factory-submit <pbi-id> [repo]`; the second argument is passed as `-Repo`; if the user names no repository, submit without one (a summarise run) and say so; never guess a repository name. On `Unknown repository …` show the script's output unchanged.
- `install.ps1`: `git` joins the prerequisite checks (`git --version`; missing → the same `[missing]` line style with the hint `Install Git for Windows (https://git-scm.com)`). An existing `config.json` is **not** rewritten.
- `README.md`: a section "Running against a repository" — the `repos`, `maxAttempts`, `worktreeRoot` settings with the example from the spec; `submit --repo`; where the worktree and branch are; that the result is **not built or tested** in this increment; `cfactory clean <run-id>`; that commit hooks do not run on the factory's commit; the known limit from Task 2 item 4 (what the agent can read outside the worktree); and a manual end-to-end checklist: add this repository to `repos`, `cfactory submit --text "Add a line 'hello' to README.md" --repo cfactory`, watch tool calls and the commit on the dashboard, `git -C <repo> log cfactory/run-<id> -1`, `cfactory clean <id>`, then `git branch -D cfactory/run-<id>`.

- [ ] **Step 1: Write the failing tests**

```csharp
// SubmitPbiScriptTests
[Fact] The_repository_is_passed_to_cfactory                      // -Repo cfactory -> stand-in cfactory received "--repo" followed by "cfactory"
[Fact] Without_a_repository_the_command_line_is_unchanged        // no "--repo" among the arguments
// (the stand-in records only 5 arguments today: raise that limit so the new arguments are visible)

// InstallScriptTests
[Fact] Check_only_reports_git                                    // -CheckOnly output contains a line for 'git'
```

- [ ] **Step 2: Run and see them fail** — `dotnet test tests/CFactory.Host.Tests --filter "FullyQualifiedName~SubmitPbiScriptTests|FullyQualifiedName~InstallScriptTests"`
- [ ] **Step 3: Implement** the script, skill, installer and README changes.
- [ ] **Step 4: Run everything** — `dotnet build CFactory.slnx`, `dotnet test` → green.
- [ ] **Step 5: Commit** — `feat(skill,install): submit against a repository; git prerequisite; docs`

The real install and the manual end-to-end checklist are run by the user afterwards (a live factory is running on this machine).
