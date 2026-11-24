# cFactory increment 1: worktrees and a real implement stage

Date: 2026-11-24
Status: approved by the user 2026-11-24
Parent: `docs/superpowers/specs/2026-11-24-cfactory-infrastructure-design.md` (section 4, item 1)

## 1. Intent and why

Slice 1 proved the plumbing: a run is queued, one headless agent summarises the
PBI, and the dashboard shows it. Nothing touches code yet.

This increment makes a run change code. The factory creates a git worktree of
a target repository, an agent implements the PBI there, and the factory
commits the result on a branch the developer can inspect. It also puts in
place the mechanism the later pipeline depends on: when an attempt fails, the
factory records why in a structured form and gives that to the next attempt,
so the second attempt has a better chance than the first.

Build, test, review, task splitting and PR creation are later increments. This
one must leave a structure they plug into without restructuring.

## 2. Goals

At the end of this increment a developer can:

1. List target repositories in `config.json` and submit a PBI against one:
   `cfactory submit --pbi <id> --snapshot-file <f> --repo <name>` or
   `/factory-submit <id> <repo>`.
2. See the factory create a worktree on a new branch, without touching the
   developer's own checkout of that repository.
3. See an agent edit files in that worktree, with its tool calls visible in
   the run's output on the dashboard.
4. See a failed attempt produce a feedback record, and the next attempt start
   in a fresh agent context with that record in its prompt.
5. Find the result as one commit on branch `cfactory/run-<id>`, with the
   repository, branch, worktree path, commit and changed files shown on the
   dashboard.
6. Still submit without `--repo` and get the slice-1 summarise run.

## 3. Non-goals

- No build or test of the result (increment 2). The developer builds in the
  worktree by hand.
- No review agent, rules, investigation, task splitting, evidence report.
- No push, no PR, no fetch from a remote.
- No dashboard actions; it stays monitor-only.
- No automatic clean-up of old worktrees beyond the `cfactory clean` command
  below.
- No time limit on an agent run; `cfactory stop <run-id>` is the way out.
- The target repository's own `CLAUDE.md` and settings are not given to the
  agent (the agent stays isolated; rules arrive with the rules increment).

## 4. Anti-goals

- The implement agent being able to run commands on the developer's machine.
- The agent changing anything outside its worktree, including the developer's
  checkout, the factory's state directory, and the PBI snapshot.
- A failed attempt whose reason is lost, or reaches the next attempt only as
  free text nobody can inspect.
- Retrying on failures a retry cannot fix (Claude not logged in, usage limit,
  unknown model).
- A step structure that increment 2 has to take apart to add build and test.

## 5. Constraints

- Everything in the parent design still holds: Windows 11, .NET `net10.0`,
  factory on the host, SQLite, `claude -p` with the developer's subscription
  login, no API keys, loopback only.
- `git` on PATH is a new prerequisite; `install.ps1` checks for it.
- A factory and database from slice 1 already exist on a developer machine.
  The database must be upgraded in place; existing runs must stay readable.
- Factory and dashboard share `CFactory.Contracts`. Both are replaced together
  by `install.ps1`; no compatibility between mixed versions is required.

## 6. Approaches

**A. Steps of two kinds — chosen.** Today a stage only builds a prompt. A
pipeline becomes an ordered list of steps, each either an *agent step* (a
prompt, a tool set, attempts with feedback) or a *factory step* (code the
factory runs itself, such as creating the worktree or committing). Git work
sits in a new library behind an interface and calls the `git` command.
Increment 2's build and test become further checks on the implement step
(see 8.4), run by the factory and producing feedback. Cost: `IStage`,
`RunScheduler` and their tests change now.

**B. Keep `IStage`; put worktree, commit and attempt logic into
`RunScheduler`.** Least change now. The scheduler (275 lines, already the most
delicate file) grows several responsibilities, and increment 2 has to do the
split anyway. Rejected.

**C. LibGit2Sharp instead of the `git` command.** No child processes, but its
worktree support is thin and `git` is already on every developer machine.
Rejected.

Chosen by the user: A.

## 7. Decided by the user

- A git worktree per run; a real implement agent.
- The implement agent gets file tools only: Read, Grep, Glob, Edit, Write. It
  cannot run commands.
- Build and test are performed by the factory itself, not by an agent, from
  commands in configuration. That is increment 2 and is not built now.
- A failed attempt's feedback is passed to the next attempt in a structured
  form (JSON or similar).
- Approach A.

## 8. Design

### 8.1 Configuration

`config.json` gains:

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

- `repos`: name → local clone path and the ref new work is cut from. Empty by
  default.
- `maxAttempts`: attempts per agent step, default 3.
- `worktreeRoot`: where worktrees are created; `null` means
  `<state dir>\worktrees`. It can be set to a short path such as `C:\cf`
  because the target repositories have deep paths and Windows path limits
  apply.
- A config file from slice 1 without these keys loads with the defaults, and
  an existing `models` map without `implement` gets `sonnet` for it.

### 8.2 Submitting

- `cfactory submit` gains `--repo <name>`. `SubmitRequest` carries it.
- The factory checks the name against `repos` when the run is submitted. An
  unknown name is refused with a message listing the configured names; nothing
  is queued.
- `/factory-submit <id> [repo]`: `submit-pbi.ps1` gains `-Repo` and passes it
  through. Without it the run is a summarise run, as today.
- `cfactory status` shows the repository name for runs that have one.

### 8.3 Run data

A run gains: `Repo` (name, null for summarise runs), `Branch`, `WorktreePath`,
`CommitSha` (null until the commit step succeeds).

An execution gains `Attempt` (1-based). Factory steps are recorded as
executions too, with role `factory` and an empty model, so their output shows
on the dashboard like an agent's.

New: attempt feedback, one row per failed attempt:

```json
{
  "attempt": 1,
  "source": "implement",
  "reason": "no-changes",
  "summary": "The agent finished without changing any file.",
  "details": "<tail of the relevant output>",
  "changedFiles": []
}
```

- `source`: the step that judged the attempt (increment 2 adds `build`,
  `test`).
- `reason`: a short machine-readable code. This increment has one:
  `no-changes`.
- `details`: capped at 8 000 characters, keeping the end.
- Stored as JSON text in SQLite together with run id, step name, attempt and
  time. Append-only.

Database upgrade: the schema gets a version number (`PRAGMA user_version`).
On open, the store adds the new columns and table to a slice-1 database.
Existing runs read back with `Repo` null.

### 8.4 Pipelines and steps

The pipeline is chosen per run:

- Run without a repository: `summarise` (agent step, no tools) — unchanged
  behaviour.
- Run with a repository: `prepare-workspace` (factory step) → `implement`
  (agent step with attempts) → `commit` (factory step).

Step kinds:

- **Factory step:** receives the run and a way to write output lines; returns
  success or failure with a reason. A failure fails the run.
- **Agent step:** has a role (selects the model), a tool profile, a prompt
  built from the run plus all earlier feedback for this step, and an ordered
  list of checks. After the agent finishes, the factory runs the checks in
  order; each returns "accepted" or a feedback record, and the first feedback
  record ends the attempt. This increment has one check (`no-changes`).
  Increment 2 adds build and test as further checks in the same list: they are
  code the factory runs, their output becomes the feedback `details`, and a
  failure starts the next implement attempt. `maxAttempts` counts attempts
  whatever check rejected them. The `commit` step stays last, so the one
  commit per run is made only after every check has accepted.

Attempt loop for an agent step:

1. Start attempt *n* in a fresh agent process, in the same worktree as earlier
   attempts, so it sees and can repair what they left.
2. If the agent process itself fails (non-zero result, `is_error`, usage
   limit, model not found): the run fails with that error. No retry.
3. Otherwise run the step's check. Accepted → next step.
4. Not accepted → store the feedback record. If *n* < `maxAttempts`, start
   attempt *n*+1; otherwise the run fails with
   `Step 'implement' did not succeed after <n> attempts: <last summary>`.

A stop request ends the run as Stopped at any point, as today.

The scheduler writes one `system` output line at the start of each execution
(`implement, attempt 2 of 3`), so the flat log on the dashboard has visible
boundaries.

### 8.5 The implement step

- **Prompt:** instructions, the PBI snapshot in a `<pbi>` block, and, from the
  second attempt on, the earlier feedback records as a JSON array in a
  `<previous_attempts>` block. Instructions say: implement the PBI in the
  current directory; change only files in this directory; do not run git;
  finish with a short summary of what was changed.
- **Tool profile:** Read, Grep, Glob, Edit, Write. Everything else stays as in
  slice 1 (isolated from the developer's Claude Code configuration), with file
  edits accepted without a prompt.
- **Check:** ask the workspace for changed files. None → feedback
  `no-changes`. Any → accepted.

### 8.6 Workspaces (git)

New library `CFactory.Workspaces`, behind an interface defined in
`CFactory.Core` so scheduler tests use a fake. It runs `git` as a child
process and offers:

- **Create:** `git worktree add` at `<worktreeRoot>\run-<id>` on new branch
  `cfactory/run-<id>`, cut from the repository's `baseBranch` as that ref
  stands in the local clone. No fetch.
- **Changed files:** tracked changes plus untracked files, as paths relative
  to the worktree.
- **Commit all:** stage everything and commit with message
  `cfactory run <id>: <title>` followed by the PBI source; returns the commit
  id. Uses the developer's own git identity. Commit hooks do not run (see
  "Agent-written files are untrusted" below).
- **Remove:** `git worktree remove`; the branch is kept.

**Agent-written files are untrusted.** The agent may not run commands, so the
factory must not run anything the agent could have written or redirected:

- Hooks are disabled for every git command the factory runs in a worktree
  (commit without hooks, hooks path pointed at nothing). A repository that
  keeps hooks in the tree (`.githooks/`, `.husky/`) would otherwise let the
  agent edit a script that the commit then executes.
- The worktree's `.git` file sits inside the agent's working directory and
  could be rewritten to point at another git directory (the developer's
  checkout, or one the agent built with its own config). The factory records
  the worktree's real git directory when it creates the worktree and passes
  git directory and work tree explicitly on every later git command, so the
  `.git` file is never what decides where git acts. Before committing it also
  checks the `.git` file still has its original content; if not, the run
  fails with reason `workspace tampered` and nothing is committed.
- Workspace tests cover both: a hook present in the tree does not run, and a
  rewritten `.git` file fails the run without touching any other repository.

`prepare-workspace` fails the run with a clear reason when: the configured
path is not a git repository, `baseBranch` does not resolve, the worktree
folder or the branch already exists.

Git operations on the same repository are serialised inside the factory,
because `maxActiveRuns` may be above 1.

The worktree is kept when the run ends, whatever the outcome, so the developer
can look at it. `cfactory clean <run-id>` removes the worktree of a finished
run (and refuses for a queued or running one).

### 8.7 Agent launch

- `AgentRequest` gains a tool profile: `None` (slice 1 behaviour) or
  `WorktreeEdit`. The runner maps the profile to command-line flags; the fixed
  flag list in the runner's constructor goes away.
- `WorktreeEdit` is the slice-1 flag set with `--tools ""` replaced by the
  five file tools, plus a permission setting that accepts edits inside the
  working directory.
- **This must be verified against the installed `claude` before anything else
  is built** (first build step, recorded in `docs/claude-cli-notes.md`):
  1. the `init` event lists exactly the five tools, and no hooks, skills, MCP
     servers or user plugins;
  2. an edit inside the working directory succeeds with no prompt;
  3. a write or edit outside the working directory is refused;
  4. whether Read, Grep and Glob can reach files outside the working
     directory.
  If 3 does not hold, stop and report: the "nothing outside the worktree"
  anti-goal would be broken and the design needs another answer. The outcome
  of 4 is recorded as a known limit either way.
- **Output:** tool calls are already mapped to `tool` lines. A tool call's
  text is cut to 2 000 characters, because Edit and Write carry file content.
  Tool results are shown only when they are errors, as `error` lines.

### 8.8 Dashboard

Monitor-only, same layout. The run view gains:

- Repository, branch, worktree path and commit in the header fields.
- An **Attempts** block listing each feedback record (attempt, source, reason,
  summary; details behind an expander).
- A **Changed files** list once the commit step has run.

The sidebar and overview are unchanged apart from summarise and implement runs
both appearing in them. `RunDto` and `RunDetailDto` carry the new fields.

### 8.9 Error handling

| Situation | Result |
|---|---|
| `--repo` names an unknown repository | submit refused, nothing queued |
| Repository path missing or not a git repository | run Failed at `prepare-workspace` |
| Branch or worktree folder already exists | run Failed at `prepare-workspace` |
| Agent process error, usage limit, model not found | run Failed, no retry |
| Agent changed nothing | feedback `no-changes`, next attempt |
| Attempts used up | run Failed with the last feedback summary |
| Commit fails (nothing to commit, identity not set) | run Failed at `commit`; worktree keeps the changes |
| Worktree `.git` file changed by the agent | run Failed at `commit`, reason `workspace tampered`; nothing committed |
| Stop during any step | run Stopped; worktree kept |
| Factory restarted mid-run | run Failed "factory restarted" (as today); worktree kept |

## 9. My calls (open to correction)

- `implement` defaults to model `sonnet`.
- Base is the local ref, no fetch. Risk: work is cut from a stale base if the
  developer has not pulled. Setting `baseBranch` to `origin/main` and fetching
  by hand works today; fetching can be added with the PR increment.
- Later attempts continue in the same worktree rather than starting clean.
- Only `no-changes` triggers a retry now; agent process errors do not.
- Factory steps are stored as executions with role `factory`.
- Commit hooks do not run on the factory's commit, because the agent could
  edit in-tree hook scripts and that would be the agent running commands.
  Cost: a repository that relies on a pre-commit hook (formatting, checks)
  does not get it on factory commits; such checks belong in increment 2's
  configured commands.
- Build and test (increment 2) are checks on the implement step, and the
  commit comes after them.
- The run stores the repository path it was created with, so `cfactory clean`
  still works after `config.json` is edited.
- One commit per run, made by the factory, not by the agent.
- Worktrees are kept until `cfactory clean <run-id>`.
- Tool-call output is cut to 2 000 characters; tool results show only on
  error.
- No agent time limit in this increment.
- First real target is this repository (cFactory), not c4D_Server.

## 10. Testing

- Core: scheduler tests with a fake runner and a fake workspace — pipeline
  choice, attempt loop (accepted first time; `no-changes` then accepted;
  attempts used up; agent error not retried; stop during each step), feedback
  passed into the next prompt.
- Workspaces: tests against throw-away git repositories created in a temp
  folder — create, changed files (tracked, untracked, none), commit, remove,
  and each failure listed in 8.6.
- Storage: new fields round-trip; feedback append and list; upgrade of a
  slice-1 database file.
- Agents: flag set per tool profile; tool-call truncation; tool-result error
  lines; a recorded sample of a real run with file tools.
- Host: `--repo` handling, unknown repository refusal, `clean`.
- Dashboard: bUnit tests for the new run-view blocks.
- Manual end-to-end, documented in the README: configure this repository,
  submit a small text or PBI run with `--repo cfactory`, watch attempts and
  tool calls, inspect the branch and worktree, run `cfactory clean`.

## 11. Left to the builder

Type and member names, table and column names, exact API routes, the wording
of prompts and messages, how the tail of `details` is chosen, the look of the
new dashboard blocks, and how the manual CLI verification in 8.7 is scripted.
