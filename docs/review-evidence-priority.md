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
