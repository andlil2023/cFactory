# cFactory: Pi and OpenAI backend development plan

## Release decisions

- One backend per factory: `claude-code` or `pi`, selected in `config.json` and applied on restart. Existing installations default to Claude Code. Keep one queue, database, and dashboard.
- Pi uses OpenAI models through **Sign in with ChatGPT**. No direct OpenAI runner, API-key mode, automatic fallback, or credentials in cFactory config.
- Pi supports text-only summarisation and the full repository pipeline: investigation, planning and replanning, implementation, review, and review fixes. Pi has no shell access. cFactory still runs the configured verification commands; Claude Code's existing agent-side self-verify is unchanged.
- A backend switch is refused while runs bound to the other backend are `Queued`, `Running`, `Paused`, `Blocked`, or `ReviewFailed`. Finish, resolve, accept where applicable, or stop those runs under their original backend first. The refusal lists the blocking IDs and states.
- `cfactory retry` reuses a run and its worktree, so it requires the run's original backend. To try a different backend, submit a new run. `proceed` already creates a new, linked run; keep that link visible because the new run inherits a specification and plan from the prior run.
- Ship `/skill:factory-submit` for interactive Pi. Keep both Claude skills unchanged. Pi acceptance-criteria write-back remains available via the existing PowerShell script, not a new Pi skill. The background worker never loads interactive skills.

## Why this approach fits the code

| Current code | Implication |
|---|---|
| `src/CFactory.Core/Abstractions.cs` defines `IAgentRunner`, `AgentRequest`, `AgentResult`, and `ToolProfile`. `src/CFactory.Host/Commands.cs` always constructs `ClaudeAgentRunner`. | Select a runner at the host composition root; keep the scheduler and stage contracts shared. |
| `FactoryConfig.ModelFor` and `ReviewerConfig.Model` resolve Claude aliases and overrides. `StepRunner` resolves models for both normal steps and nested review checks. | Keep separate Pi settings and use one consistent resolution path for every agent invocation and benchmark snapshot. |
| `PipelineSelector` and `ImplementStep` choose the self-verify tool profile and instruct the agent to run Bash when configured. | Disable agent-side self-verify before building Pi prompts. Simply hiding Bash in the runner would leave incorrect prompts and execution notes. |
| `RunScheduler` adopts paused runs on restart, and `RetryAsync` resets and reuses an existing worktree. `SqliteRunStore` has separate inserts for ordinary and benchmark runs. | Persist the backend when a run is queued and guard startup and retry. Do not infer the backend of a pending run from the current config. |
| Execution history and benchmark snapshots currently record models, not agent backends. | Add provenance to the data that is displayed and compared; do not reinterpret old model aliases. |

## Proposed configuration

How a Pi-enabled install might look (replace `<openai-model-id>` with a model available to the pinned Pi version and signed-in account):

```json
{
  "agentBackend": "pi",
  "claudePath": "claude",
  "models": { "summarise": "haiku", "implement": "sonnet" },
  "pi": {
    "defaultModel": "<openai-model-id>",
    "models": {}
  }
}
```

- `models` and `reviewers[].model` keep their current Claude meaning. Pi resolves `pi.models.<role>` before `pi.defaultModel` (`summarise`, `investigate`, `implement`, `review`). An optional `reviewers[].piModel` overrides just that reviewer; otherwise use Pi's review role model. The provider is fixed to `openai` for this release; no inference from model names. Keep both backends' settings in the file so switching does not require rewriting aliases.
- Store the worker's Pi auth profile under the factory state directory (proposed: `<CFACTORY_HOME>/pi/agent`, with the usual default when `CFACTORY_HOME` is unset). Keep the worker and profile outside any agent worktree. Sign in interactively with the supported Pi CLI; the current documented form is `pi --agent-dir <factory-pi-agent-dir> auth login openai`. Verify the syntax against the pinned version before documenting it as supported. The background worker accepts only the OpenAI OAuth credential from that profile and has no key or alternate-provider fallback.

## Implementation milestones

### 1. Prove the Pi integration on Windows

- Compare Pi CLI RPC with a small subprocess using the pinned Pi SDK. **Prefer the SDK worker:** it can explicitly control resource discovery, session storage, tools, model selection, and credentials. RPC remains an option only if it can enforce the same controls; streaming alone is not enough.
- Prove a no-tools run using the dedicated OAuth profile, with UTF-8 input over stdin and structured events on stdout. Confirm the pinned version's completion signal, authoritative final message, tokens/cache counters, login refresh behavior, and rate-limit error shape. Pi's prompt acknowledgement and `agent_end` are not final completion when it can still retry; use settled completion or the SDK's equivalent. Capture redacted fixtures, not live credentials or repository content.
- **Exit gate:** a real OpenAI text-only run streams to cFactory and finishes correctly; cancellation terminates the worker. No discovery of local resources, no API-key fallback, and no login prompts in the worker. If the OAuth/permissions contract cannot be verified, do not move Pi to repository runs.

### 2. Wire backend selection and persist the run binding

- Update `FactoryConfig.cs`, `ConfigLoader.cs`, `ReviewerConfig.cs`, `StepRunner.cs`, and host composition in `Commands.cs`. Validate the active backend and its configured roles; start only its runner. Keep existing config files valid without migration. Report missing worker/runtime, missing sign-in, or unavailable model with an actionable error; do not route to a different model or backend.
- Add a SQLite migration in `Schema.cs` and `SqliteRunStore.cs` for run backend and execution provenance. Backfill legacy runs as Claude Code, and legacy agent executions as Claude Code where identifiable; factory-only entries remain factory entries. Bind workflows at creation, including `RunScheduler.SubmitAsync`, `ProceedAsync`, and the transactional benchmark insert. Store backend, provider where known, and model on new agent executions; never store credential material there.
- Check for incompatible unfinished runs after opening/migrating the DB and before starting the host scheduler or dashboard. Guard against two hosts opening the same state directory concurrently, even on different ports. Reject cross-backend retries before resetting the worktree or writing state. Keep same-backend pause, resume, unblock, fix, and retry behavior unchanged.
- **Exit gate:** an upgraded Claude install runs without Pi installed; a clean Pi install does not need Claude; neither a backend switch nor retry can reroute existing work silently.

### 3. Enable Pi for repository runs without shell access

- Add `PiAgentRunner` under `src/CFactory.Agents/` and a version-pinned worker with a small, documented stdin/stdout contract. Use a fresh in-memory session per execution. Give summaries no tools, investigation/replanning/review only worktree read/search tools, and implementation only worktree read/search/edit/write tools. Reject `WorktreeEditVerify` at the Pi runner boundary. Keep worktree tools explicit; don't grant Pi's default tool set or load user/project settings, extensions, MCP, skills, prompt templates, or context files.
- Enforce Windows worktree path restrictions in the tool handlers, not the prompt: reject out-of-root paths, reparse-point escapes, and protected metadata/config paths; check reads, writes, and enumeration. Exercise path handling and resource isolation with negative tests. This is a tool boundary, not an OS sandbox; the factory's configured build/test commands still execute worktree code as the local user under the existing trust model.
- Update `PipelineSelector.cs` and `ImplementStep.cs` so Pi is never offered Bash, even when a repository has `selfVerify: true`. Keep cFactory's worktree checks, post-attempt build/test commands, review, feedback, and commit ordering unchanged. The dashboard/log should state that the factory runs verification for Pi.
- Normalize Pi output to existing `AgentOutput` kinds and pass the full authoritative final answer to `AgentResult.FinalText`; never reconstruct a verdict from truncated logs or tool output. Capture usage once per completed model response, preserve unknown optional metrics, and avoid treating estimated model costs as subscription charges. Cap and sanitize diagnostics. A temporary limit can use the existing queue pause/restore path because one account/backend is active; missing or revoked auth, inaccessible models, and non-retryable quota failures must not create an indefinite pause. Do not stack unbounded Pi retries on top of cFactory retries.
- **Exit gate:** Pi can complete a repository run through verified commits and final review with no shell capability. A failed verification produces the same retry feedback as Claude, and review agents cannot edit.

### 4. Publish provenance, installer support, and the Pi submission skill

- Update `CFactory.Contracts`, `DtoMapper`, dashboard run/execution views, and CLI status to show the backend. Retain existing model filters and fields. Include the effective backend, provider and model assignments (including reviewer overrides) in `BenchConfigSnapshot`, `BenchReport`, DTOs and formatter; make comparison show backend changes. Ensure pending benchmark jobs still use the recorded agent setup after restart, or fail with an explicit mismatch rather than mislabel the results. Read old reports without requiring new fields.
- Extend `install.ps1` for the chosen backend. Preserve existing configs and Claude skill installs. For Pi, check the supported Node/Pi requirements and install the pinned worker; keep browser login an explicit operator step. Reuse `skills/factory-submit/submit-pbi.ps1` and `pbi-snapshot.ps1` in the interactive Pi skill, with `/skill:factory-submit <id> [repo]` examples and no change to how the PBI snapshot is passed. Put the interactive skill in the user's Pi skill path, not the dedicated worker profile.
- Update `README.md` with install and login, model configuration, tool differences, common failures, switching/rollback steps, and the optional smoke test. Rolling back to Claude means switching config after clearing Pi's unfinished runs; it does not require reverting the database migration.
- **Exit gate:** both backend install paths and the shared history work; the same benchmark case can be run separately on Claude and Pi and the report identifies the difference.

## Test and rollout checklist

- **Runner/worker tests:** use a deterministic fake Pi worker, like `tests/FakeClaude`, plus transcript fixtures. Cover streamed output, final structured JSON after tool calls, no final event, malformed events, subprocess exit/stderr, Unicode and long prompts, cancellation and child cleanup, usage without double counting, temporary limits versus auth/quota, and no secret leakage. Exercise tool enforcement separately from the fake protocol tests.
- **Host, scheduler and storage tests:** legacy config, backend selection, role/reviewer model resolution, seeded legacy DB upgrades, both directions of switching, every unfinished state, same- and cross-backend retry, benchmark bindings, concurrency on one state directory, and old/new DTOs. Keep the existing Claude runner and scheduler test suites intact.
- **Workflow tests:** with a disposable repo, test successful verify and commit, failed verify and retry feedback, read-only reviews, review fixes, and restart/resume. Test the installer and submission skill with stubbed dependencies so CI does not need real accounts.
- **Release check (opt-in):** on Windows, use a scratch `CFACTORY_HOME` and test repo. Sign in, run a summary, then submit a PBI and verify investigation, edits, cFactory-run tests, reviews, commit, and provenance. Run one small benchmark per backend, drain between them, and compare the reports. Confirm an unfinished Pi run blocks switching to Claude and switching back succeeds once the queue is clear.

## Deferred

Per-run or per-role backend selection, API-key auth, a direct OpenAI runner, agent-side Pi self-verify, and an interactive Pi write-back skill. This document is a development plan; no implementation or live validation is included.
