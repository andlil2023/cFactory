# Commit-boundary assessment (offline)

## Inputs and worked comparisons

Use `commit-boundary-cases.json` as the fixed synthetic work items and exact proposed task arrays. The format-validator example has two observable commits: first expose validation for valid and invalid v2 documents, and review importer call sites/configuration against the prior revision to establish that existing consumers remain unwired and the legacy path unchanged; then enable the importer, with evidence from the importer path. Combining both is an overloaded first task: the validator result is useful and independently reviewable before activation, while importer compatibility requires its own observation. For the writer/sole-reader case, distinguish the two orders: switching the writer first is unsafe because the existing v1-only reader cannot read its v2 output. Adding v2 reading first while retaining v1 support is compatible with the unchanged v1 writer and preserves the existing round trip, but does not establish v2 output. It is a safe intermediate state, not the completed feature; the fixture's one-task budget and requirement to prove the new writer/reader round trip justify keeping both changes and their tests together. The final task checks the emitted version marker, value-preserving v2 round trip, and saved-v1 readability. The small label/accessibility change satisfies two criteria but is one atomic behavior; with budget one it remains one task. Splitting it adds no independent result and exceeds the available budget.

For each boundary, compare the candidate plan with the work item, identify what can be observed at that commit, what remains for a later task, and which configured check or review observation would establish it. A named test/check is planned evidence, not an outcome; the factory must run it and reviewers must inspect the observed result. Do not claim criteria are met merely because a prerequisite exists. These examples permit other defensible boundaries when their commit-local result and safety argument are explicit.

## Score the proposed handoffs, not the wording

From the implementer's side, ask three questions: (1) Does the first task have a concrete observation on the code it starts from, without borrowing later work? (2) Does every commit leave the existing consumer safe? (3) Is there a bounded owner for activation and proof on the real consumer path within the budget? Score each yes/no separately; an unsafe intermediate commit is disqualifying regardless of total. Apply these to the same work item before choosing between candidate plans.

| Candidate plan | First observation | Safe commits | Bounded owner of final proof | Assessment |
| --- | --- | --- | --- | --- |
| Importer: build restart fixture, persistence change, activation and tests all in one task | Yes, but only at the end | Yes | No: independently checkable fixture construction is bundled with activation | Coverage alone misses an avoidably large first handoff. |
| Importer: commit an unused database helper, then do everything else | No: compiling the helper cannot show that the importer uses the reopened database | Yes | Yes | A smaller diff is not a useful prerequisite. |
| Importer: run distinct A/B imports across restart on unchanged production code; then implement and check redelivery | Yes: persisted A and B distinguish reopen from starting with a fresh empty store | Yes | Yes: the second task owns AC1 and must observe original A, no duplicate, and B | Preferred two-task plan in the JSON. The first task deliberately owns no completed AC; its description names its check and expected result. |
| Paired format change: ship v2 writer before reader | Yes: v2 marker emitted | **No**: the sole reader cannot consume it | No: two commits exceed this item's budget | Reject even if a writer unit test passes. |
| Paired format change: change writer and reader together with compatibility tests | Yes: v2 marker, preserved values and v1 readability at that commit | Yes | Yes: the same task proves the pair | Keep atomic. The importer example is not a rule to split every integration task. |

For a replacement plan, rerun the comparison on the **replacement baseline**. For example, if the failed importer attempt added an uncommitted restart helper and its edits are discarded, the fixture task must build and exercise that helper (or an equivalent); the activation task cannot assume it survived. If a usable fixture is already committed and verified, there is no reason to create a fixture task just to match the example.

## Repeatable assessment

1. Start from a fresh checkout; read the work item and task arrays in `commit-boundary-cases.json`.
2. For every proposed boundary, write down the earlier commit's useful result, its observation, the later responsibility, and any behavior/fallback/safety obligation that cannot be deferred.
3. Compare against all four worked cases. Flag both overloaded tasks (distinct independently observable results combined) and unnecessary splits (broken intermediate behavior, unused scaffolding, or no independent observation). Record justified differences and the concrete observation that makes them safe or unsafe.
4. Check budget and required nonmanual criterion ownership. Run the existing validator test against these same arrays for structural acceptance; read the task descriptions separately for semantic safety and truthful evidence.

The fixture establishes that the published arrays parse under their declared limits and cover the required IDs with the stated owners. The recording dispatch test establishes that the active rule is delivered to planning request boundaries. Neither establishes that a model follows the rule, that a proposed check passed merely because it is named, or that repair cycles or production outcomes improve. Those remain unknown; this offline assessment is not a production success-rate estimate and needs no live model, database, historical run, or machine-specific configuration.
