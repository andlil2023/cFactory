# Review panel: choose reviewers from the changed files

Date: 2026-11-30
Status: draft
Source: pi-factory's `reviewRouting: "task-specific"` (`src/review-routing.ts` and the README section "Specialist
reviewers" in `C:\Users\AndersLillrank\source\repos\Anders\pi-factory`).
Builds on: the review panel (`ReviewPanelStep`), and the `security` reviewer (spec `2026-11-30-security-reviewer.md`)
when it exists. Should be implemented after the review panel log (spec `2026-11-30-review-panel-log.md`), which
already logs reviewers that are configured but not run.

## 1. Intent and why

Every enabled panel reviewer runs on every run. A change to the README alone still runs a UI reviewer, a test
coverage reviewer and an edge-case reviewer. With more reviewers enabled, that costs time and tokens for nothing.
This change lets a repository choose, per panel round, which enabled reviewers run, from the files the run changed.

## 2. Configuration

- `reviewRouting` in `config.json`, top level and per repository (the repository wins): `"all"` (default: every
  enabled reviewer runs, as today) or `"changed-files"`.
- Optional per reviewer: `paths`, a list of globs in the same syntax as rule `paths` (forward slashes, case-insensitive,
  anchored at the repository root, `**` crosses folders). Built-in defaults when `paths` is not set:

| Reviewer | Default selection under `changed-files` |
|---|---|
| `acceptance` | always |
| `code-quality` | any changed file that is not documentation (`**/*.md`, `**/*.txt`, `**/*.rst`) |
| `test-coverage` | any changed source or test file (not documentation) |
| `edge-cases` | any changed source file (not documentation, not test files) |
| `security` | changed files matching `**/*Auth*`, `**/*Security*`, `**/*Secret*`, `**/*Credential*`, `**/*Token*`, `**/*Api*/**`, `**/*Process*`, `**/*Command*`, config files (`**/*.json`, `**/*.config`, `**/*.yml`, `**/*.yaml`, `**/*.ps1`), and any file type the rules do not know |
| `ui` | `**/*.xaml`, `**/*.razor`, `**/*.cshtml`, `**/*.css`, `**/*.html`, `**/*.tsx`, `**/*.jsx`, `**/Views/**`, `**/Components/**` |
| custom reviewer without `paths` | always |

- Uncertainty rule: when the changed files cannot be read, every enabled reviewer runs.
- Text in the specification (criteria or summary) may add a reviewer (for example the word "UI" or "security"), never
  remove one that the paths selected.

## 3. Behaviour

1. Before a panel round starts, the factory computes the selected reviewers from the files changed between the run's
   base commit and the current worktree, and stores, for each enabled reviewer, `selected` or `not selected` with the
   reason (the first matching changed file and glob, or "only documentation changed").
2. Reviewers not selected do not run. They are shown on the run page's Review panel block as `not run` with the
   reason, and listed in the round's start log line.
3. A later round of the same run may add reviewers (for example a fix task changed a UI file), never drop a reviewer
   that an earlier round selected. Removing a reviewer from `config.json` is the only way to drop it.
4. The outcome rules are unchanged: every selected reviewer must pass.
5. Storage uses the existing review records (for example a review row with status `skipped` and the reason as its
   summary), so no schema change is needed. If a schema change turns out to be necessary, use the next free
   `user_version`.

## 4. Acceptance criteria

1. With `reviewRouting: "all"` or no setting, every enabled reviewer runs, as today. Existing tests pass unchanged.
2. With `"changed-files"`, a run that changed only `README.md` runs `acceptance` only; a run that changed a `.xaml`
   file runs `ui`; a run that changed `src/Auth/Login.cs` runs `security`; a run with no readable changed files runs
   all enabled reviewers. Unit tests on the selection.
3. A reviewer's own `paths` replace its default globs. Config and selection tests.
4. Specification text can add a reviewer but never remove one selected by paths. Unit test.
5. A later round keeps every reviewer an earlier round selected, and may add more. Scheduler test.
6. The reason for each selected and not-selected reviewer is stored, shown on the run page, and logged.
7. The README describes `reviewRouting`, the default globs, the uncertainty rule and the no-drop rule.
