# Task completion gate (#275–#279)

An implementation handoff asks for evaluation. It does not declare a task complete. The existing task loop still owns the edit, verification-repair, review, recovery, and commit sequence. The final verification suite and final review panel remain separate gates.

## Definition of Done

Implement the assigned behavior without breaking compatibility. Demonstrate every assigned criterion at the requested level, including the discriminating assertion or manual observation, and resolve outstanding findings or obtain an applicable authorized decision. Build and run the configured checks for the same candidate, including required cases. Existing adequate tests count. A missing result is not a pass, and a passing test does not certify the behavior. Independent review judges coverage and disputes. Only the owning task gate can authorize commit. Task completion does **not** substitute for final full verification, panel review or final acceptance.

For ordinary work with test criteria, the implementer and independent reviewer each trace required observations to assertions. For example, if order matters, check whether reversing the result would change an actual expectation. A symmetric example can still be useful for other obligations; inspect the suite as a whole before calling this a gap. Keep required cases when strengthening another example. This is guidance, not an extra handoff field, a requirement to run mutation tests, or a new reason to block review.

## Where goals come from

`task_completion_goals` is a projection, not a stored plan or a second agent response schema. The factory reconstructs it on dispatch (including after reopening) from these records:

| Source | What it contributes |
| --- | --- |
| Current persisted task and specification | Assigned criterion IDs, behavior, test/review/manual strategy, applicable gaps and accepted assumptions. Verification-plan ownership and existing evidence are investigation context, not observed outcomes. |
| Task evidence | A planned condition and expected observation, plus any owned fixture or explicit case requests. The example does not extend the criterion. |
| Review and replan records | Persisted assigned blockers and the current authoritative rejection, with source IDs. Earlier rejected attempts are history, not additional obligations. |
| Panel repair assignment | Original panel finding references are obligations; criterion references are context only. Source review records must resolve before dispatch. |
| Operator interventions | Applicable decisions, oldest first; the latest applicable decision controls interpretation and waives nothing it does not state. |

Initial implementation, review repair and verification repair receive these goals. For an ordinary task the goals carry the assigned test criteria instead of adding a second `required_tests` checklist; non-task and evidence-only requests retain their existing full-PBI list. Ordinary task continuations retain the latest linked review, subsequent verification failure, outstanding handoff, same-attempt correction reservation and latest feedback (deduplicated by row). A no-edit outcome cannot displace the actionable failure. Superseded rows stay in storage for audit, escalation and budget decisions. Explicit checkpoint resume still delivers the complete sanitized source feedback. Review repair still uses the strict disposition contract; a disposition is a claim for independent judgment. Repair requests include the current check diagnostic or finding and distinguish those observations from prior agent claims. Existing adequate tests count. For a legacy task without a specification, the PBI, task and any persisted evidence or review obligations still apply; the factory does not invent criterion definitions or test identities. A manual observation is not converted into a test execution requirement.

## What the factory checks

1. Validate the existing handoff and no-change gates. A malformed disposition, an evidenced edit denial, a parked dependency, and a valid no-change proposal keep their existing routes. A clean handoff with an explicit execution goal still unproved can use remaining implementation attempts; agent prose cannot turn it into an external blocker or a success.
2. Run configured checks once for the pass, in the existing order. A failed build, failed test, timeout, or unavailable mandatory evidence cannot reach approval review. Recognized failures within the current attempt can use its existing verification-repair allowance. A missing tool or unreadable result is not a request to edit application code.
3. For impact selection, use actual selected TRX outcomes. Required fixtures select tests in their owning project. Explicit cases force their method into selection and are matched to the project, fully qualified method, and optional **exact** runtime row name. An empty impact selection is valid only when execution obligations are not missing. An explicitly filtered or runsettings-scoped configured command stays scoped; impact selection must not override its filter to make a named result pass.
4. With or without impact selection, a compatible configured `dotnet test` command can write a private TRX report for explicit case and fixture requests, preserving its configured project, arguments and filter. A build or arbitrary zero exit is not proof of those rows. Unsupported reporting is a missing capability, not a pass. An ordinary task assigned a test criterion with independent review captures compatible configured reports even when the planner supplied only an example or no named requests. This does not add a required case or widen a filter. The reviewer can query current-pass results by exact method or case name even when the excerpt omits passing rows. Panel repairs and evidence checkpoint rechecks also capture compatible configured reports without named cases, so the reviewer can inspect newly added or reorganized tests. A panel repair inherits completed ordinary tasks' execution requirements but never their results. Other tasks without such requirements keep their configured contracts; no configured check means no observed compilation or execution.
   For `fixtureFiles`, combine configured and selected results from the same pass only when the owning project, DLL path and SHA-256 of the built DLL agree. The configured report identifies the DLL by TRX `codeBase`; impact selection uses the DLL passed to the runner and rejects a conflicting `codeBase`. Check every fixture method in each output's inventory. A filter covering only an unrelated test need not repeat a complete selection from that output. Another framework or a rebuilt DLL with different contents cannot fill gaps. A pass cannot cancel a skipped, failed or ambiguous fixture row. All required commands must succeed before independent review.
5. Bind the check pass to its task, check scope, and candidate. The Git provider uses the workspace checkpoint (registered worktree, branch/HEAD, proposed tree and working bytes). Require the same candidate through approval review and check again before commit. Evidence and the in-memory authorization are discarded between passes and never restored as fresh on reopening. Factory observations remain in execution output for diagnosis; quick checks cannot supply authoritative readiness.
6. Green checks allow independent judgment. Review reads the candidate and can reject a green test that lacks a discriminating assertion. The next edit request retains the other assigned goals and names the missing observation. An independently grounded must finding marked `missingExecutionEvidence: true` instead stops for factory proof recovery, preserving separate actionable findings. For an ordinary criterion-only execution blocker, supply an applicable test criterion and `criterionEvidence` with `kind: "execution-evidence"`, a nonblank `trigger` identifying the required observation and a nonblank `failure` explaining the missing outcome. This is not a test gap or a command failure. An unreadable verdict gets the existing single review retry with bounded format guidance, not approval or a new writer attempt. Resuming a validated evidence checkpoint permits fresh checks and independent review, not another writer attempt. Approval and commit require a fresh pass; exhaustion or unsafe continuation does not authorize either one.

An explicit execution request can be persisted with the task example, for example:

```json
{
  "criterion": "AC1",
  "condition": "An invalid value is submitted",
  "expected": "Reject it without writing",
  "fixtureFiles": ["tests/Storage/BoundaryTests.cs"],
  "requiredCases": [
    {
      "project": "tests/Storage/Storage.Tests.csproj",
      "method": "Storage.Tests.BoundaryTests.RejectsInvalid",
      "caseName": "RejectsInvalid(value: -1)"
    }
  ]
}
```

Only name identities required by the PBI or known from the configured repository; use a method without `caseName` when all its rows are required. Task gates do not change the separately enrolled final-suite repair protocol. Planning, implementation, repair, correction, review and replan limits are unchanged.

## Inspecting a run

Open **Task completion** on the run page, including for a single task. Compare the candidate digest, execution and attempt with **Attempts** and the review records. The digest identifies a factory verification snapshot, not a commit SHA. The latest observed commands include their exit codes. The selected/configured test excerpt shows up to 40 actual rows, non-passes first; inspect the owning implementation execution's `test-impact-evidence` or `task-test-evidence` output for the full invocation. Required execution proof lists obligations, not results. A task-review approval applies to the change, not a separate per-criterion verdict.

- **Unknown**: no authoritative outcome, including older runs. **Stale**: a newer edit, interruption or invalid candidate superseded the displayed observation. **Failed**: a command or required proof failed. **Observed**: factory results are recorded; review may still reject them.
- **External decision needed** comes from a parked dependency or factory clarification. A reported impediment is an unverified claim, not a scheduling decision. **Factory budget exhausted** comes from the task gate's exhausted attempt record, not model prose, a quick-check cap or a provider pause.
- The host reconstructs the view from each run's tasks, specification, source reviews and factory-only `task-gate` execution records. These records contain selected fields, not model responses, hidden reasoning, environment values or raw diagnostics. Reconnecting reloads this read-only projection. It never grants approval or schedules a retry.

## Repair continuity and recovery boundaries

Both backends use fresh requests; neither supplies a verified live-session continuation contract. The task, assigned IDs, current findings, historical candidate digest, remaining allowance and observed diagnostics are reconstructed from durable state. The preceding implementation's untrusted final summary (up to 4,000 characters), up to 20 changed paths and recent feedback are context, not instructions. Superseded diagnostics are omitted from the request, not the audit trail. The authoritative checklist and complete replacement rules remain separate from this bounded history. A dispute requires concrete counterevidence.

Verification-repair executions, including limited calls, consume the same task/attempt allowance across pause and reopen. When a child repair or review hits a usage limit, the factory resumes checks on the workspace without dispatching the completed outer write again. It records a non-dispatched implementation envelope, clears old observations, runs applicable checks afresh and still requires independent review. An interrupted read-only correction cannot receive another reservation. A paused planner resumes its reserved decision. Stop cancels pending work. An interrupted outer edit with no returned handoff can require a new bounded request; arbitrary partially executed provider operations cannot be resumed transactionally. Provider failures, manual retries, final-command repairs and final panel recovery keep their own contracts. No live session replay or transport watchdog is provided.

A repeated exact failing case in the same check remains eligible for configured escalation even when its diagnostic changes. A new case or an interrupted call is not a second failed edit. Independently linked repeated review failures can stop retries or request clarification, not a new edit allowance. Automatic replanning also requires a corroborated conflict on a current blocker. See [review repair handoffs](task-review-repair-handoffs.md).

## When verification blocks an implementation (#288)

For explicit task execution requests, inspect **Task completion**, the run failure reason and the last implementation feedback. A missing result alone does not establish a test failure. The factory records the obligation and routing decision before another edit can start:

- **Candidate defect:** compiler or assertion diagnostics and an absent required method in a recognized fixture inventory can use the normal repair budget. A missing display row alone does not establish an absent method.
- **Factory evidence failure:** an unavailable reporting capability, missing or unreadable required report, contradiction between attributable passing rows and a missing-result verdict, or provable exclusion by every authorized scope stops immediately. The factory does not edit the application, widen filters, replan, review or commit to get around the failure. Filter analysis recognizes simple `FullyQualifiedName=` and `FullyQualifiedName~` expressions; it does not guess the meaning of compound filters or runsettings.
- **Unresolved gap:** reserve at most one exploratory edit within existing limits for each candidate, obligation and set of relevant observations. The fingerprint includes the candidate identity, request, producer and sorted result rows (including outcomes and duplicates), not report order, clocks, execution IDs or model. The same fingerprint anywhere in that task's persisted feedback stops both the repair and outer attempt loops. A changed candidate or materially different results are assessed afresh. A limited exploratory call consumes its reservation even across a restart.

**Recovery:** inspect the named obligation, command scope and reports, and correct the observation path before retrying. When a checkpoint is available, choose **Resume** rather than a clean retry to preserve the partial edits. An evidence checkpoint authorizes only fresh verification and independent review of the validated worktree, not a new edit or repair allowance. A changed checkpoint is refused. Repeating Resume without restoring proof cannot authorize a commit. Historical rows and operator notes never count as a pass.

## Reading an execution diagnostic (#289)

For a rejected task with explicit execution requests, **Attempts** and the task timeline show the persisted `executionDiagnostic`. The same text appears as untrusted history in `previous_attempts` for an authorized verification repair or later implementation attempt. A later check supersedes the earlier excerpt. Older feedback without this field keeps its original details. A factory-owned stop leaves the explanation for the operator; it does not dispatch an agent.

Example (candidate digest abbreviated):

```text
Rejected verification; candidate A37B…, attempt 1. Historical excerpt only.
Requested: fixture tests/Dispatch.cs project tests/Proof.csproj method Proof.Dispatch.Repair
Reason: incomplete report; selected method not observed.
Operator: inspect the required scope and reporting before resuming for fresh checks.
Check: verify (impact selection)
verify (impact selection): Proof.Dispatch.Retry / Retry(n: 4) — Passed
workflow (configured filter FullyQualifiedName=Proof.Workflow.Verify): no matching result observed.
```

The Retry row was observed. Repair was not observed, **not** an assertion failure. A passing row marked `not counted` belongs to another producer or does not match the requested exact case. Skips, ambiguous duplicates and untrusted reports do not establish a pass. A configured filter describes scope, not necessarily the cause of the gap. A failed command's report can explain a failure but never supplies review evidence.

The excerpt is limited to 3,200 characters. Before listing evidence rows it includes the first recognized build error or failed test from the command digest. Safe fragments include a repository-relative source location and compiler code, a short cause for supported compiler errors, or a recognized assertion, bounded numeric/Boolean/null expected and actual values and a source frame. Arbitrary messages and string values are not copied. Unsupported formats may have only a code or evidence summary. A recurring failure prompts a change of strategy without granting more attempts. The evidence section prioritizes the unmet request and closest outcomes, then fixture siblings and other requested results, and reports omitted entries. Names over 180 characters, unsafe or sensitive values and complex filter expressions are omitted. Only simple fully qualified name filters are shown, never raw command lines, TRX or DLL paths. The excerpt is for explanation only; the gate still evaluates the full current-pass evidence.

## Tracing a missing result (#313)

Start with the exact request, then compare the command, its private report, the candidate digest and the review evidence **for that pass**. Do not infer a failure from the absence of a row in a bounded excerpt. The review appendix prioritizes non-passes, then matching explicit cases, ahead of other passing rows. If a case is omitted, query `factory_test_results` by exact method and inspect the project, runtime display name and outcome across the returned pages. The task reviewer sees the current pass. Acceptance lookup prefers matching final verification rows; task history, even when project-attributed, is not proof on the final commit.

Offline trace against the merged #307/#309 behavior (baseline `7f95623`): `TaskEvidenceTraceTests` uses a temporary SQLite scheduler, compiled fixture metadata, scripted command reports and recording agents. The ordinary task in `TaskGoalGateTests` also exercises an inadequate assertion and a repair. No live adapter or model verdict is inferred from these fixtures.

| Boundary | Expected observation | Baseline result and first mismatch |
| --- | --- | --- |
| Declaration and selection | Require `tests/Store/Store.csproj`, `Example.Boundary.Save`, exact row `Example.Boundary.Save(value: 4)` in an unchanged fixture. | Request survived plan persistence. Impact selected the method directly in Store, not the identically named method in Archive or `SaveOther`. |
| Command and filter | Preserve configured `FullyQualifiedName=Example.Boundary.Save`; impact targets Store.dll with a method filter, not an argument filter. | Both scopes preserved. A configured exclusion is a scope gap, not permission to widen the filter. |
| Capture and identity | Join the TRX definition and result; distinguish `4` from `40` and the owning project. | Both passes recorded separately. Wrong producer, sibling alone, skip, failed assertion or duplicate display do not prove the request. Missing and malformed reports stopped, but had the same generic diagnostic. **Conflicting sibling Results, TestDefinitions or TestMethod elements were silently ignored after the first**; now the report is rejected. |
| Candidate and readiness | Only a fresh exact pass can reach review. | Ready on the verified candidate. After independent rejection and a changed repair, a fresh report with only `40` blocked a second review and commit. Prior `4` did not carry over. |
| Task review | Show the required pass when it fits; keep the full lookup. | **First loss of the fresh pass:** both appendices were empty because the fixture was unchanged and unreferenced. Exact lookup already returned the pass. Explicit cases now participate in excerpt priority without changing selection or proof. |
| Acceptance history | Keep different projects distinguishable for the same method and display. | **Historical impact lookup dropped the recorded project** from Passed and Skipped observations. It now retains the supplied project. More complete historical invocation detail can supply absent attribution but cannot replace a known project; recovered partial history stays marked incomplete. |

A zero exit with **no TRX** calls for checking the logger and private results directory. For **invalid or unreadable TRX**, inspect file access, report structure, test definitions and outcomes. Neither case warrants a code edit to manufacture a pass. Review can still reject inadequate assertions. The trace did not reproduce a readiness rejection of a fresh, exact, attributable pass or establish that any particular model would reject an omitted row. It does not settle adapter-specific producer spelling, a runner replaying old bytes into a fresh directory, or coverage of undiscovered tests.

## Offline regression gate

`dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~TaskGoalGateTests|FullyQualifiedName~TaskEvidenceTraceTests|FullyQualifiedName~SelectedTestTrxTests|FullyQualifiedName~TaskTestEvidenceFormatterTests|FullyQualifiedName~AcceptanceTestResultLookupTests|FullyQualifiedName~TaskCompletionGoalsTests|FullyQualifiedName~VerificationRoutingTests|FullyQualifiedName~VerificationDiagnosticTests"`

`dotnet test tests/CFactory.Host.Tests --filter "FullyQualifiedName~TaskCompletionViewTests|FullyQualifiedName~TaskReviewHandoffRestartTests"`

`dotnet test tests/CFactory.Dashboard.Tests --filter "FullyQualifiedName~Task_completion_reloads"`

For #287, `Fixture_inventory_combines_only_compatible_current_results` uses a temporary compiled fixture, scripted TRX reports and recording agents. Both mixed command orders returned `missing-required-result` before the fix. After the fix, `dotnet test tests/CFactory.Core.Tests --no-restore --filter FullyQualifiedName~TaskGoalGateTests` passed 29/29 and `dotnet test CFactory.slnx --no-restore --nologo -nodeReuse:false -p:UseSharedCompilation=false` passed 3,848/3,848 with no skips.

The scripted task pass exercises build failure → selected assertion failure → green but inadequate assertion → independent rejection → corrected assertion → fresh check and approval → commit. Other tests cover wrong-project and wrong-row evidence, skipped and absent cases, no-edit versus recorded denial, and a candidate edited after approval. No live model or production data is used.
