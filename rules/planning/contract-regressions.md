---
kind: coding
severity: should
roles: [investigate, replan]
---
When a task changes a shared behavior or contract (such as a verdict, retry policy, default, payload, or stored format), trace the callers and existing test fixtures that depend on the old behavior, including integration tests in other projects. Put the contract change and corresponding fixture updates in the same task. Update simulated inputs to satisfy the new contract without weakening what the test asserts; keep coverage for old inputs that the new contract intentionally rejects or treats differently.

Name the affected suites and the configured check that will run them before the task is accepted. With narrowed test selection, list required unchanged fixtures in the owning task's `evidence.fixtureFiles` when supported; do not assume transitive callers or data-driven fixtures will be selected. If the task gate cannot run necessary regressions, record that gap explicitly rather than treating a build, unrelated tests, or the later final suite as proof of this task.
