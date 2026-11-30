# Review: report everything on the first review, and limit new blocking findings on later attempts

Date: 2026-11-30
Status: draft
Source: comparison with pi-factory's reviewers (`agents/reviewer.md`, `agents/security-reviewer.md` in
`C:\Users\AndersLillrank\source\repos\Anders\pi-factory`), and runs 38 and 44, where each attempt of one task was
rejected for a new, small finding that the previous review could have reported.

## 1. Intent and why

Every rejected attempt costs a full implement attempt from `maxAttempts`. Today the review prompts say only:
"When a previous_reviews block is present ... Check that they were dealt with, and review the whole change again all
the same" (`src/CFactory.Core/Review/ReviewPrompt.cs`). So a reviewer may find a new minor issue on every attempt,
and a task that is in fact done fails after three attempts.

This change adds pi-factory's repair-round rules to the review prompts. It changes prompt text and the
classification of findings. It does not change who decides: the factory still decides from the findings.

## 2. Rules to add

To the per-task review prompt (`ReviewPrompt`) and the review panel prompt (`ReviewerPrompt` / `FinalReviewPrompt`):

1. **First review: report everything.** On the first review of a task (or of a panel round), report every blocking
   problem you can find. Each rejection costs the implementer a full attempt from a small budget.
2. **Later reviews: verify the earlier findings first.** When a previous_reviews block is present, check each earlier
   `must` finding against the current code, and say in the summary, for each one, whether it is resolved.
3. **Later reviews: a new `must` needs a reason.** A new `must` finding on a later attempt is allowed only for
   (a) a regression introduced since the previous review, or (b) a concrete defect with evidence: a broken acceptance
   criterion, a security problem, data loss or a crash. Report anything else you notice late as `should`.
   Never downgrade such a defect because you noticed it late.
4. **Do not contradict an earlier review** without showing that the earlier finding was wrong.
5. **Block only on what was asked.** A `must` finding traces to an acceptance criterion, a rule the reviewer was
   given, a recorded assumption of the specification, or a concrete defect with evidence. Hardening against threats or
   loads that the PBI does not state is `should`.

## 3. Factory-side check

The prompt cannot enforce rule 3, so the factory records it. Each finding of a later review gets a flag
`new` (no earlier finding of the run has the same file and a similar problem) or `repeat`. A finding is `new` when no
earlier `must` finding has the same file and the same rule id (or, with no rule id, the same criterion id).
The flag is stored with the finding (the findings are JSON text, so no schema change) and shown in the Reviews block
and the review panel block. The outcome rules do not change.

## 4. Acceptance criteria

1. The per-task review prompt and the panel reviewer prompt contain the rules of section 2. Unit tests on both prompts.
2. On a first review (no previous_reviews block) the prompt contains rule 1; with a previous_reviews block it also
   contains rules 2 to 4. Unit tests.
3. Findings of a later review are flagged `new` or `repeat` following section 3, and the flag is stored and shown.
   Unit tests on the classification and a dashboard test.
4. The factory's decision rules (a `must` finding rejects; a rule finding takes the rule's severity) are unchanged.
   The existing tests for them still pass unchanged.
5. The README's Review section lists the rules.
