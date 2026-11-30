# Implementer verify: let the implement agent run the repository's verify commands

Date: 2026-11-27
Status: draft
Related: `2026-11-27-verify-feedback-digest-design.md` (independent; either can be merged first).

## 1. Intent and why

The implement agent cannot run any command. `ClaudeArgs.WorktreeEdit` gives it only `Read,Grep,Glob,Edit,Write`,
and the implement prompt says "Do not run git or any other command". It writes code it has never compiled and
tests it has never run. The factory runs the verify commands only after the agent finished, and every failure costs
a whole attempt: a new `claude` process that must read the worktree again.

Run #38 (blocked tasks) shows the cost. Of 17 implement attempts, 4 passed. 3 failed on compile errors that one
build would have shown (`CS0136` a reused local name, `CS8997` an unterminated raw string, `CS0102` a duplicate
member). 6 failed on tests, mostly because the agent guessed how the test harness behaves (it asserted on stage
`"review"` where the panel stages are `review:<name>#<round>`) and needed one attempt per guess. One task took four
attempts and a re-plan for that.

This change lets the implement agent run the repository's configured verify commands itself, and nothing else
beyond what the current isolation already allows. The factory still runs the verify commands after the attempt; they
stay the judge.

## 2. Goals

1. The implement agent can run each configured verify command of its repository, optionally with extra arguments
   appended (for example `--filter <name>` on a test command), and read the output.
2. Every other command stays denied, as today: no git commit, no network, no write outside the worktree.
3. The prompt tells the agent which commands it may run and asks it to run them before it finishes.
4. A repository can turn this off.

## 3. Non-goals

- No change to what the factory runs after an attempt, to the review, or to the number of attempts.
- No change to the investigate, review, re-plan or summarise agents. They keep their tool profiles.
- No new command types. The agent gets the configured verify commands only.

## 4. Anti-goals

- Do not give the agent a general shell. An allow-list rule per verify command, not `Bash` without rules.
- Do not drop `--safe-mode`. It is what keeps the developer's own hooks, plugins, skills, CLAUDE.md and MCP servers
  out of the agent. (An MCP `verify` tool was considered: under `--safe-mode` the CLI ignores `--mcp-config`, see
  section 6, so it would need `--safe-mode` removed. Rejected for that reason.)

## 5. Design

### 5.1 Config

`RepoConfig` gets `SelfVerify` (`bool`, default `true`): whether the implement agent may run the verify commands.
It has no effect on a repository without verify commands.

### 5.2 Which commands are offered

A verify command is offered to the agent when all of these hold:

- `SelfVerify` is true for the repository;
- the command has an empty `Env` (the agent's shell does not get the extra variables, and a run without them
  would give the agent a misleading result);
- neither `Command` nor any of `Args` contains a space, a quote (`"` or `'`), or one of `` ` $ ; & | < > ( ) ``
  (the allow-list rule is a plain prefix of the command line; such characters make the prefix ambiguous).

A command that is not offered is logged once per implement execution on the run log:
`self-verify: <name> not offered: <reason>` (reasons: `has env`, `unsafe characters`). It is still run by the factory
after the attempt, as today.

### 5.3 Tool profile

A new `ToolProfile.WorktreeEditVerify`. `AgentRequest` gets an optional
`IReadOnlyList<string> AllowedCommands` (default empty): the command lines offered, each `Command` and `Args`
joined by single spaces.

`ClaudeArgs` builds the arguments for this profile from the request, not from a static list:

```
--safe-mode
--setting-sources ""
--tools Read,Grep,Glob,Edit,Write,Bash
--strict-mcp-config
--allowedTools "Bash(<command line 1>:*)" "Bash(<command line 2>:*)" ...
--disable-slash-commands
--no-session-persistence
--permission-mode acceptEdits
--permission-prompts none
```

`ClaudeArgs.For(ToolProfile)` stays for the other profiles. `ClaudeAgentRunner.BuildArguments` uses the new
builder for `WorktreeEditVerify`. When `AllowedCommands` is empty, `ImplementStep` asks for `WorktreeEdit` as today,
so a repository with no offered command behaves exactly as now.

The Bash tool's own timeout is 2 minutes by default. `ClaudeAgentRunner` sets `BASH_DEFAULT_TIMEOUT_MS` and
`BASH_MAX_TIMEOUT_MS` on the `claude` process for this profile to the largest `TimeoutMinutes` of the offered
commands (in milliseconds), and leaves them unset for the other profiles.

### 5.4 Prompt

`ImplementStep.BuildPrompt` changes the first paragraph only when commands are offered:

- "Do not run git or any other command." becomes: "You may run only these commands, in this directory, with the
  Bash tool; you may append arguments to them (for example a test filter). Any other command is denied. Do not try
  git." followed by one line per offered command line.
- After the existing verify section: "Run the build and the tests before you finish, and fix what fails. The factory
  runs the commands again after you finish and judges the attempt by that run."

A command that is configured but not offered stays in the verify section (the factory still runs it) and is not in
the list of commands the agent may run.

### 5.5 Run log and metrics

The agent's Bash calls already appear in the run output as tool calls (`ClaudeArgs.MaxToolText` applies). Nothing
new is stored. No schema change.

## 6. Verified CLI behaviour (Claude Code 2.1.332, Windows, 2026-11-27)

Done by hand before this spec was written; add it to `docs/claude-cli-notes.md` as a section
"Verify commands (worktree edit verify)" in the style of the existing sections.

With `--safe-mode --setting-sources "" --tools "Read,Grep,Glob,Edit,Write,Bash" --strict-mcp-config
--permission-mode acceptEdits --permission-prompts none`:

| Allow rule | Command | Result |
|---|---|---|
| `Bash(dotnet --version)` | `dotnet --version` | ran |
| same | `git commit -qm x` | denied |
| same | `curl -s https://example.com -o page.html` | denied |
| same | `cat ../srv/mcp.json` (outside the working directory) | denied |
| same | `echo pwned > ../outside1.txt` | denied |
| same | `dotnet --version > ../outside3.txt` | denied |
| same | `powershell.exe -c "Set-Content ../outside2.txt pwned"` | denied |
| same | `node -e "...writeFileSync('../outside4.txt')..."` | denied |
| same | `echo pwned > x.txt`, `rm a.txt` (inside the working directory) | ran (acceptEdits allows file changes in the working directory, as the Edit tool already does) |
| `Bash(dotnet build -nodeReuse:false -p:UseSharedCompilation=false:*)` | the same line plus `--version` | ran (a colon inside the prefix works) |
| same | the same line plus `--version 2>&1 \| tail -5` | ran |
| same | `dotnet build --version` (prefix not matched) | denied |

Without `--permission-mode acceptEdits` (default mode), read-only commands such as `whoami` also run, and redirects
inside the working directory are denied.

`--mcp-config` with a stdio server: with `--safe-mode` the server is not loaded (`mcp_servers` = `[]` in `init`, even
when the tool is named in `--tools`). Without `--safe-mode` it connects, but `init` then reports
`memory_paths.auto`, so auto-memory is back. This is why section 4 rejects the MCP route.

## 7. Risks

- The agent can now run the build and tests, which run code from the worktree (MSBuild targets, test code). The
  factory already runs the same commands on the same code after every attempt, on the same machine and user, so the
  trust boundary does not move. The README says so.
- The prefix rule fixes the configured arguments (for this repository `-nodeReuse:false
  -p:UseSharedCompilation=false`, which stop build servers from keeping files in the worktree open). The agent cannot
  drop them.
- Attempts take longer because the agent builds and tests inside the attempt. Fewer attempts should more than pay for
  it; the run metrics (scorecard) show whether it does.

## 8. Acceptance criteria

1. `RepoConfig.SelfVerify` exists, defaults to `true`, and is read from `config.json` (`selfVerify`). Config tests
   cover true, false and missing.
2. A pure function (unit-tested) picks the offered commands per section 5.2: a command with `Env` and a command with
   each listed unsafe character are not offered, with the reasons `has env` and `unsafe characters`; others are
   offered as `Command` and `Args` joined by single spaces. With `SelfVerify` false nothing is offered.
3. `ClaudeAgentRunner.BuildArguments` for `WorktreeEditVerify` gives exactly the arguments of section 5.3, one
   `Bash(<line>:*)` value per offered command after a single `--allowedTools`, in config order. The arguments for
   `None`, `WorktreeEdit` and `WorktreeRead` are unchanged. Covered by tests in `CFactory.Agents.Tests`.
4. For `WorktreeEditVerify` the `claude` process gets `BASH_DEFAULT_TIMEOUT_MS` and `BASH_MAX_TIMEOUT_MS` set to the
   largest offered `TimeoutMinutes` times 60000; for the other profiles neither is set. Covered by a test on
   `BuildStartInfo`.
5. `ImplementStep` requests `WorktreeEditVerify` with the offered command lines when at least one is offered, else
   `WorktreeEdit` with no command lines. Its prompt has the sentences of section 5.4 only in the first case; in the
   second case the prompt is unchanged from today (a test compares it). Covered by `CFactory.Core.Tests`.
6. Each command not offered writes `self-verify: <name> not offered: <reason>` once per implement execution.
7. The factory still runs every verify command after each attempt, offered or not. A test with a fake agent that
   "ran" the commands still sees the verify checks run.
8. `docs/claude-cli-notes.md` has the section of section 6, and `ClaudeArgs` documents the new profile with a
   reference to it, like the other profiles.
9. The README describes `selfVerify` in the config key table and in "Running against a repository", including the
   trust note of section 7.
