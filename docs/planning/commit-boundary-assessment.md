# Commit-boundary assessment (offline)

## Inputs and worked comparisons

Use `commit-boundary-cases.json` as the fixed synthetic work items and exact proposed task arrays. The format-validator example has two observable commits: first expose validation for valid and invalid v2 documents, and review importer call sites/configuration against the prior revision to establish that existing consumers remain unwired and the legacy path unchanged; then enable the importer, with evidence from the importer path. Combining both is an overloaded first task: the validator result is useful and independently reviewable before activation, while importer compatibility requires its own observation. Conversely, splitting the writer from its sole reader is unsafe: the supported format cannot be round-tripped at either intermediate commit. Keep writer, reader, compatibility handling, and round-trip tests together. The small label/accessibility change satisfies two criteria but is one atomic behavior; with budget one it remains one task. Splitting it adds no independent result and exceeds the available budget.

For each boundary, compare the candidate plan with the work item, identify what can be observed at that commit, what remains for a later task, and which configured check or review observation would establish it. A named test/check is planned evidence, not an outcome; the factory must run it and reviewers must inspect the observed result. Do not claim criteria are met merely because a prerequisite exists. These examples permit other defensible boundaries when their commit-local result and safety argument are explicit.

## Repeatable assessment

1. Start from a fresh checkout; read the work item and task arrays in `commit-boundary-cases.json`.
2. For every proposed boundary, write down the earlier commit's useful result, its observation, the later responsibility, and any behavior/fallback/safety obligation that cannot be deferred.
3. Compare against all three worked cases. Flag both overloaded tasks (distinct independently observable results combined) and unnecessary splits (broken intermediate behavior, unused scaffolding, or no independent observation). Record justified differences and the concrete observation that makes them safe or unsafe.
4. Check budget and required nonmanual criterion ownership. Run the existing validator test against these same arrays for structural acceptance; read the task descriptions separately for semantic safety and truthful evidence.

The fixture establishes that the published arrays parse under their declared limits and cover the required IDs with the stated owners. The recording dispatch test establishes that the active rule is delivered to planning request boundaries. Neither establishes that a model follows the rule, that a proposed check passed merely because it is named, or that repair cycles or production outcomes improve. Those remain unknown; this offline assessment is not a production success-rate estimate and needs no live model, database, historical run, or machine-specific configuration.
