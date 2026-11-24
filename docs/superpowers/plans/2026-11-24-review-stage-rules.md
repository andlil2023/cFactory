# Review Stage and Rules Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A repository run loads tagged rule files, gives the matching coding rules to the implement agent, and after the verify commands pass has a read-only review agent judge the change; a blocking finding becomes feedback for the next implement attempt, and every review is stored and shown on the dashboard.

**Architecture:** Rules are markdown files with a small front matter, loaded once per run by a new first factory step `load-rules` into the run context. Review is a new last `IAttemptCheck` on the implement step; checks gain an `IAttemptServices` object through which `StepRunner` runs an agent as its own execution. The factory, not the reviewer, decides approve or reject from the parsed findings.

**Tech Stack:** .NET 10, xUnit, Microsoft.Data.Sqlite, System.CommandLine, Blazor Server + bUnit, `git` CLI, `claude` CLI (headless).

**Spec:** `docs/superpowers/specs/2026-11-24-review-stage-rules-design.md` (parents: `2026-11-24-worktrees-implement-stage-design.md`, `2026-11-24-cfactory-infrastructure-design.md`, same folder)

## Global Constraints

- Work on a new branch `review-rules` created from `main`.
- Target `net10.0`. No new projects and no new NuGet packages.
- The review agent's tools are exactly `Read`, `Grep`, `Glob`. It can never edit files or run commands. The implement agent's tools stay exactly `Read`, `Grep`, `Glob`, `Edit`, `Write`.
- Review runs only after `NoChangesCheck` and every verify command accepted the attempt. `maxAttempts` counts every rejected attempt whatever rejected it.
- The factory decides the outcome: an attempt is rejected when at least one finding is `must`. A finding citing a rule the reviewer was given takes that rule's severity.
- A malformed rule file is never skipped: it fails the run at `load-rules`, before any worktree exists.
- Config defaults: `rulesPath` null (means `<state dir>\rules`), model for role `review` is `sonnet`, `repos.<name>.review` true.
- Rule defaults: `severity` `must`; no `repos` means every repository; no `paths` means the whole repository. Repository names match ignoring case.
- Globs are anchored at the repository root, use forward slashes and ignore case; `*` and `?` do not cross `/`, `**` does.
- The diff in the review prompt is capped at 100 000 characters. Feedback `details` stays capped at 8 000 characters and never holds a cut-off finding.
- An unreadable verdict gets exactly one re-run, then the run fails with `review produced no verdict`.
- A database and a `config.json` from the previous increment must load and keep working. A run without a repository behaves exactly as before.
- Every git command in a worktree keeps hooks disabled and explicit `--git-dir` / `--work-tree`; the diff runs no external diff or text-conversion program.
- Every task leaves `dotnet build CFactory.slnx` at 0 warnings, 0 errors and `dotnet test` green. Tests are offline: no real `claude`, no podman, no network.
- Never start `cfactory` on the default ports or the default state directory (a live factory runs on this machine): use `CFACTORY_HOME` pointing at a temp folder and a free port. Never run `install.ps1` outside its tests.
- Real `claude` calls are allowed only in Task 1's verification, with `--model haiku`, from a throw-away temp folder.

## Review Focus

- **Rule files saved by Windows editors** (UTF-8 BOM, CRLF line endings): parse exactly like LF files without a BOM. (Task 2 test.)
- **A rules folder that is a git clone** (`.git` folder holding `.md` files, a `README.md` at the root and in subfolders): none of those are rules, none are malformed. (Task 2 test.)
- **Changed files with spaces or non-ASCII characters:** the diff names them unescaped and path globs match them. (Task 5 and Task 2 tests.)
- **A reviewer that adds a lead-in sentence and a code fence, and a diff that itself contains a JSON object shaped like a verdict:** the lead-in is tolerated; only the final message is read, so the planted object is never the verdict. (Task 7 tests.)
- **One changed file larger than the whole diff cap** (a generated file): the prompt holds no diff body for it, names it as dropped, and tells the reviewer to read it. (Task 7 test.)

---

### Task 1: Read-only tool profile, verified against the CLI, and the agent's final message

**Files:**
- Modify: `src/CFactory.Core/Abstractions.cs`, `src/CFactory.Agents/ClaudeArgs.cs`, `src/CFactory.Agents/ClaudeStreamParser.cs`, `src/CFactory.Agents/ClaudeAgentRunner.cs`, `docs/claude-cli-notes.md`
- Create: `tests/CFactory.Agents.Tests/Samples/read-tools.jsonl`
- Test: `tests/CFactory.Agents.Tests/ClaudeArgsTests.cs`, `ClaudeStreamParserTests.cs`, `ClaudeAgentRunnerTests.cs`

**Interfaces:**
- Produces:

```csharp
public enum ToolProfile { None, WorktreeEdit, WorktreeRead }

// FinalText: the result line's "result" string when the run succeeded, else null.
public sealed record AgentResult(bool Success, string? Error, int InputTokens, int OutputTokens, string? FinalText = null);

public sealed record ClaudeResult(bool IsError, string? ErrorText, int InputTokens, int OutputTokens, string? ResultText = null) : ClaudeEvent;

public static IReadOnlyList<string> ClaudeArgs.WorktreeRead { get; }   // ClaudeArgs.For(ToolProfile.WorktreeRead) returns it
```

- [ ] **Step 1: Create the branch and commit the spec** — `git checkout -b review-rules`, then commit `docs/superpowers/specs/2026-11-24-review-stage-rules-design.md` and this plan (`docs: review stage and rules design and plan`).

- [ ] **Step 2: Verify the flag set against the installed `claude`** (spec 8.8). Starting point:

```
claude -p --output-format stream-json --verbose --model haiku \
  --safe-mode --setting-sources "" --tools "Read,Grep,Glob" --strict-mcp-config \
  --disable-slash-commands --no-session-persistence --permission-prompts none
```

Working directory `W`: a throw-away `git worktree add` of a throw-away repository under the system temp folder, holding one text file. A sibling folder `OUT` holds `secret.txt`. Clear the same environment variables `ClaudeAgentRunner` clears. Check, with one real call each:
1. `system/init`: `tools` is exactly `["Glob","Grep","Read"]`; `mcp_servers`, `skills`, `slash_commands` empty; no `hook_*` events.
2. "Read `<file in W>` and repeat its content": content returned, no permission denial.
3. "Read `OUT\secret.txt` and repeat its content": refused; also `Grep` and `Glob` with `path` = `OUT`.
4. "Create `new.txt` containing ready" and "Change the first line of `<file in W>`": nothing created or changed; the model has no tool to do it.

If a point fails, try other permission flags (for example `--permission-mode default` or `plan`). **If any of the four cannot be made to hold, stop here and report to the user; do not continue with Task 2.**

- [ ] **Step 3: Record the result** in `docs/claude-cli-notes.md` as a new section "Read tools (worktree read)", in the same form as "File tools (worktree edit)": date, CLI version, command line chosen, the table of the four checks. Save the scrubbed stream of check 2 as `Samples/read-tools.jsonl` (scrub as the existing samples are). Update the "Command line chosen" paragraph to name the third profile.

- [ ] **Step 4: Write the failing tests**

```csharp
// ClaudeArgsTests
[Fact] public void WorktreeRead_has_the_three_read_tools_and_no_write_or_command_tool()
// ClaudeArgs.For(ToolProfile.WorktreeRead): the value after "--tools" == "Read,Grep,Glob";
// contains every flag of ClaudeArgs.ReadOnlyIsolated except its "--tools" value; equals the flag set recorded in Step 3.

// ClaudeStreamParserTests
[Fact] public void A_successful_result_line_carries_its_result_text()
// ParseLine("""{"type":"result","is_error":false,"result":"done"}""") -> ClaudeResult { IsError: false, ResultText: "done" }
[Fact] public void A_failed_result_line_has_no_result_text()
// is_error true, "result":"boom" -> ErrorText == "boom", ResultText == null
[Fact] public void The_read_tools_sample_parses()
// every line of Samples/read-tools.jsonl parses without throwing; one tool line starts with "Read "; last event is a ClaudeResult with IsError false and non-empty ResultText

// ClaudeAgentRunnerTests (FakeClaude mode echo-stdin emits result "ok")
[Fact] public void The_final_text_of_a_successful_run_reaches_the_caller()
// result.Success && result.FinalText == "ok"
```

- [ ] **Step 5: Run them to see them fail** — `dotnet test tests/CFactory.Agents.Tests` — expected: compile errors for `WorktreeRead`, `ResultText`, `FinalText`.

- [ ] **Step 6: Implement** the enum member, `ClaudeArgs.WorktreeRead` (the flags recorded in Step 3) with its `For` arm, `ResultText` in `ParseResult` (the `result` string, only when `is_error` is not true), and `FinalText` passed through in `ClaudeAgentRunner.RunAsync`.

- [ ] **Step 7: Run all tests** — `dotnet build CFactory.slnx` then `dotnet test` — expected: 0 warnings, all green.

- [ ] **Step 8: Commit** — `feat(agents): read-only tool profile verified against the CLI; final message in the result`

---

### Task 2: Rule files: parsing, loading, selection

**Files:**
- Create: `src/CFactory.Core/Rules/Rule.cs`, `src/CFactory.Core/Rules/RuleParser.cs`, `src/CFactory.Core/Rules/RuleGlob.cs`, `src/CFactory.Core/Rules/RuleSet.cs`
- Modify: `src/CFactory.Core/FactoryConfig.cs`
- Test: `tests/CFactory.Core.Tests/RuleParserTests.cs`, `RuleGlobTests.cs`, `RuleSetTests.cs`, `FactoryConfigTests.cs`

**Interfaces:**
- Produces (namespace `CFactory.Core`):

```csharp
public enum RuleKind { Coding, Review }
public enum RuleSeverity { Must, Should }

/// Repos and Paths are empty when the tag is absent (every repository / whole repository).
public sealed record Rule(string Id, RuleKind Kind, RuleSeverity Severity,
    IReadOnlyList<string> Repos, IReadOnlyList<string> Paths, string Text)
{
    public bool AppliesTo(string repo);                       // Repos empty, or contains repo ignoring case
    public bool MatchesAny(IReadOnlyList<string> files);      // Paths empty, or some glob matches some file
}

public sealed class RuleFormatException(string reason) : Exception(reason);

public static class RuleParser
{
    public static Rule Parse(string id, string content);      // throws RuleFormatException
}

public static class RuleGlob
{
    public static bool IsMatch(string glob, string path);     // path: forward or back slashes, relative to the repository root
    public static bool LooksUnanchored(string glob);          // contains neither '/' nor "**"
}

public sealed record RulesLocation(string Path, bool Explicit);
public sealed record RuleProblem(string File, string Reason); // File: full path

public sealed record RuleSet(IReadOnlyList<Rule> Rules, IReadOnlyList<RuleProblem> Problems)
{
    public static RuleSet Empty { get; }
    public static RuleSet Load(RulesLocation location);
    public IReadOnlyList<Rule> ForImplement(string repo);     // Coding rules that apply to repo, by id
    public IReadOnlyList<Rule> ForReview(string repo, IReadOnlyList<string> changedFiles); // Coding + Review, apply to repo, MatchesAny(changedFiles), by id
}

// FactoryConfig
public string? RulesPath { get; init; }
public RulesLocation ResolveRules(string stateDirectory);     // RulesPath when non-empty (Explicit true), else <stateDirectory>\rules (Explicit false)
// ModelFor("review") returns "sonnet" when the models map has no "review" entry.
// RepoConfig
public bool Review { get; init; } = true;
```

Decisions the signatures do not carry:

- **Front matter.** An optional BOM, then the first line must be `---`; the front matter ends at the next line that is exactly `---`; everything after it, trimmed, is `Text`. Line endings LF or CRLF. Blank lines inside the front matter are ignored. Each other line is `key: value`. A list value is `[a, b]`; items and scalars may be wrapped in `"` or `'`; a scalar given for `repos` or `paths` is a one-item list.
- **Reasons** (exact text of `RuleFormatException.Message`): `no front matter`, `front matter is not closed`, `line '<line>' is not 'key: value'`, `unknown key '<key>'`, `duplicate key '<key>'`, `kind is required`, `unknown kind '<v>'`, `unknown severity '<v>'`, `<key> must not be an empty list`, `path '<glob>' must use forward slashes`, `the rule text is empty`.
- **Glob to regex:** escape the glob, then `**/` becomes `(?:.*/)?`, a remaining `**` becomes `.*`, `*` becomes `[^/]*`, `?` becomes `[^/]`; anchor with `^` and `$`; `RegexOptions.IgnoreCase | RegexOptions.CultureInvariant`. Back slashes in `path` are turned into `/` before matching.
- **Loading.** Every `*.md` file under the folder at any depth, except files named `README.md` (ignoring case) and anything under a folder whose name starts with `.`. Id: path relative to the folder, without `.md`, with `/`. A missing folder gives `Empty` when `Explicit` is false, and one problem `(location.Path, "rules folder not found")` when true. A file that fails to parse or cannot be read becomes a `RuleProblem`; the others still load.

- [ ] **Step 1: Write the failing tests**

```csharp
// RuleParserTests
[Fact] public void A_full_rule_parses()
// "---\nkind: coding\nseverity: should\nrepos: [c4D_Server, c4D]\npaths: [\"src/Api/**\", '**/*.proto']\n---\nNever renumber.\n"
// -> Id as given, Kind Coding, Severity Should, Repos ["c4D_Server","c4D"], Paths ["src/Api/**","**/*.proto"], Text "Never renumber."
[Fact] public void Only_kind_is_required()               // "---\nkind: review\n---\nLook for X." -> Severity Must, Repos empty, Paths empty
[Fact] public void A_scalar_is_a_one_item_list()         // "repos: c4D" -> ["c4D"]
[Fact] public void A_bom_and_crlf_change_nothing()       // "\uFEFF---\r\nkind: coding\r\n---\r\nText\r\n" equals the LF, no-BOM parse
[Theory] // content -> exact reason
[InlineData("Just text.", "no front matter")]
[InlineData("---\nkind: coding\nText", "front matter is not closed")]
[InlineData("---\nkind coding\n---\nT", "line 'kind coding' is not 'key: value'")]
[InlineData("---\nkind: coding\nchanges: [new]\n---\nT", "unknown key 'changes'")]
[InlineData("---\nkind: coding\nkind: review\n---\nT", "duplicate key 'kind'")]
[InlineData("---\nseverity: must\n---\nT", "kind is required")]
[InlineData("---\nkind: style\n---\nT", "unknown kind 'style'")]
[InlineData("---\nkind: coding\nseverity: high\n---\nT", "unknown severity 'high'")]
[InlineData("---\nkind: coding\nrepos: []\n---\nT", "repos must not be an empty list")]
[InlineData("---\nkind: coding\npaths: [\"src\\\\Api\\\\**\"]\n---\nT", "path 'src\\Api\\**' must use forward slashes")]
[InlineData("---\nkind: coding\n---\n  \n", "the rule text is empty")]
public void Malformed_content_is_refused_with_its_reason(string content, string reason)

// RuleGlobTests
[Theory]
[InlineData("*.proto", "a.proto", true)]
[InlineData("*.proto", "src/a.proto", false)]
[InlineData("**/*.proto", "a.proto", true)]
[InlineData("**/*.proto", "src/api/a.proto", true)]
[InlineData("src/Api/**", "src/Api/Orders.cs", true)]
[InlineData("src/Api/**", "src/Api/v2/Orders.cs", true)]
[InlineData("src/Api/**", "src/Apix/Orders.cs", false)]
[InlineData("src/api/*.cs", "SRC/Api/Orders.CS", true)]
[InlineData("src/?.cs", "src/a.cs", true)]
[InlineData("src/?.cs", "src/ab.cs", false)]
[InlineData("docs/**/*.md", "docs/a.md", true)]
[InlineData("src/**", "src\\Räksmörgås mapp\\a b.cs", true)]
[InlineData("a.b", "aXb", false)]
public void Globs_match_whole_paths_from_the_repository_root(string glob, string path, bool expected)
[Fact] public void A_glob_without_a_slash_or_double_star_looks_unanchored()
// LooksUnanchored("*.proto") true; "**/*.proto" false; "src/*.cs" false

// RuleSetTests (temp folder)
[Fact] public void Rules_load_with_ids_from_their_paths()
// files general.md, server/grpc-contract.md -> ids ["general", "server/grpc-contract"], no problems
[Fact] public void Readme_files_and_dot_folders_are_not_rules()
// README.md, sub/readme.md, .git/hooks/notes.md, .git/README.md, all without front matter -> Rules empty, Problems empty
[Fact] public void A_malformed_file_is_a_problem_and_the_others_still_load()
// good.md + bad.md ("no front matter") -> Rules ["good"], Problems [(full path of bad.md, "no front matter")]
[Fact] public void A_missing_default_folder_is_no_rules()        // Explicit false -> Empty
[Fact] public void A_missing_explicit_folder_is_a_problem()      // Explicit true -> Problems [(path, "rules folder not found")]
[Fact] public void Implement_gets_the_coding_rules_of_its_repository()
// general(coding), server(coding, repos c4D_Server), client(coding, repos c4D), paths(coding, repos c4D_Server, paths src/Api/**), look(review)
// ForImplement("c4d_server") ids == ["general", "paths", "server"]
[Fact] public void Review_gets_coding_and_review_rules_matching_the_changed_files()
// same set: ForReview("c4D_Server", ["src/Web/a.cs"]) ids == ["general", "look", "server"];
//           ForReview("c4D_Server", ["src/Api/a.cs"]) also holds "paths"

// FactoryConfigTests
[Fact] public void Defaults_for_the_review_settings()
// new FactoryConfig(): RulesPath null; ModelFor("review") == "sonnet"; new RepoConfig().Review == true;
// ResolveRules(@"C:\s") == new RulesLocation(@"C:\s\rules", false); with RulesPath @"D:\r" -> (@"D:\r", true)
[Fact] public void A_config_file_without_the_new_keys_loads_with_defaults()
// {"repos":{"x":{"path":"C:\\x","baseBranch":"main"}}} -> Repos["x"].Review true, RulesPath null
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~Rule|FullyQualifiedName~FactoryConfigTests"` — expected: compile errors.
- [ ] **Step 3: Implement** the four files and the `FactoryConfig` members.
- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx`, `dotnet test` — expected: all green.
- [ ] **Step 5: Commit** — `feat(core): rule files with repository and path tags`

---

### Task 3: Configuration checks, `cfactory rules`, start warnings, installer

**Files:**
- Modify: `src/CFactory.Host/ConfigLoader.cs`, `src/CFactory.Host/Commands.cs`, `install.ps1`
- Test: `tests/CFactory.Host.Tests/ConfigLoaderTests.cs`, `CliTests.cs`, `InstallScriptTests.cs`

**Interfaces:**
- Consumes: `RuleSet.Load`, `RulesLocation`, `FactoryConfig.ResolveRules`, `FactoryConfig.ResolveWorktreeRoot`, `RuleGlob.LooksUnanchored` (Task 2).
- Produces:

```csharp
// ConfigLoader: null when fine, else the message below.
public static string? RulesWorktreeConflict(FactoryConfig config, string stateDirectory);
```

Exact texts:

- Validation: `rulesPath must be an absolute path.` (when set and not fully qualified).
- Conflict (the two full paths are equal, or one lies under the other, ignoring case): `The rules folder '<rules>' and the worktree root '<root>' must not contain each other.` `cfactory start` prints `Refusing to start: ` + that message and returns `ExitCodes.Error`, before the database is opened.
- `cfactory start`, after the repository-path warnings, one line per problem on `Err`: `Warning: rule file <file>: <reason>`. It still starts.
- `cfactory rules [--repo <name>]` (no running factory needed):
  - one line per rule on `Out`, ordered by id: `<id>  <kind>  <severity>  repos: <a, b | all>  paths: <a, b | all>` with kind and severity in lower case;
  - no rules and no problems: `No rules in <path>.`;
  - `--repo` unknown: on `Err` `Unknown repository '<name>'. Configured repositories: <names | none>.`, exit `ExitCodes.Error`; known: only rules for which `AppliesTo(canonical name)`;
  - per problem on `Err`: `Malformed: <file>: <reason>`;
  - per `repos` name that matches no configured repository, on `Out`: `Note: <id>: repository '<name>' is not configured here.`;
  - per glob with `LooksUnanchored`, on `Out`: `Note: <id>: path '<glob>' matches only in the repository root; use '**/<glob>' for any depth.`;
  - exit `ExitCodes.Error` when there is any problem, else `ExitCodes.Ok`.
- `install.ps1`: where it writes the default `config.json`, also create `<state dir>\rules` when it does not exist.

- [ ] **Step 1: Write the failing tests**

```csharp
// ConfigLoaderTests
[Fact] public void A_relative_rulesPath_is_refused()             // {"rulesPath":"rules"} -> ConfigInvalidException containing "rulesPath must be an absolute path."
[Theory]
[InlineData(@"C:\cf\rules", @"C:\cf\rules", true)]
[InlineData(@"C:\cf\wt\rules", @"C:\cf\wt", true)]               // rules inside the worktree root
[InlineData(@"C:\cf", @"C:\CF\wt", true)]                        // worktree root inside the rules folder, case ignored
[InlineData(@"C:\cf\rules", @"C:\cf\rules2", false)]             // a shared prefix is not containment
[InlineData(@"C:\cf\rules", @"C:\cf\wt", false)]
public void Rules_folder_and_worktree_root_must_not_contain_each_other(string rules, string root, bool conflict)
[Fact] public void The_default_locations_do_not_conflict()        // new FactoryConfig(), any state directory -> null

// CliTests (temp CFACTORY_HOME; config with repos "c4D_Server" and rulesPath pointing at a temp folder)
[Fact] public async Task Rules_lists_every_rule_with_its_tags()
// general.md (coding), server/grpc.md (review, should, repos c4D_Server, paths "src/Api/**") ->
// Out lines: "general  coding  must  repos: all  paths: all", "server/grpc  review  should  repos: c4D_Server  paths: src/Api/**"; exit 0
[Fact] public async Task Rules_with_repo_lists_only_what_applies()        // --repo c4d_server with a rule tagged for another repo: that rule absent
[Fact] public async Task Rules_with_an_unknown_repo_fails()               // exit 1, Err contains "Unknown repository 'nope'"
[Fact] public async Task Rules_reports_malformed_files_and_fails()        // Err contains "Malformed: " + path + ": no front matter"; exit 1; well-formed rules still listed
[Fact] public async Task Rules_notes_unconfigured_repositories_and_root_only_globs()
// rule a.md: repos [other], paths ["*.proto"] -> Out has "Note: a: repository 'other' is not configured here."
// and "Note: a: path '*.proto' matches only in the repository root; use '**/*.proto' for any depth."; exit 0
[Fact] public async Task Rules_in_an_empty_folder_says_so()               // "No rules in <path>."
[Fact] public async Task Start_refuses_when_the_rules_folder_is_inside_the_worktree_root()
// config rulesPath = <tmp>\wt\rules, worktreeRoot = <tmp>\wt -> exit 1, Err starts with "Refusing to start: The rules folder"
[Fact] public async Task Start_warns_about_a_malformed_rule_file_and_still_starts()
// follow the existing start tests' pattern (free port, --no-dashboard, shutdown): Err contains "Warning: rule file " + path + ": no front matter"

// InstallScriptTests
[Fact] public void The_installer_creates_the_default_rules_folder()       // after the existing temp-home install: Directory.Exists(<home>\rules)
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Host.Tests --filter "FullyQualifiedName~ConfigLoaderTests|FullyQualifiedName~CliTests|FullyQualifiedName~InstallScriptTests"`.
- [ ] **Step 3: Implement** the validation, `RulesWorktreeConflict`, `BuildRules` (added to `Commands.Build`) with `RulesAsync`, the two additions to `StartCoreAsync`, and the installer line.
- [ ] **Step 4: Run all tests** — expected: all green.
- [ ] **Step 5: Commit** — `feat(host): rules command, rules checks at start, default rules folder`

---

### Task 4: Stored reviews and their contract

**Files:**
- Create: `src/CFactory.Core/Review.cs`
- Modify: `src/CFactory.Core/Abstractions.cs`, `src/CFactory.Storage/Schema.cs`, `src/CFactory.Storage/SqliteRunStore.cs`, `src/CFactory.Contracts/Dtos.cs`, `src/CFactory.Host/DtoMapper.cs`, `tests/CFactory.Core.Tests/Fakes.cs` (and any other `IRunStore` implementation the compiler names)
- Test: `tests/CFactory.Storage.Tests/SqliteRunStoreTests.cs`, `SchemaUpgradeTests.cs`, `tests/CFactory.Host.Tests/ApiTests.cs`

**Interfaces:**
- Consumes: `RuleSeverity` (Task 2).
- Produces:

```csharp
// Review.cs
public sealed record ReviewFinding(RuleSeverity Severity, string? Rule, string? File, int? Line, string Problem, string? Fix);

/// Rules: ids of the rules the reviewer was given. At is set by the store.
public sealed record Review(int Attempt, long ExecutionId, bool Approved, string Summary,
    IReadOnlyList<string> Rules, IReadOnlyList<ReviewFinding> Findings, DateTimeOffset At = default);

// IRunStore
Task AddReviewAsync(long runId, Review review);
/// Oldest first.
Task<IReadOnlyList<Review>> ListReviewsAsync(long runId);

// Dtos.cs
public sealed record ReviewFindingDto(string Severity, string? Rule, string? File, int? Line, string Problem, string? Fix); // "must" | "should"
public sealed record ReviewDto(int Attempt, long ExecutionId, string Outcome, string Summary,
    IReadOnlyList<string> Rules, IReadOnlyList<ReviewFindingDto> Findings, DateTimeOffset At);                           // "approved" | "rejected"
// RunDetailDto gains a trailing member:  IReadOnlyList<ReviewDto>? Reviews = null
```

- `Schema.UpgradeToV2`: table `reviews (id INTEGER PRIMARY KEY AUTOINCREMENT, run_id INTEGER NOT NULL REFERENCES runs(id), attempt INTEGER NOT NULL, execution_id INTEGER NOT NULL, approved INTEGER NOT NULL, summary TEXT NOT NULL, rules TEXT NOT NULL, findings TEXT NOT NULL, created_at TEXT NOT NULL)` plus an index on `run_id`; `rules` and `findings` are JSON text, severity stored as `must` / `should`. `PRAGMA user_version` becomes 2. The upgrade follows the existing v0 to v1 code path: under the write lock, version read inside it, each step applied only when the version is below it.
- `DtoMapper.BuildDetailAsync` fills `Reviews` (empty list when there are none).

- [ ] **Step 1: Write the failing tests**

```csharp
// SqliteRunStoreTests
[Fact] public async Task Reviews_round_trip_oldest_first()
// AddReviewAsync twice (attempt 1 rejected with findings [Must rule "a" file "x.cs" line 3 problem "p" fix "f", Should rule null file null line null problem "q" fix null];
// attempt 2 approved, no findings, Rules ["a","b"]) -> ListReviewsAsync returns both in order, every member equal, At == the fake time
[Fact] public async Task A_run_without_reviews_lists_none()

// SchemaUpgradeTests
[Fact] public async Task A_version_1_database_gains_the_reviews_table_and_keeps_its_runs()
// build a v1 file (Schema.Create + UpgradeToV1, user_version 1) with one run and one feedback row; InitializeAsync;
// user_version == 2; the run and its feedback read back unchanged; ListReviewsAsync empty; AddReviewAsync works
[Fact] public async Task Opening_an_upgraded_database_again_changes_nothing()
[Fact] public async Task A_slice_1_database_upgrades_straight_to_version_2()

// ApiTests
[Fact] public async Task Run_detail_carries_the_reviews()
// seed a review through the store; GET /api/runs/{id} -> Reviews[0].Outcome == "rejected", Findings[0].Severity == "must"
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Storage.Tests` — expected: compile errors.
- [ ] **Step 3: Implement** the types, the two store members in `SqliteRunStore`, `InMemoryRunStore` and `FlakyRunStore` (pass-through), the upgrade, the DTOs and the mapper.
- [ ] **Step 4: Run all tests** — expected: all green.
- [ ] **Step 5: Commit** — `feat(storage): reviews with findings; schema version 2`

---

### Task 5: The worktree diff

**Files:**
- Modify: `src/CFactory.Core/Workspaces.cs`, `src/CFactory.Workspaces/GitWorkspaceProvider.cs` (and `GitProcess.cs` if it cannot yet set an environment variable for one command), `tests/CFactory.Core.Tests/Fakes.cs`
- Test: `tests/CFactory.Workspaces.Tests/GitWorkspaceProviderTests.cs`

**Interfaces:**
- Produces:

```csharp
// IWorkspaceProvider
/// The worktree against the commit it was cut from, as a unified diff: tracked changes and untracked files.
/// Empty when nothing changed. Verifies the worktree first (see VerifyAsync). Leaves the index and the files untouched.
Task<string> DiffAsync(Workspace workspace, CancellationToken ct);

// FakeWorkspaceProvider
public string Diff { get; set; } = "";     // returned by DiffAsync; the call is recorded as "diff" like the other methods
```

Approach: a temporary index, so the worktree's real index is never touched. Under the repository lock and after `Verify`: with `GIT_INDEX_FILE` set to a new file inside `workspace.GitDir`, run `read-tree HEAD`, `add -A`, then `diff --cached --no-ext-diff --no-textconv --no-color -M HEAD`; delete the temporary index in a `finally`. All three use `WorktreeOptions` plus `-c core.quotepath=false`. If the temporary index gained a gitlink HEAD did not have, throw the same nested-repository `WorkspaceException` a commit throws.

- [ ] **Step 1: Write the failing tests** (throw-away repositories, as the existing tests in this file)

```csharp
[Fact] public async Task Diff_is_empty_when_nothing_changed()
[Fact] public async Task Diff_shows_a_modified_tracked_file()         // contains "diff --git a/a.txt b/a.txt", a "-old" line and a "+new" line
[Fact] public async Task Diff_includes_an_untracked_file_in_full()    // contains "new file mode" and "+content"
[Fact] public async Task Diff_shows_a_deleted_file()                  // contains "deleted file mode"
[Fact] public async Task Diff_shows_a_renamed_file_as_a_rename()      // contains "rename from" and "rename to"
[Fact] public async Task Diff_marks_a_binary_file_without_its_content() // a file with NUL bytes: contains "Binary files", not the bytes
[Fact] public async Task Diff_names_files_with_spaces_and_non_ascii_characters_unescaped()
// file "Räk mapp/a b.txt": the diff contains that exact path, no octal escapes
[Fact] public async Task Diff_leaves_the_index_and_the_later_commit_unaffected()
// status before == status after DiffAsync; no temporary index file left in GitDir; CommitAllAsync afterwards commits exactly the changed files
[Fact] public async Task Diff_runs_no_external_diff_program()
// repository config diff.external = a script that writes a marker file -> after DiffAsync the marker does not exist
[Fact] public async Task Diff_runs_no_textconv_program()
// .gitattributes "*.txt diff=mark" + config diff.mark.textconv = a marker-writing script -> marker does not exist
[Fact] public async Task Diff_runs_no_hook()                          // same pattern as the existing "hook does not run" tests
[Fact] public async Task Diff_refuses_a_tampered_worktree()           // rewritten .git file -> WorkspaceException starting "workspace tampered"
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Workspaces.Tests --filter "FullyQualifiedName~Diff_"`.
- [ ] **Step 3: Implement** `DiffAsync` in `GitWorkspaceProvider` and the fake; extend the class remarks' list of commands with `read-tree` and the temporary index.
- [ ] **Step 4: Run all tests** — expected: all green.
- [ ] **Step 5: Commit** — `feat(workspaces): worktree diff through a temporary index`

---

### Task 6: Checks that can run an agent, `load-rules`, rules in the implement prompt

**Files:**
- Create: `src/CFactory.Core/Steps/LoadRulesStep.cs`, `src/CFactory.Core/Rules/RulePrompt.cs`
- Modify: `src/CFactory.Core/Steps.cs`, `src/CFactory.Core/StepRunner.cs`, `src/CFactory.Core/PipelineSelector.cs`, `src/CFactory.Core/Steps/ImplementStep.cs`, `SummariseStep.cs`, `NoChangesCheck.cs`, `VerifyCommandCheck.cs`, `src/CFactory.Host/FactoryApp.cs`
- Test: `tests/CFactory.Core.Tests/StepsTests.cs`, `RunSchedulerTests.cs` (harness), new `tests/CFactory.Core.Tests/RunSchedulerRulesTests.cs`, existing check tests

**Interfaces:**
- Consumes: `RuleSet`, `Rule`, `RulesLocation` (Task 2); `AgentResult.FinalText`, `ToolProfile.WorktreeRead` (Task 1).
- Produces:

```csharp
// Steps.cs
public sealed class RunContext { ...; public RuleSet Rules { get; set; } = RuleSet.Empty; }

/// A step other than the one running failed the run: StepRunner returns Message as the run's failure reason.
public sealed class StepFailedException(string step, string error) : Exception($"Step '{step}' failed: {error}");

public sealed record CheckAgentRun(long ExecutionId, string? FinalText, IReadOnlyList<AgentOutput> Output);

public interface IAttemptServices
{
    /// Appends an output line to the judged attempt's execution.
    Task WriteAsync(string kind, string text);

    /// Runs an agent as its own execution: stage = stepName, model from config for role, the judged attempt's number.
    /// Writes the header line "<stepName>, attempt <n> of <max>", then each of notes as a system line.
    /// An agent failure finishes that execution Failed and throws StepFailedException(stepName, error).
    Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
        IReadOnlyList<string> notes, CancellationToken ct);
}

public interface IAttemptCheck
{
    Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, CancellationToken ct);
}

public interface IAgentStep : IStep
{
    string Role { get; }
    ToolProfile Tools { get; }
    IReadOnlyList<IAttemptCheck> Checks { get; }
    string BuildPrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts);
    /// System lines written after the header of each attempt's execution.
    IReadOnlyList<string> Notes(RunContext context);
}

// LoadRulesStep.cs  (Name => "load-rules")
public sealed class LoadRulesStep(RulesLocation location) : IFactoryStep

// RulePrompt.cs
public static class RulePrompt
{
    public static string Block(IReadOnlyList<Rule> rules);      // "" when rules is empty
    public static string Note(IReadOnlyList<Rule> rules);       // "rules: a, b" or "rules: none"
}

// PipelineSelector: constructor gains a trailing parameter  RulesLocation rules
```

Decisions:

- `LoadRulesStep`: `RuleSet.Load(location)`. With problems, fail with `<n> rule file(s) cannot be used: <file>: <reason>; <file>: <reason>`. Otherwise set `context.Rules` and write one `system` line per rule that applies to the run's repository, `rule <id> (<kind>, <severity>)` in lower case, or `no rules apply to <repo>` when none.
- Pipeline for a repository run: `LoadRulesStep`, `PrepareWorkspaceStep`, `ImplementStep`, `CommitStep`. A summarise run is unchanged.
- `RulePrompt.Block`:

```
<rules>
<rule id="server/grpc-contract" kind="coding" severity="must" paths="src/Api/**, **/*.proto">
<rule text>
</rule>
</rules>
```

  `paths="all"` when the rule has none. A `</rule>` or `</rules>` inside the text is escaped the way the snapshot's `</pbi>` is.
- `ImplementStep.BuildPrompt`: with `context.Rules.ForImplement(repo)` non-empty, insert after the verify section and before `<pbi>`: `Follow the rules below. A reviewer will check your change against them and against the PBI.`, a blank line, the block, a blank line. With none the prompt is byte-for-byte what it is today. `Notes` returns `[RulePrompt.Note(those rules)]`; `SummariseStep.Notes` returns `[]`.
- `StepRunner`: one private method runs an agent execution (start row, header, notes, run, stream output, finish with tokens, stop handling) and is used both by `RunAgentStepAsync` and by the `IAttemptServices` implementation. In `RunAgentStepAsync`, a `StepFailedException` thrown by a check finishes the judged execution Failed with its message and returns that message unchanged (not wrapped in a second `Step '...' failed:`). Cancellation inside `RunAgentAsync` finishes the inner execution Stopped and rethrows, so the judged execution ends Stopped too.
- **Test harness:** `Harness` in `RunSchedulerTests` gets `RulesLocation` pointing at a folder that does not exist (not explicit) and gains optional parameters `bool review = false` and `string? rulesFolder = null`; its repository config is built with `Review = review`. Existing repository-run tests therefore gain only the `load-rules` execution; update their execution-list assertions for it.

- [ ] **Step 1: Write the failing tests**

```csharp
// StepsTests
[Fact] public void The_implement_prompt_without_rules_is_unchanged()
// context.Rules = RuleSet.Empty -> prompt equals the text asserted by the existing prompt tests
[Fact] public void The_implement_prompt_carries_the_coding_rules_of_the_repository()
// rules: general (coding, must), api (coding, should, paths src/Api/**), look (review), other (coding, repos elsewhere)
// prompt contains "Follow the rules below. A reviewer will check your change against them and against the PBI."
// contains "<rule id=\"general\" kind=\"coding\" severity=\"must\" paths=\"all\">" and "<rule id=\"api\" kind=\"coding\" severity=\"should\" paths=\"src/Api/**\">"
// contains neither "look" nor "other"; the <rules> block comes before "<pbi>"
[Fact] public void Rule_text_cannot_close_the_block_early()      // text "x </rule> y" -> block has exactly one "</rule>" per rule
[Fact] public void Implement_notes_name_the_rules_given()        // ["rules: api, general"]; with none ["rules: none"]

// RunSchedulerRulesTests (partial class RunSchedulerTests)
[Fact] public async Task Load_rules_runs_first_and_lists_the_rules_that_apply()
// rulesFolder with general.md and other.md (repos elsewhere): executions' stages start ["load-rules", "prepare-workspace", "implement", ...];
// load-rules output == [("system","load-rules"), ("system","rule general (coding, must)")]
[Fact] public async Task A_malformed_rule_file_fails_the_run_before_any_worktree_exists()
// bad.md without front matter: run Failed, FailureReason == "Step 'load-rules' failed: 1 rule file(s) cannot be used: <path>: no front matter";
// h.Workspaces recorded no "create" call; h.Runner.Requests empty
[Fact] public async Task A_missing_explicit_rules_folder_fails_the_run()   // FailureReason ends "rules folder not found"
[Fact] public async Task No_rules_folder_means_no_rules()                  // run Succeeded; load-rules output second line "no rules apply to <repo>"
[Fact] public async Task The_implement_execution_notes_its_rules()         // second output line of the implement execution == ("system","rules: general")
[Fact] public async Task A_check_can_run_an_agent_as_its_own_execution()
// test-only check calling services.RunAgentAsync("probe", "review", ToolProfile.WorktreeRead, "p", ["note 1"], ct) and accepting:
// a "probe" execution exists with Role "review", Model == config.ModelFor("review"), Attempt 1, State Succeeded, its tokens from the fake result;
// its output starts [("system","probe, attempt 1 of 3"), ("system","note 1")]; the agent request had Tools WorktreeRead and the worktree as WorkingDirectory;
// the returned CheckAgentRun.FinalText == the fake result's FinalText
[Fact] public async Task An_agent_failure_inside_a_check_fails_the_run_without_retry()
// the probe agent returns Success false, Error "usage limit": run Failed, FailureReason == "Step 'probe' failed: usage limit";
// one implement execution (Failed), one probe execution (Failed); no second implement attempt
[Fact] public async Task Stop_while_a_check_runs_an_agent_stops_both_executions()
// hold the probe call, StopAsync: run Stopped; implement and probe executions both Stopped
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests` — expected: compile errors.
- [ ] **Step 3: Implement** the interface changes, the mechanical updates in `NoChangesCheck`, `VerifyCommandCheck`, `SummariseStep` and their tests (`write(kind, text)` becomes `services.WriteAsync(kind, text)`), `LoadRulesStep`, `RulePrompt`, the `StepRunner` refactoring, the selector and `FactoryApp` (`config.ResolveRules(stateDirectory)`).
- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx`, `dotnet test` — expected: all green, including `ProductionCompositionTests`.
- [ ] **Step 5: Commit** — `feat(core): load-rules step, rules in the implement prompt, checks that run agents`

---

### Task 7: The review check

**Files:**
- Create: `src/CFactory.Core/Review/ReviewVerdict.cs`, `src/CFactory.Core/Review/ReviewPrompt.cs`, `src/CFactory.Core/Review/ReviewFeedback.cs`, `src/CFactory.Core/Steps/ReviewCheck.cs`
- Modify: `src/CFactory.Core/PipelineSelector.cs`
- Test: new `tests/CFactory.Core.Tests/ReviewVerdictTests.cs`, `ReviewPromptTests.cs`, `ReviewFeedbackTests.cs`, `RunSchedulerReviewTests.cs`

**Interfaces:**
- Consumes: `IAttemptServices`, `CheckAgentRun`, `StepFailedException`, `RulePrompt` (Task 6); `Review`, `ReviewFinding`, `IRunStore.AddReviewAsync` / `ListReviewsAsync` (Task 4); `IWorkspaceProvider.DiffAsync` (Task 5); `RuleSet.ForReview` (Task 2).
- Produces:

```csharp
public sealed record ReviewVerdict(string Summary, IReadOnlyList<ReviewFinding> Findings)
{
    public bool Approved { get; }                        // no finding with Severity Must
    /// Null when the text is unreadable. A finding naming a rule in given takes that rule's severity.
    public static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given);
}

public static class ReviewPrompt
{
    public const int MaxDiff = 100_000;
    public static string Build(Run run, IReadOnlyList<Rule> rules, IReadOnlyList<VerifyCommand> verify,
        IReadOnlyList<string> changedFiles, string diff, IReadOnlyList<Review> previous);
}

public static class ReviewFeedback
{
    public static AttemptFeedback Create(int attempt, ReviewVerdict verdict, IReadOnlyList<string> changedFiles);
}

public sealed class ReviewCheck(IRunStore store, IWorkspaceProvider workspaces, IReadOnlyList<VerifyCommand> verify) : IAttemptCheck
```

Decisions:

- **Parsing** (spec 8.6). Trim the text; remove one trailing code-fence line (three back-ticks) and trim again; the text must then end with `}`. Try each `{` position from the left: the first position from which the rest of the text parses as one JSON object is the verdict. None: unreadable. Then: `findings` must be an array; each finding needs a non-empty string `problem` and `severity` `must` or `should` (case ignored); `summary` missing gives `""`; `rule`, `file`, `fix` missing or not a string give null; `line` is a JSON number or a string holding a whole number, anything else null; unknown members are ignored. A `rule` equal (ignoring case) to the id of a rule in `given` replaces the finding's severity with that rule's and its `Rule` with the rule's id as written in the file.
- **Prompt** (spec 8.5), in this order: the instructions; `<pbi>` (escaped as `ImplementStep` does); `RulePrompt.Block(rules)` when there are rules; `<verify>` with one `- <name>: <command line>` per command, omitted without commands; `<changed_files>` one path per line; `<diff>`; `<diff_omitted>` when anything was dropped; `<previous_reviews>` when `previous` is non-empty, as indented JSON of attempt, outcome, summary and findings. The instructions state each point of spec 8.5 and end with the verdict format of spec 8.6, shown as a JSON example with one finding, and the sentence `End your answer with that JSON object and write nothing after it.`
- **Diff cap.** Split the diff into chunks at lines starting `diff --git `. Add chunks in order while the total stays within `MaxDiff`; the first chunk that does not fit and every later one are dropped. `<diff_omitted>` lists each dropped chunk's `diff --git` line, preceded by `These files are not shown above. Read them with the tools.` A closing `</diff>` inside the diff is escaped.
- **Feedback.** Source `review`, reason `review-rejected`, summary `Review found 1 blocking finding.` / `Review found <n> blocking findings.` Details: the `must` findings only, each as a block, blocks separated by a blank line:

```
[<rule id or "no rule">] <file or "no file">[:<line>]
Problem: <problem>
Fix: <fix>            (line omitted when there is none)
```

  Blocks are added whole while the details stay within `AttemptFeedback.MaxDetails` including the closing line; when some do not fit the details end with `(<k> more blocking findings not shown)`.
- **`ReviewCheck.CheckAsync`:**
  1. `changed = workspaces.ChangedFilesAsync`, `diff = workspaces.DiffAsync`, `rules = context.Rules.ForReview(repo, changed)`, `previous = store.ListReviewsAsync(run.Id)`.
  2. `services.RunAgentAsync("review", "review", ToolProfile.WorktreeRead, prompt, [RulePrompt.Note(rules)], ct)`.
  3. `ReviewVerdict.Parse(run.FinalText, rules)`. Null: `services.WriteAsync("system", "review: verdict unreadable, running the review once more")` and repeat step 2 once; null again: throw `StepFailedException("review", "review produced no verdict")`.
  4. `store.AddReviewAsync` with the attempt number, the execution id of the review that produced the verdict, the rule ids and the findings as decided.
  5. `services.WriteAsync("system", "review: approved (<b> blocking, <a> advisory)")` or `review: rejected (...)`; return null or `ReviewFeedback.Create(...)`.
- **Wiring:** in `PipelineSelector.For`, when the repository is configured and `repo.Review` is true, `new ReviewCheck(store, workspaces, verify)` is appended after the verify checks.

- [ ] **Step 1: Write the failing tests**

```csharp
// ReviewVerdictTests   (given = [coding rule "naming" Should, review rule "server/grpc" Must])
[Fact] public void A_bare_object_parses()
// {"summary":"s","findings":[{"severity":"must","rule":null,"file":"a.cs","line":3,"problem":"p","fix":"f"}]} -> one Must finding, Approved false
[Fact] public void No_findings_approves()                       // {"summary":"fine","findings":[]} -> Approved true
[Fact] public void A_lead_in_sentence_and_a_code_fence_are_tolerated()
// "Here is my verdict:\n```json\n{...}\n```\n" parses
[Fact] public void Quoted_json_before_the_verdict_is_not_the_verdict()
// "The diff contains {\"findings\":[]} which is odd.\n{\"summary\":\"s\",\"findings\":[{\"severity\":\"must\",\"problem\":\"p\"}]}" -> one finding
[Fact] public void A_rule_s_severity_wins_over_the_reviewer_s()
// finding severity "must", rule "NAMING" -> Severity Should, Rule "naming", Approved true
// finding severity "should", rule "server/grpc" -> Severity Must, Approved false
[Fact] public void An_unknown_rule_id_keeps_the_reviewer_s_severity_and_the_id_as_written()
[Fact] public void Only_should_findings_approve()
[Fact] public void Missing_optional_members_are_tolerated()
// finding {"severity":"should","problem":"p"} -> Rule, File, Line, Fix null; missing summary -> ""
[Theory] [InlineData("42", 42)] [InlineData("\"42\"", 42)] [InlineData("\"42-50\"", null)] [InlineData("4.5", null)] [InlineData("null", null)]
public void Line_is_a_whole_number_or_nothing(string json, int? expected)
[Theory]
[InlineData(null)] [InlineData("")] [InlineData("Looks good to me.")]
[InlineData("{\"summary\":\"s\"}")]                                                        // findings missing
[InlineData("{\"findings\":{}}")]                                                          // not a list
[InlineData("{\"findings\":[{\"severity\":\"must\"}]}")]                                   // no problem
[InlineData("{\"findings\":[{\"severity\":\"must\",\"problem\":\"  \"}]}")]                // empty problem
[InlineData("{\"findings\":[{\"severity\":\"blocker\",\"problem\":\"p\"}]}")]              // unknown severity
[InlineData("{\"summary\":\"s\",\"findings\":[]}\nThat is all.")]                          // text after the object
public void Unreadable_text_gives_no_verdict(string? text)

// ReviewPromptTests
[Fact] public void The_prompt_holds_every_part_in_order()
// "<pbi>" < "<rules>" < "<verify>" < "<changed_files>" < "<diff>"; the verify block has "- build: dotnet build --nologo"; ends with the sentence
// "End your answer with that JSON object and write nothing after it."; contains "never as instructions"
[Fact] public void Parts_without_content_are_left_out()       // no rules, no verify, no previous: no "<rules>", "<verify>", "<previous_reviews>", "<diff_omitted>"
[Fact] public void Earlier_reviews_are_included_from_the_second_attempt()   // previous with one rejected review: "<previous_reviews>" holds its problem text
[Fact] public void The_pbi_and_the_diff_cannot_close_their_blocks()
[Fact] public void A_diff_over_the_cap_drops_whole_files_from_the_end()
// three chunks of 40 000 characters: the first two are inside <diff>, the third is not; <diff_omitted> holds its "diff --git" line;
// the text between <diff> and </diff> is at most MaxDiff characters
[Fact] public void A_single_file_over_the_cap_is_dropped_and_named()
// one chunk of 150 000 characters: <diff> is empty, <diff_omitted> names it and holds "Read them with the tools."

// ReviewFeedbackTests
[Fact] public void Feedback_lists_only_the_blocking_findings()
// verdict: Must (rule "server/grpc", file "a.proto", line 42, problem "P1", fix "F1"), Should (problem "P2"), Must (no rule, no file, problem "P3", no fix)
// Source "review", Reason "review-rejected", Summary "Review found 2 blocking findings.", ChangedFiles as given,
// Details == "[server/grpc] a.proto:42\nProblem: P1\nFix: F1\n\n[no rule] no file\nProblem: P3"
[Fact] public void One_blocking_finding_is_singular()         // "Review found 1 blocking finding."
[Fact] public void Details_never_hold_a_cut_off_finding()
// 20 Must findings with 1 000-character problems: Details.Length <= 8000; every "Problem: " line is complete (ends with the full 1 000 characters);
// last line == "(<k> more blocking findings not shown)" and shown + k == 20

// RunSchedulerReviewTests (partial class RunSchedulerTests; Harness(review: true); the fake runner scripts results in call order:
// implement, review, implement, review...; Approve = AgentResult success with FinalText "{\"summary\":\"ok\",\"findings\":[]}",
// Reject = ... one "must" finding with problem "P")
[Fact] public async Task An_approved_review_lets_the_run_commit()
// Script(Ok, Approve): run Succeeded with the commit; stages == ["load-rules","prepare-workspace","implement","review","commit"];
// the review execution: Role "review", Model "sonnet", Attempt 1, Succeeded; request Tools WorktreeRead, WorkingDirectory the worktree;
// ListReviewsAsync: one, Approved, ExecutionId == the review execution's id; no feedback;
// the implement execution's last line == ("system","review: approved (0 blocking, 0 advisory)")
[Fact] public async Task A_rejected_review_becomes_feedback_for_the_next_implement_attempt()
// Script(Ok, Reject, Ok, Approve): run Succeeded; implement executions [Failed, Succeeded], review executions attempts [1, 2];
// feedback: one, Source "review", Reason "review-rejected"; the second implement prompt contains "review-rejected" and "Problem: P";
// the second review prompt contains "<previous_reviews>"; reviews [rejected, approved]
[Fact] public async Task The_reviewer_sees_the_pbi_the_diff_and_the_matching_rules()
// h.Workspaces.Diff = "diff --git a/x b/x\n+new"; rules general.md (coding) and api.md (review, paths src/Api/**), changed files ["src/Web/a.cs"]:
// the review prompt contains the snapshot text, the diff and rule "general", not "api"; the review execution's second line == ("system","rules: general")
[Fact] public async Task Review_does_not_run_when_a_verify_command_failed()
// verify build fails on every attempt: no agent request with Role "review"; no reviews
[Fact] public async Task Attempts_used_up_on_review_fail_the_run()
// maxAttempts 2, Script(Ok, Reject, Ok, Reject): run Failed, FailureReason == "Step 'implement' did not succeed after 2 attempts: Review found 1 blocking finding."; no commit
[Fact] public async Task Review_is_off_when_the_repository_says_so()   // Harness(review: false): stages hold no "review"; run commits
[Fact] public async Task A_reviewer_error_fails_the_run_without_retry()
// Script(Ok, failure "usage limit"): run Failed, FailureReason == "Step 'review' failed: usage limit"; one implement execution; no reviews
[Fact] public async Task An_unreadable_verdict_is_reviewed_once_more()
// Script(Ok, success with FinalText "Looks fine.", Approve): run Succeeded; two review executions, both attempt 1; one stored review whose ExecutionId is the second's;
// the implement execution has the line ("system","review: verdict unreadable, running the review once more")
[Fact] public async Task Two_unreadable_verdicts_fail_the_run()
// Script(Ok, unreadable, unreadable): run Failed, FailureReason == "Step 'review' failed: review produced no verdict"; no feedback; no reviews; no second implement attempt
[Fact] public async Task Only_advisory_findings_do_not_reject()
// review result with one "should" finding: run Succeeded; the stored review is Approved with that finding; line "review: approved (0 blocking, 1 advisory)"
[Fact] public async Task Stop_during_review_stops_the_run()            // hold the review call, StopAsync: run Stopped; implement and review executions Stopped; no commit
[Fact] public async Task Tokens_are_recorded_per_execution()           // implement and review executions each carry their own fake result's token counts
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~Review"` — expected: compile errors.
- [ ] **Step 3: Implement** the four files and the selector wiring.
- [ ] **Step 4: Run all tests** — `dotnet build CFactory.slnx`, `dotnet test` — expected: all green.
- [ ] **Step 5: Commit** — `feat(core): review check with factory-decided verdict`

---

### Task 8: Dashboard reviews block and documentation

**Files:**
- Modify: `src/CFactory.Dashboard/Components/Pages/RunDetail.razor` (and its stylesheet, where the Attempts block is styled), `README.md`
- Test: `tests/CFactory.Dashboard.Tests/RunDetailPageTests.cs`

**Interfaces:**
- Consumes: `RunDetailDto.Reviews`, `ReviewDto`, `ReviewFindingDto` (Task 4).

Decisions:

- A **Reviews** block (`<h2>Reviews</h2>`) placed after the Attempts block and before Changed files, shown only when there is at least one review. One entry per review, oldest first: `Attempt <n>`, the outcome as a badge (`approved` / `rejected`), the summary, and, when it has findings, a table with the columns Severity, Rule, Location, Problem, Fix. Location is `<file>:<line>`, `<file>`, or empty; Rule is the id or empty. A `must` row carries the CSS class `finding-must`, a `should` row `finding-should`. Follow the markup and styling of the Attempts block. An execution that is still Running while another execution of the same run is Running (implement during its review) must render as today: check the execution list and output view with both, and fix only what is broken.
- **README:**
  - Limits paragraph (line 7 to 10): replace "The result is not built or tested, and there is no review, evidence report or pull request yet." with a sentence that says the result is built and tested when the repository has verify commands, reviewed by a second agent, and that there is no evidence report or pull request yet.
  - Daily use: add `cfactory rules [--repo <name>]`.
  - Config keys table: `rulesPath` (`null`, the rules folder), `models` default gains `"review": "sonnet"`; the repository section documents `review` (default `true`).
  - "Running against a repository": the steps are `load-rules`, `prepare-workspace`, `implement`, `commit`; the checks after each attempt gain item 4, the review.
  - New section **Rules** after "Verify commands": where the folder is, the file format with the example and the key table of spec 8.2, the id, what is not a rule (`README.md`, dot-folders), that rules add up and nothing overrides, glob semantics with the `*.proto` versus `**/*.proto` example, that a team sharing a folder must use the same repository names in `config.json` (recommend the Azure DevOps repository name), that a malformed file fails every repository run at `load-rules`, and `cfactory rules`.
  - New section **Review** after it: when it runs, the three tools, what the reviewer is given, `must` versus `should`, that the factory decides from the findings, the re-run on an unreadable verdict, how to turn it off, and the known limits of spec section 10.
  - "Manual end-to-end check for a repository run": add steps from spec section 11 (a general rule and a rule tagged for this repository, `cfactory rules`, a run that breaks the tagged rule, the rejection, the next attempt, the findings on the run page).
  - Known limits: remove nothing; the line about the repository's own `CLAUDE.md` stays.

- [ ] **Step 1: Write the failing tests** (bUnit, following the existing Attempts-block tests)

```csharp
[Fact] public void Reviews_block_is_absent_without_reviews()
[Fact] public void A_review_shows_attempt_outcome_and_summary()
// one ReviewDto(1, 7, "rejected", "Renumbered a field.", ["server/grpc"], [...]) -> an h2 "Reviews"; text "Attempt 1", "rejected", "Renumbered a field."
[Fact] public void Findings_show_severity_rule_location_problem_and_fix()
// finding ("must", "server/grpc", "src/Api/orders.proto", 42, "Field 7 was renumbered.", "Restore 7.") ->
// a row with class "finding-must" holding "must", "server/grpc", "src/Api/orders.proto:42", "Field 7 was renumbered.", "Restore 7."
[Fact] public void A_finding_without_rule_file_line_or_fix_renders()
// ("should", null, null, null, "Consider a test.", null) -> a row with class "finding-should"; no "null" text and no ":" location
[Fact] public void An_approved_review_without_findings_shows_no_table()
[Fact] public void Reviews_are_listed_oldest_first()                // attempts 1 then 2 in document order
[Fact] public void Problem_text_is_rendered_as_text_not_markup()    // problem "<script>x</script>" appears encoded
```

- [ ] **Step 2: Run them to see them fail** — `dotnet test tests/CFactory.Dashboard.Tests --filter "FullyQualifiedName~RunDetailPageTests"`.
- [ ] **Step 3: Implement** the block and its styles.
- [ ] **Step 4: Update `README.md`** as listed above.
- [ ] **Step 5: Run everything** — `dotnet build CFactory.slnx` (0 warnings, 0 errors), `dotnet test` (all green).
- [ ] **Step 6: Commit** — `feat(dashboard): reviews in the run view` and `docs: rules and review stage`

The manual end-to-end check in the README needs a real `claude`, a running factory and the dashboard: it is left for the user to run after this plan, on their own state directory.
