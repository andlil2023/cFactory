# Proposal: bounded task scope without fragmenting issue acceptance

Status: initial prompt guidance, documentation and synthetic regression tests implemented locally; not deployed. Remaining recovery steps below are a proposal, not completed work.

## Local verification

- Focused investigation/replanning/parser tests: 115 passed.
- Unfiltered solution rerun: 4,074 passed, zero skipped. The first invocation timed out and recorded a recovery-test failure (`RunnerReturned` versus `IntentRecorded`); all four cases passed in isolation and the complete rerun passed. Do not treat the first invocation as successful.
- Explicit Pi worker gate: 79 passed, zero skipped.
- Read-only independent review of the scoped change: no findings.
- Before PR creation, isolated the six-file patch onto current `origin/main` (base `5c2f380`) in a separate worktree without the unrelated edits. Its unfiltered solution run passed: 4,139 tests, zero skipped, including the candidate Pi worker gate.

The synthetic recording-agent tests establish delivered guidance, preservation of twelve criteria and proof owners through the store, and inclusion of the complete specification in final review. Three- and four-criterion task fixtures establish that the target remains soft. They do not measure actual model planning quality. The initial verification included unrelated checkout edits; the subsequent isolated-worktree verification above excludes them. No live model experiment or production deployment was performed.

## Problem

An issue-wide acceptance-criteria ceiling limits the specification, not the size of an implementation task. Raising that ceiling does not ensure decomposition. `ProceedAsync` copies the existing specification and tasks without investigation; when no tasks exist, implementation falls back to one task. Proceeding therefore cannot be used to obtain a new plan under changed planning settings.

## Proposed planning policy

- Retain the complete issue specification and independent final review against every criterion.
- Target one to three acceptance criteria per implementation task. This is planning guidance, not an automatic rejection threshold or a quota.
- Prefer one coherent, independently verifiable behavior per task. Keep implementation, necessary wiring, regression tests and required execution together.
- Permit more than three criteria when they form one inseparable behavior; require an explicit explanation of cohesion and proof. Do not split merely to meet arithmetic.
- Do not use a three-criterion target as permission to put several unrelated behaviors into a single criterion.
- Assign each criterion a named completion/proof owner. Supporting tasks may reference the same criterion with their scoped contribution; support does not imply full satisfaction.
- Include compatibility and privacy obligations from the first producer onward. Give documentation and cross-consumer parity explicit owners.
- Respect the existing task ceiling. If coherent tasks cannot fit, report the smallest required operator decision rather than silently bundling unrelated work or dropping obligations.
- Keep an independently configured, generous issue-wide safety ceiling. Do not make it the normal decomposition mechanism. Decide any default increase separately; the local repository setting is not a shipped default change.

The existing verification ownership field already identifies one covering task. Extend that convention rather than introduce another competing ownership structure unless implementation inspection establishes a need.

## Initial implementation scope

1. Update `InvestigationPrompt` task guidance to state the target, cohesion exception and completion ownership. Reconcile the current instruction to make tasks larger when the task ceiling is reached: it must not override coherent task boundaries or evidence requirements.
2. Apply equivalent guidance to replanning after inspecting its prompt and consumers. Preserve recovery budgets, dispatch, verification and review acceptance behavior.
3. Keep `proceed` semantics unchanged in this change. Document that a fresh investigation requires a fresh submission. A separate UX follow-up may warn about broad fallback tasks; do not silently turn proceed into reinvestigation.
4. Document issue-level versus task-level limits and how to inspect a plan before proceeding. No scheduler behavior change or automatic reuse of failed candidates is included.

## Verification plan

- Prompt tests prove the intended guidance is present, including cohesion exceptions and preservation of full issue acceptance. These prove wording, not model planning quality.
- Recording-agent investigation tests prove the dispatched request receives that guidance and the repository AC ceiling independently of the task ceiling.
- Synthetic plan fixtures use twelve coherent criteria distributed over bounded tasks; verify complete criterion references, unambiguous verification ownership and preservation through persistence/reload where applicable.
- Include a coherent task covering four related criteria so a soft target does not accidentally become a hard rejection.
- Preserve tests for unknown criterion IDs, missing coverage, ownership, task limits and clarification. Add only missing cases after auditing existing coverage.
- Preserve proceed-copy behavior and full-issue final review. Never claim fixture plans demonstrate that a live model will reliably decompose arbitrary issues.
- Run focused tests and the unfiltered solution; run the Pi worker gate if changes affect its delivered request/protocol. Evaluate actual model planning only with explicit authorization and synthetic inputs.

## Reliability-report recovery plan

Keep the stopped candidate untouched until a private backup captures tracked and untracked files. Do not clean its worktree, cherry-pick the entire candidate or treat historical passing tests as evidence for subsequent edits.

Before a fresh investigation, settle these decisions explicitly:

- Use evidence-limited metrics: individual resolution and non-progress remain unknown when persisted evidence cannot establish them. Approval, disappearing findings and implementer claims alone are insufficient.
- Verify that the owning test gate can invoke the real Python report and regression suite, and compare actual offline/dashboard results on identical synthetic histories.

Suggested coherent delivery groups within the same issue:

1. First-review/repair convergence and evidence coverage, including incomplete prefixes, linked recurrence and unchanged versus changed candidate contrasts.
2. Panel consolidation and independently evidenced ownership/integration attribution; do not make integration depend on duplicate findings.
3. Repair effort attribution, execution identity and interval union, including automatic final-suite repair tasks.
4. Run completion populations, exclusions, retry/intervention distinctions and shared persisted parity fixtures.
5. Terminal and recovered incidents, producer-matched diagnostics, ambiguous evidence and malformed legacy input handling.
6. Existing-view presentation, safe contributor links, documentation and integrated parity/compatibility checks, building on each metric owner's already verified projection.

These are candidate task boundaries, not new issue ACs. The fresh investigator must map the complete original issue to owners and refine dependencies so every intermediate commit builds and passes its owning checks. Metric definitions, safe projection and parity evidence belong with the metric, not solely in the final presentation task.

Reuse individual changes only after reviewing their dependencies and re-running the relevant checks. Treat a stopped repair's newest edits as unverified. Do not submit a replacement run until the complete plan and proof capabilities have been inspected.
