# Named review outcomes in bounded verification evidence

When ordinary task review asks about a specific existing test outcome, the next
review request prioritizes matching actual runtime methods before generic fixture
hints. Matching uses the previous finding's problem/fix text and only method
identities present in the current authoritative invocation. Both fully qualified
names and complete short method identifiers are recognized; partial identifier
matches are not. All observed theory rows for a named method share its priority.

This matters for partial fixtures such as `RunSchedulerReplanTests.cs`, whose runtime
class is `RunSchedulerTests`. A broad class hint can otherwise fill the 48,000-character
appendix with unrelated cases before the requested method appears.

On the first ordinary task review, declaration hints also come from every changed
`.cs` file and every file listed in the task's `Evidence.FixtureFiles`, including
unchanged files. The factory uses the same guarded file access and error-checked
Roslyn parsing as fixture identification. Missing, unsafe, oversized or syntactically
invalid files contribute no hints. A method declared directly in a top-level class
`C` as `M` promotes observed rows whose runtime method ends with `.C.M`, including
all observed theory cases. This is a presentation hint, not semantic test discovery.

The priority order across commands is:

1. Nonpassing rows.
2. Rows named by a previous finding or matching declared methods from those files.
3. Rows matching existing class or filename hints.
4. All other eligible rows.

Declaration hints do not change selection, class filters, fallback decisions or the
tests executed. They do not read unrelated files or prove criterion coverage. The
request-level regression tests cover changed and requested-only partial fixtures,
combined failure priority/budget/accounting, and unchanged excerpts for five invalid
or nonmatching inputs, using synthetic evidence and recording review services.

Nonpassing outcomes remain first. Existing serialization limits, unknown/omitted
outcome accounting, durable complete results, selection rules, approval policy and
verification scope are unchanged. A reference does not fabricate a result or turn
an unobserved test into a pass. Evidence excerpts can still be incomplete; a named
method with more rows than the budget is not guaranteed to fit in its entirety.

The regression fixtures inspect the actual `ReviewCheck` request, including a prior
finding, a differently named partial file and 3,000 competing passing rows. They
cover short/qualified method references, both theory rows, omission accounting,
nonpass priority and nonexistent references.

Independent validation on 2026-12-09:

- Fix branch: full `dotnet test CFactory.slnx`, **2,930 passed**, zero failed/skipped.
- Retained run-103 candidate, before recovery reset: full solution, **2,968 passed**,
  zero failed/skipped. This validates existing code, not completion of pending tasks.
- Run 103's durable records from both reviewed attempts also show the disputed
  `Review_exhaustion_uses_post_verification_paths_for_replan` method as Passed.

Raw logs/TRX and retained-task backup stay outside source control. No historical run
state is rewritten and no missing-evidence blocker is automatically dismissed.

## Offline comparison: does the assertion observe the claimed behavior?

`ObservableProofFeedbackTests.Observable_proof_examples_reach_both_reviewers_and_weak_findings_reach_repair`
provides a reproducible, offline comparison using recording agents and synthetic
candidate diffs. For each pair, hold the criterion, method identity, and `fixture-tests`
passing result fixed; only change the assertion in the candidate:

| Example | Weak evidence | Positive control | Observation needed |
| --- | --- | --- | --- |
| Callback then operation | Both callbacks throw `InvalidOperationException`; `Assert.Throws` can pass on the callback before the operation runs. | The callback completes, the operation records that it was reached and throws the expected exception; assertions check reachability and exception identity. | Show that the callback completed and the later operation itself was reached and caused the observed failure. |
| Publishing a payload | `Assert.Equal("expected", BuildPayload())` checks only a helper return value. | Call `Publish` with a recording sink and assert the delivered operation and payload. | Observe the publish operation and its value at the production sink boundary. |

The fixture inspects each dispatched task-review and acceptance request before
returning its scripted verdict, including the criterion, candidate assertion, and
available passing command/result row. For each weak case it follows the concrete
missing observation and proposed proof through a grounded finding and repair
feedback; controls use the sufficient assertion and scripted approval. To repeat the
comparison, run the focused `ObservableProofFeedbackTests` cases offline, or inspect
the recording-agent assertions and captured `AgentRequest` values in that fixture.
Keep the command status and criterion constant when comparing captured requests.

These deterministic scripts establish what evidence was delivered and how the
existing finding/feedback paths handled a response. The scripted verdict is not a
measurement of model judgment, and passing command evidence is not proof of the
criterion. The comparison cannot establish that a live reviewer will identify the
gap more accurately; that requires a separately designed evaluation of reviewer
quality, outside this offline regression.
