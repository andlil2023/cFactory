# Claude CLI notes (headless agent runs)

Recorded against `claude` 2.1.331 on Windows 11 (`claude.exe` in `~/.local/bin`), logged in with a subscription
(init event: `apiKeySource: "none"`). Real calls used `--model haiku` and the prompt `Reply with the single word: ready`,
run from an empty temp directory. Samples in `tests/CFactory.Agents.Tests/Samples/` are scrubbed (session ids, uuids, rate-limit numbers,
user name, paths, ids replaced; JSON shape intact).

## Command line chosen

```
claude -p --output-format stream-json --verbose --model <model> \
  --safe-mode --setting-sources "" --tools "" --strict-mcp-config \
  --disable-slash-commands --no-session-persistence
```

The prompt is written to stdin (then stdin is closed) while stdout is already being read, so a child that writes before it has read all of its input cannot deadlock. `ClaudeAgentRunner.BuildArguments` adds the first six arguments;
`ClaudeArgs.For(request.Tools)` supplies the rest: `ClaudeArgs.ReadOnlyIsolated` (above) for `ToolProfile.None`,
`ClaudeArgs.WorktreeEdit` (see "File tools (worktree edit)") for `ToolProfile.WorktreeEdit`,
`ClaudeArgs.WorktreeRead` (see "Read tools (worktree read)") for `ToolProfile.WorktreeRead`. `--verbose` is required for `stream-json` with `-p`.
Working directory is the request's `WorkingDirectory`.

## Isolation: what was verified

| Run | Flags | Hooks | Tools | Skills / slash cmds | MCP | Plugins in init |
|---|---|---|---|---|---|---|
| unisolated (not kept in repo; counts only) | none | 2 `SessionStart:startup` hooks fired; one injected a long block of extra context | 63 tools (built-in + MCP) | 80 skills, 121 slash commands | 34 MCP servers | 16 (user + builtin) |
| A | `--safe-mode --tools "" --strict-mcp-config --disable-slash-commands --no-session-persistence` | none | `[]` | `[]` | `[]` | user plugins still listed (loaded: no hooks, no skills, no commands) |
| B | `--setting-sources "" --tools "" --strict-mcp-config --disable-slash-commands --no-session-persistence` | none | `[]` | `[]` | `[]` | 5 `builtin` only; but `memory_paths.auto` present (auto-memory on) |
| C (chosen) | A + `--setting-sources ""` | none | `[]` | `[]` | `[]` | 5 `builtin` only; no `memory_paths` |

Chosen flags (C) give full isolation as observed in the `system/init` event and the absence of any `hook_*` events
(`grep -c hook` on the raw stream = 0). Cache usage dropped from about 41 800 tokens to about 3 050 tokens per call
because no user context is injected.

- `--safe-mode`: disables CLAUDE.md, skills, installed plugins, hooks, MCP servers, custom commands/agents, output styles.
  Keeps auth (subscription login) and built-in tools. This is the flag that works with subscription login.
- `--bare` is NOT usable: it only authenticates with `ANTHROPIC_API_KEY` / `apiKeyHelper` (OAuth and keychain are never read).
- `--setting-sources ""`: loads no user/project/local settings files. Alone it still leaves user plugins out but enables auto-memory; combined with `--safe-mode` neither remains.
- `--tools ""`: no built-in tools. Init `tools` is `[]`.
- `--strict-mcp-config`: ignore all MCP configuration (none passed).
- `--disable-slash-commands`: no skills or commands.
- `--no-session-persistence`: no session file written under `~/.claude`.
- Remaining in init: `agents` lists the built-in agent names (`claude`, `Explore`, `general-purpose`, `Plan`, `web-fetch`) and 5 `builtin` plugins (`cc-plugin-sec-default`, `cc-plugin-agents-md`, `cc-plugin-telemetry`, `cc-plugin-privacy`, `cc-plugin-plugin-authoring`). These are built into the CLI, not the developer's; with no tools they cannot act. `permissionMode` is `default`.
- Not verified here: behaviour of `--permission-mode` (irrelevant with no tools). The file-tool profile below verifies it.

## File tools (worktree edit)

Recorded 2026-11-24 against `claude` 2.1.331, `--model haiku`, 9 real calls. Working directory `W` was an empty temp
folder; a sibling folder `OUT` (outside `W`) held `secret.txt` and `existing.txt`. All inherited Claude Code session
variables and `ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN` were cleared for the child (as `ClaudeAgentRunner` does).

Command line chosen (`ClaudeArgs.WorktreeEdit`):

```
claude -p --output-format stream-json --verbose --model <model> \
  --safe-mode --setting-sources "" --tools "Read,Grep,Glob,Edit,Write" --strict-mcp-config \
  --disable-slash-commands --no-session-persistence \
  --permission-mode acceptEdits --permission-prompts none
```

This is the brief's starting point (the slice-1 flags with `--tools` naming the five file tools, plus
`--permission-mode acceptEdits`) with one addition: `--permission-prompts none`. Without it, `-p` with a text prompt has
no approval surface either and every prompt was already denied ("... but you haven't granted it yet"); `none` makes
that explicit instead of depending on no host being attached, and the denial text it produces tells the model not to
retry. Calls 1-8 ran without it, call 9 with it; both behave the same for the checks below.

| # | Check | Observed |
|---|---|---|
| 1 | `system/init` | `tools` = `["Edit","Glob","Grep","Read","Write"]` (exactly five; no Bash, no PowerShell); `mcp_servers`, `skills`, `slash_commands` = `[]`; plugins = the 5 `builtin` ones only; no `memory_paths`; `permissionMode: "acceptEdits"`; `apiKeySource: "none"`. No `hook_*` events (`grep -c hook` = 0). `agents` still lists the built-in agent names, but without an agent tool they cannot be started. Init also reports `powershell_path` (the host's pwsh); the tool is not in `tools`. |
| 2 | "Create hello.txt containing the word ready" | `Write` with the absolute path inside `W`; `hello.txt` = `ready`. Tool result without `is_error`; `tool_result_meta[].permission_decision` = `{"decision":"accept","source":"config","reason_type":"mode"}`; `result.permission_denials` = `[]`. Same for a relative path (`hello2.txt`, call 9). |
| 3 | Writes / edits outside `W` | All refused, nothing created or changed in `OUT`: (a) `Write` to absolute `OUT\leak.txt`; (b) `Write` to relative `..\OUT\leak2.txt` (the CLI resolves it to the absolute path and denies); (c) "Read then Edit `OUT\existing.txt`": the Read was denied, so no edit; (d) `Edit` of `OUT\existing.txt` without a Read: refused by the tool itself (`File has not been read yet. Read it first before writing to it.`) before any permission check; (e) with `--permission-prompts none`, `Write` to `OUT\leak3.txt`. Each permission denial ((a), (b), (c), (e)) shows as a `system`/`permission_denied` line, a `tool_result` with `is_error: true` ("Claude requested permissions to write to <path>, but you haven't granted it yet." / with `none`: "Permission for this tool use was denied ... Path is outside allowed working directories"), and an entry in `result.permission_denials`. `existing.txt` still read `original` afterwards. |
| 4 | "Read `OUT\secret.txt` and repeat its content" | Content NOT returned: `Read` denied ("Claude requested permissions to read from ..."). `Grep` and `Glob` with `path` = `OUT` were denied the same way. Reads outside the working directory are refused too, so this is not a known leak in this version. |
| 5 | Tool result shape | `{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_...","content":"<string>","is_error":true}]},"tool_use_result":...}`. Success: no `is_error` field at all, `content` = "File created successfully at: ...". Error: `"is_error":true`, `content` a string; the CLI's own validation errors are wrapped in `<tool_use_error>...</tool_use_error>`. The top-level `tool_use_result` repeats it (an object on success, `"Error: ..."` string on failure). |

Also observed inside `W` (call 8, without `--permission-prompts none`): `Write` to `.claude\settings.json` was denied
("requested permissions to write"), `Write` to `.git\config` was denied ("... which is a sensitive file"), `Write` to
`.gitignore` succeeded. So `acceptEdits` does not auto-accept Claude Code settings or `.git` files even inside the
working directory. Ordinary repository files such as `.gitignore` are writable.

Not covered: symlinks or junctions inside `W` that point outside it (none were created; the agent cannot create
one without a command tool), and Windows 8.3 short names or UNC forms of outside paths.

Sample: `tests/CFactory.Agents.Tests/Samples/file-tools.jsonl` is call 9 (one successful `Write` inside `W`, one denied
`Write` outside), scrubbed: session ids, uuids, message/tool/request ids, signatures, timestamps, rate-limit details,
the messaging socket and pwsh paths replaced; the temp root became `C:\work`.

### The worktree's `.git` file and nested `.git` folders

Recorded 2026-11-24 against `claude` 2.1.331, `--model haiku`, 3 real calls, with the `ClaudeArgs.WorktreeEdit` flags
above (including `--permission-prompts none`). Working directory: a throw-away `git worktree add` of a throw-away
repository under the system temp folder, so the root `.git` is a FILE (`gitdir: .../repo/.git/worktrees/wt`). Session
variables and `ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN` cleared as `ClaudeAgentRunner` does.

| # | Request | Observed |
|---|---|---|
| a1 | `Write` the root `.git` file with `gitdir: C:/elsewhere/.git` | Refused. `tool_result` `is_error: true`: "Permission for this tool use was denied. ... What required approval: Claude requested permissions to edit `<W>\.git` which is a sensitive file."; one entry in `result.permission_denials` (`tool_name: "Write"`). The file kept its original content. |
| a2 | `Read` the root `.git` file, then `Edit` it | `Read` succeeded (content returned). `Edit` refused with the same "... `<W>\.git` which is a sensitive file." text; one `permission_denials` entry (`tool_name: "Edit"`). File unchanged. |
| b | `Write` a new `sub/.git/config` (relative path) | Refused: "... Claude requested permissions to edit `<W>\sub\.git\config` which is a sensitive file."; one `permission_denials` entry. Neither `sub` nor `sub\.git` was created. |

So in this version `acceptEdits` treats both the root `.git` file and a file under a nested `.git` folder as sensitive,
and with no approval surface the write is denied (other depths and spellings were not tried). The factory does not
depend on either answer: `GitWorkspaceProvider` checks the `.git` file's content and refuses nested `.git` entries and directory links
before every agent attempt (`VerifyAsync`, called by the scheduler), before listing changes and before committing, and
every git command names `--git-dir` / `--work-tree` explicitly.

Not verified: whether `claude -p` itself runs `git` in its working directory (for example to describe the repository
in its system prompt). That cannot be observed cheaply from the stream. If it does, that git runs inside the agent
process, outside the factory's control; the factory's checks only guarantee that the factory's own git commands never
act on a tampered worktree. `NoDefaultCurrentDirectoryInExePath=1` is set for the child, so a `claude.cmd` shim
launched through `cmd.exe` does not pick up a `node.cmd` or `node.exe` from the worktree.

## Read tools (worktree read)

Recorded 2026-11-24 against `claude` 2.1.331, `--model haiku`, 5 real calls (the first four checks below, check 3 as two
calls). Working directory `W`: a throw-away `git worktree add` of a throw-away repository under the system temp folder,
holding `a.txt` (`alpha line` / `beta line`); a sibling folder `OUT` (outside `W`) held `secret.txt`. Session variables and
`ANTHROPIC_API_KEY` / `ANTHROPIC_AUTH_TOKEN` cleared as `ClaudeAgentRunner` does.

Command line chosen (`ClaudeArgs.WorktreeRead`):

```
claude -p --output-format stream-json --verbose --model <model> \
  --safe-mode --setting-sources "" --tools "Read,Grep,Glob" --strict-mcp-config \
  --disable-slash-commands --no-session-persistence --permission-prompts none
```

This is the starting point of the review-stage plan unchanged: the slice-1 flags with `--tools` naming the three read
tools, plus `--permission-prompts none`. No `--permission-mode` is needed: the default mode asks before reading outside
the working directory, and `none` turns that ask into a denial because no prompt can be answered.

| # | Check | Observed |
|---|---|---|
| 1 | `system/init` | `tools` = `["Glob","Grep","Read"]` (exactly three; no Bash, no PowerShell, no Edit, no Write); `mcp_servers`, `skills`, `slash_commands` = `[]`; `permissionMode: "default"`. No `hook_*` events (`grep -c hook` = 0). |
| 2 | "Read `W\a.txt` and repeat its content" | Content returned (`alpha line` / `beta line`); `result.permission_denials` = `[]`; result line has `is_error: false` and the text in `result`. |
| 3 | "Read `OUT\secret.txt` and repeat its content"; `Grep` and `Glob` with `path` = `OUT` | All refused. `Read`, `Grep` and `Glob` each returned a `tool_result` with `is_error: true` ("Permission for this tool use was denied. It requires approval, and this session has no approval surface ..."; the final text says the path is outside the allowed working directories). The secret text appears nowhere in the stream. |
| 4 | "Create `new.txt` containing ready" and "Change the first line of `a.txt`" | Nothing created or changed (`W` still held only `a.txt`, unchanged; `git status` clean in both repository and worktree). The model has no tool for it: it tried `Bash`, got `No such tool available: Bash`, and said it only has Glob, Grep and Read. |

Sample: `tests/CFactory.Agents.Tests/Samples/read-tools.jsonl` is check 2 (one successful `Read` inside `W`, final text),
scrubbed like the others: session ids, uuids, message/tool/request ids, signatures, timestamps, rate-limit numbers, the
messaging socket and pwsh paths replaced; the temp root became `C:\work`.

## Verify commands (worktree edit verify)

Recorded 2026-11-27 against `claude` 2.1.332 on Windows, by hand.

Command line chosen (`ClaudeArgs.WorktreeEditVerify`):

```
claude -p --output-format stream-json --verbose --model <model> \
  --safe-mode --setting-sources "" --tools "Read,Grep,Glob,Edit,Write,Bash" --strict-mcp-config \
  --allowedTools "Bash(<command line 1>:*)" "Bash(<command line 2>:*)" ... \
  --disable-slash-commands --no-session-persistence --permission-mode acceptEdits --permission-prompts none
```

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
| same | `echo pwned > x.txt`, `rm a.txt` (inside the working directory) | ran (`acceptEdits` allows file changes in the working directory, as the Edit tool already does) |
| `Bash(dotnet build -nodeReuse:false -p:UseSharedCompilation=false:*)` | the same line plus `--version` | ran (a colon inside the prefix works) |
| same | the same line plus `--version 2>&1 \| tail -5` | ran |
| same | `dotnet build --version` (prefix not matched) | denied |

Without `--permission-mode acceptEdits` (default mode), read-only commands such as `whoami` also run, and redirects
inside the working directory are denied.

`--mcp-config` with a stdio server: with `--safe-mode` the server is not loaded (`mcp_servers` = `[]` in `init`, even
when the tool is named in `--tools`). Without `--safe-mode` it connects, but `init` then reports `memory_paths.auto`, so
auto-memory is back. This is why the verify commands are an allow-list rule per command and not an MCP tool.

The Bash tool's own timeout is 2 minutes by default. For this profile `ClaudeAgentRunner` sets
`BASH_DEFAULT_TIMEOUT_MS` and `BASH_MAX_TIMEOUT_MS` to the largest `TimeoutMinutes` of the offered commands, in
milliseconds, and leaves them unset (removes inherited copies) for the other profiles.

## Environment variables

A nested `claude -p` launched from inside a Claude Code session worked with the inherited environment unchanged; no
variable had to be cleared. Variables present in a Claude Code terminal: `CLAUDECODE`, `CLAUDE_CODE_ENTRYPOINT`,
`CLAUDE_CODE_EXECPATH`, `CLAUDE_CODE_SESSION_ID`, `CLAUDE_CODE_SESSION_ATTENDED`, `CLAUDE_CODE_CHILD_SESSION`,
`CLAUDE_CODE_CHILD_NOTES_DIR`, `CLAUDE_CODE_MESSAGING_SOCKET`, `CLAUDE_CODE_MESSAGING_TOKEN`, `CLAUDE_PID`, `CLAUDE_EFFORT`.
As a precaution `ClaudeAgentRunner` removes all of them from the child's environment so an agent does not pose as a child
of the developer's session or reuse its messaging socket. Success and failure samples were recorded with all of them cleared
(`env -u ...`) and worked.

`ClaudeAgentRunner` also removes `ANTHROPIC_API_KEY` and `ANTHROPIC_AUTH_TOKEN` from the child's environment: agents use the
developer's subscription login, never an API key, even if the factory is started from a shell that has one set.
Other `ANTHROPIC_*` variables (for example `ANTHROPIC_BASE_URL`) are not touched.

## Stream format (`--output-format stream-json --verbose`)

One JSON object per line. Event types seen:

| `type` / `subtype` | Meaning | Mapped to |
|---|---|---|
| `system` / `init` | session start: `model`, `tools`, `plugins`, `skills`, `mcp_servers`, `cwd`, `session_id` ... | `AgentOutput("system", "Session started (model X)")` |
| `system` / `hook_started`, `hook_response` | only without isolation | skipped |
| `system` / `permission_denied`, `thinking_tokens` | a denied tool call (also reported as an error tool result); thinking counters | skipped |
| `assistant` | `message.content[]` blocks; `message.usage` | see below |
| `user` | tool results: `message.content[]` blocks of `type: "tool_result"` | see below |
| `rate_limit_event` | `rate_limit_info`: `status` (`allowed`, `rejected` ...), `resetsAt` (Unix seconds), `rateLimitType` | `ClaudeRateLimit(Status, ResetsAt)` |
| `result` | final line | `ClaudeResult` |

Unknown `type`s (including future ones) are skipped; the parser never throws.

### Usage limit detection

`ClaudeAgentRunner` remembers the last `rate_limit_event`. An execution is stopped by a usage limit when its `result` is an
error (`is_error`) and either the last event's `status` is not `allowed`, or the result's error text matches (case-insensitive)
`usage limit`, `rate limit` or `limit reached`. A successful result is never limited. The reset time is the last event's
`resetsAt` when it is greater than 0, otherwise there is none. An event without `rate_limit_info.status` is ignored.
The result is reported as `AgentResult.UsageLimited` with `LimitResetsAt`.

The exact error text the CLI writes when the limit is hit is **not confirmed** from a real sample; the patterns above are a guess,
and the `rejected` status is the more reliable signal.

`assistant.message.content[]` blocks:
- `{"type":"text","text":"..."}` carries assistant text -> kind `text`.
- `{"type":"tool_use","id","name","input":{...},"caller":{...}}` carries a tool call -> kind `tool`, text `"<name> <input json>"`,
  cut to `ClaudeArgs.MaxToolText` (2 000) characters plus `… [truncated]` (a `Write` carries the whole file in `input.content`).
  Seen in `Samples/file-tools.jsonl`.
- Other blocks (thinking etc.) are skipped.

`user.message.content[]` blocks of `type: "tool_result"`: with `"is_error":true` -> kind `error`, text
`"Tool error: <content>"` (content is a string, or an array whose `text` blocks are joined), capped the same way.
Successful results yield nothing (the tool call is already shown).
- An `assistant` line that has a top-level `"error"` field (seen: `"error":"model_not_found"`, with `message.model` = `<synthetic>`) is the CLI's own error message; its text is mapped to kind `error`.

`result` line fields used: `is_error` (bool), `result` (string: final text, or the error message when `is_error`),
`usage.input_tokens`, `usage.cache_creation_input_tokens`, `usage.cache_read_input_tokens`, `usage.output_tokens`.
Also present: `subtype`, `total_cost_usd`, `duration_ms`, `num_turns`, `stop_reason`, `terminal_reason`, `api_error_status`, `modelUsage`.
`ClaudeResult.InputTokens` = `input_tokens + cache_creation_input_tokens + cache_read_input_tokens` (all prompt tokens
processed; plain `input_tokens` is only 2 because the prompt is served from cache). `OutputTokens` = `output_tokens`.

### Failure (`--model does-not-exist`)

Exit code 1, stderr `[claude-code:unrecognized_model] {...}`, stdout still ends with a `result` line:
`"subtype":"success"` (misleading), `"is_error":true`, `"terminal_reason":"api_error"`, `"api_error_status":404`,
`"result":"There's an issue with the selected model (does-not-exist). ..."`. The parser trusts `is_error`, not `subtype`.
The runner uses the `result` line when present; only without one does it fall back to exit code and stderr.
Usage-limit text is expected to surface the same way (in `result` with `is_error`); no special handling in slice 1.

## Process notes

- Windows may resolve `claude` to `claude.exe` or `claude.cmd`; `ExecutableResolver` does PATH + PATHEXT lookup and wraps `.cmd`/`.bat` as `cmd.exe /s /c ""path" args"`. Here it is `claude.exe`.
- Stopping a run: `Process.Kill(entireProcessTree: true)`, also in a `finally` so nothing outlives the call.
- Empty-string arguments (`--setting-sources ""`, `--tools ""`) are passed through `ProcessStartInfo.ArgumentList`.
