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

The prompt is written to stdin (then stdin is closed) while stdout is already being read, so a child that writes before it has read all of its input cannot deadlock. `ClaudeAgentRunner` adds the first six arguments;
`ClaudeArgs.ReadOnlyIsolated` holds the rest. `--verbose` is required for `stream-json` with `-p`.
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
- Not verified: behaviour of `--permission-mode` (irrelevant with no tools). Later slices that need tools will need `--tools "Read,Grep,..."` plus a permission decision; re-verify isolation then.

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
| `assistant` | `message.content[]` blocks; `message.usage` | see below |
| `rate_limit_event` | rate limit info | skipped |
| `result` | final line | `ClaudeResult` |

Unknown `type`s (including future ones) are skipped; the parser never throws.

`assistant.message.content[]` blocks:
- `{"type":"text","text":"..."}` carries assistant text -> kind `text`.
- `{"type":"tool_use","id","name","input":{...}}` carries a tool call -> kind `tool`, text `"<name> <input json>"`. Not seen in real samples (no tools); shape per the stream-json format, covered by a hand-written test line.
- Other blocks (thinking etc.) are skipped. `user` lines (tool results) are not mapped in slice 1.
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
