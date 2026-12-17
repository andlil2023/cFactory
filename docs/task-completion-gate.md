# Task completion gate (#275–#277)

An implementation handoff asks for evaluation. It does not declare a task complete. The existing task loop still owns the edit, verification-repair, review, recovery, and commit sequence. The final verification suite and final review panel remain separate gates.

## Where goals come from

`task_completion_goals` is a projection, not a stored plan or a second agent response schema. The factory reconstructs it on dispatch (including after reopening) from these records:

| Source | What it contributes |
| --- | --- |
| Current persisted task and specification | Assigned criterion IDs, behavior, test/review/manual strategy, applicable gaps and accepted assumptions. Verification-plan ownership and existing evidence are investigation context, not observed outcomes. |
| Task evidence | A planned condition and expected observation, plus any owned fixture or explicit case requests. The example does not extend the criterion. |
| Review and replan records | Persisted assigned blockers and the current authoritative rejection, with source IDs. Earlier rejected attempts are history, not additional obligations. |
| Panel repair assignment | Original panel finding references are obligations; criterion references are context only. Source review records must resolve before dispatch. |
| Operator interventions | Applicable decisions, oldest first; the latest applicable decision controls interpretation and waives nothing it does not state. |

Initial implementation, review repair and verification repair receive these goals. Review repair still uses the strict disposition contract; a disposition is a claim for independent judgment. Repair requests include the current check diagnostic or finding and distinguish those observations from prior agent claims. Existing adequate tests count. For a legacy task without a specification, the PBI, task and any persisted evidence or review obligations still apply; the factory does not invent criterion definitions or test identities. A manual observation is not converted into a test execution requirement.

## What the factory checks

1. Validate the existing handoff and no-change gates. A malformed disposition, an evidenced edit denial, a parked dependency, and a valid no-change proposal keep their existing routes. A clean handoff with an explicit execution goal still unproved can use remaining implementation attempts; agent prose cannot turn it into an external blocker or a success.
2. Run configured checks once for the pass, in the existing order. A failed build, failed test, timeout, or unavailable mandatory evidence cannot reach approval review. Recognized failures within the current attempt can use its existing verification-repair allowance. A missing tool or unreadable result is not a request to edit application code.
3. For impact selection, use actual selected TRX outcomes. Required fixtures select tests in their owning project. Explicit cases force their method into selection and are matched to the project, fully qualified method, and optional **exact** runtime row name. An empty impact selection is valid only when execution obligations are not missing. An explicitly filtered or runsettings-scoped configured command stays scoped; impact selection must not override its filter to make a named result pass.
4. Without impact selection, a compatible `dotnet test` command can write a private TRX report for explicit case and fixture requests, preserving its configured project, arguments and filter. A build or arbitrary zero exit is not proof of those rows. Unsupported reporting is a missing capability, not a pass. Repositories without such requirements keep their configured contracts; no configured check means no observed compilation or execution.
5. Bind the check pass to its task, check scope, and candidate. The Git provider uses the workspace checkpoint (registered worktree, branch/HEAD, proposed tree and working bytes). Require the same candidate through approval review and check again before commit. Evidence and the in-memory authorization are discarded between passes and never restored as fresh on reopening. Factory observations remain in execution output for diagnosis; quick checks cannot supply authoritative readiness.
6. Green checks allow independent judgment. Review reads the candidate and can reject a green test that lacks a discriminating assertion. The next edit request retains the other assigned goals and names the missing observation. Approval and commit require a fresh pass; exhaustion or unsafe continuation does not authorize either one.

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

## Offline regression gate

`dotnet test tests/CFactory.Core.Tests --filter "FullyQualifiedName~TaskGoalGateTests|FullyQualifiedName~TaskCompletionGoalsTests"`

The scripted task pass exercises build failure → selected assertion failure → green but inadequate assertion → independent rejection → corrected assertion → fresh check and approval → commit. Other tests cover wrong-project and wrong-row evidence, skipped and absent cases, no-edit versus recorded denial, and a candidate edited after approval. No live model or production data is used.
