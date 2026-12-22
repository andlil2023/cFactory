# Offline run reliability cohort report

`scripts/run_reliability.py` uses Python 3.11+ and its standard library only. It does not need a running factory, provider credentials, SQLite CLI, or additional packages. It reads the current factory database schema without migrations. An older database lacking required tables fails visibly; it is not interpreted as empty history. No production scorecard, benchmark, dashboard, scheduling or provider behavior changes.

## Reproduce a cohort

1. Choose explicit run IDs and record the selection rationale, deployment dates, backend/model, verification/review configuration and attempt budgets. Compare similar cohorts; the report does not imply causation.
2. Create a consistent snapshot with SQLite backup (includes committed WAL content). Do **not** copy a live `factory.db` file with ordinary file-copy commands. The source opens in read-only mode; the destination must not exist, and its parent directory must exist.
3. Run the report on that snapshot. Keep the snapshot private: it contains prompts, repository details and agent output. Archive the snapshot, ID list, script/git revision, optional observation file and resulting JSON together.

From the repository root in PowerShell:

```powershell
New-Item -ItemType Directory -Force artifacts | Out-Null
# Substitute $env:CFACTORY_HOME/factory.db when using a custom state folder.
python scripts/run_reliability.py "$env:LOCALAPPDATA/cFactory/factory.db" --snapshot artifacts/cohort.db
python scripts/run_reliability.py artifacts/cohort.db --runs '[59,60,61]' > artifacts/reliability.json
# Optional explicitly matched external check evidence:
python scripts/run_reliability.py artifacts/cohort.db --runs '[59,60,61]' --observations artifacts/check-pairs.json > artifacts/reliability-with-checks.json
# Offline deterministic tests:
python -m unittest discover -s scripts/tests -p 'test_*.py'
```

The report is ordered by numeric run ID (deduplicated), with stable figure, execution, feedback, task and output ordering. There are no current-time fields or network lookups. The same snapshot, selected IDs, observation inputs and script produce identical JSON. `--runs '[]'` is valid and produces unavailable rates, not zero-percent success. Missing database paths fail instead of creating empty databases. A consistent read transaction also protects multi-table reads if a live database is supplied, but a retained snapshot is needed for reproducibility.

## Optional future initial-planning assessment

This is a lightweight manual assessment, not an output or score of the report. No private snapshot, live run, performance target or data collection is required for delivery. For a future comparison, preselect comparable runs and record the selection rationale, dates, issue scope and relevant settings (backend/model, verification and review configuration, attempt and replan budgets). Describe differences and avoid treating unlike cohorts as equivalent. Include unfinished selected runs in this assessment; the report's default eligibility excludes them.

For each selected run, record the available source or mark the observation unknown:

| Observation | Record |
| --- | --- |
| Initial and replacement scope | Initial first-task owned behavior and proof scope; replacement task scopes, or explicitly no replacement. Mark missing plans unknown. |
| First-task exhaustion | Whether the first task exhausted its configured attempt budget; distinguish no exhaustion from unavailable history. |
| Replanning reason | Whether replanning occurred and its recorded reason; a missing reason is unknown, not an inferred cause. |
| Attempts | Observed first-task and total attempt counts, with incomplete histories marked unknown. |
| Completion | Final state if known; identify running or otherwise unfinished runs as unfinished, not failures. |

For each cohort and each observation, report selected sample size, observed count and unknown count, plus the relevant categories or counts above. Keep unfinished counts visible separately from final completion outcomes. First-task exhaustion does not establish final failure, and retries or replanning cannot be attributed solely to planning: issue scope, implementation choices and repair strategy may also contribute. This assessment is descriptive and does not claim causation or guaranteed success.

## Populations, units and unknowns

`selection` lists every requested ID and its disposition. Default eligibility matches factory metrics: a repository run, not a benchmark, in Succeeded, Failed, Stopped or NeedsClarification, with `finished_at`. Missing IDs, no repository, benchmarks, unfinished states and absent finish timestamps are explicitly excluded. Unrequested runs never enter denominators (but durable proceed links to them can still prove human action).

`runs` is the underlying tally: exactly one final state per included ID. Replans and explicit retries do not create another outcome for that ID. Task identity is **run ID + task number**, never title, attempt, plan or execution ID. Replacement tasks remain separate.

Every row in `figures` has a unit, eligible population, observed denominator, unknown count, numerator and fractional value. `null` means unavailable. Unknowns are outside the observed denominator; zero observed denominator gives `null`, not 0%. Multiply fractional values by 100 for percentages.

- **Succeeded / failed:** denominator is decided included runs (Succeeded or Failed). Stopped and NeedsClarification are shown separately over all included runs, not called failures.
- **Completion without operator retry:** successful and no explicit retry, over decided runs with a known indicator. A retry intervention or successful `retry` execution with role `factory` proves retry, deduplicated regardless of count. Automatic repair/provider retries and failed retry requests are not operator retries. Final failures are known non-completions. A successful legacy run lacking `metrics_recorded` and positive retry evidence remains unknown; absence of an old retry marker is not proof of no retry.
- **Completion without intervention:** distinct from no-retry completion. Any intervention, successful factory retry, durable Accept or human SendBack decision, either end of a proceed link, or manual `run_unblocks` record proves intervention even if the separate intervention row has not yet been written. SendBack decisions linked to `automatic_final_review_repairs` are automatic, not human intervention. With no positive evidence, a successful run needs `metrics_recorded = 1` for the indicator to be known, following existing history coverage conventions.
- **Terminal causes:** denominator is all finally Failed included runs. Exactly one of review exhaustion, command failure, provider interruption, host restart or unknown is assigned. Unknown is an explicit cause bucket, **not** an excluded failed run. These numerators sum to the failed-run count. Successful/stopped runs have no terminal failure cause.
- **Task with repeated blocking findings:** denominator is logical tasks with an observed repeat indicator. A repeat is known positive even with other unmatchable findings. An observed task review history with no unmatchable observations and no repeat is known negative; no task reviews or unmatchable-only negative history is unknown. This describes stored reviews, not hypothetical missing reviews.
- **Full-suite-only / CI-only regression:** each denominator is runs with a valid comparable pair for that comparison. A matched baseline pass plus target failure is positive. Other valid passed/failed pairs are observed negatives. Missing or invalid pairs remain unknown even if the run succeeded or its PR completed.

`totals` contains **raw event counts**, not rates: stored feedback rows (with kind breakdown), failed executions (with incident breakdown), Pi retry-output events, and runs with retained retry-description restart evidence. Event totals have **no run denominator**. Missing historic output/feedback cannot be recovered or inferred as zero incidents. A single failure can leave feedback, a failed execution and output; these are different observations and **must not be added as independent failures**. A recovered interruption remains observable without becoming another run or a final failure.

## Evidence and conservative attribution

- Feedback is counted independently from terminal attribution. Rejection causes require exact producer-format exhaustion/final-rejection text, matching attempt and summary, and the same numbered task's reconstructed label. Single-task runs can retain the exact StepRunner reason. Legacy unnumbered task labels must be unambiguous. Text embedded in replanner diagnostics or a different task's title does not suffice.
- Unsolvable replans require the latest persisted replan, its successful terminal execution identifying the same failed task, the last matching feedback, and the exact terminal action and reason. Truncation follows the producer's 500 **UTF-16 code unit** limit, including supplementary Unicode. Identical titles across replans cannot override numbered evidence. Unsupported histories remain unknown rather than being guessed from attempt count or a review rejection alone.
- A command that cannot launch needs its wrapped verification error and matching factory command-start marker. Command exit-code/timeout feedback or matching result output corroborates verification rejections. A command named `ECONNRESET` is not a provider interruption.
- A terminal transport interruption requires the matching last failed execution and its exact run failure reason (direct or StepRunner wrapper), plus a recognizable transport diagnostic. Pi's generic execution error alone is insufficient: the matching execution must contain the terminal `OpenAI request failed: ...` interruption diagnostic. Retry-only output is separate, not terminal evidence. Arbitrary substrings in unrelated diagnostics do not establish provider failure.
- The scheduler's exact persisted `factory restarted` failure reason establishes terminal host restart. Restart-marked failed executions remain incident observations after recovery. A successful factory retry plus the producer's retained replacement-task restart description exposes a restart between executions. That run-level retained-evidence count is separate from restart execution counts; do not sum them.
- Pi request-retry output is counted separately, including the producer forms with and without a diagnostic suffix. Neither form establishes a second run, command rejection, or terminal failure.

## Repeated blockers

`runs[].task_blockers` tallies observed blocker findings and historical repeats per task. Only task-linked, non-panel reviews participate. Effective `must` findings match earlier `must` findings in that task by exact file plus case-insensitive rule, or (when neither has a rule) exact file plus case-insensitive criterion, matching `ReviewFindingHistory`. Advisory findings, final/panel findings and the same finding on another task are excluded. Duplicates within one review are not historical repeats. Missing identity fields or malformed review payloads are unmatchable observations, not proof of no repeat. A malformed review counts as one unmatchable document; its number of missing findings is unknowable. Persisted run-wide `history` annotations are not used to infer task identity.

## Linked recurrence and evidenced unchanged repairs

The additive `convergence` summary separates three units: **finding observations**, **excluded review rows**, and **outer repair executions**. It does not replace the historical-repeat metric above or establish individual resolution.

- `linked_recurring_findings` counts unique, exact unresolved recheck edges to the immediately preceding ordinary review on the same numbered task. Six blockers followed by three five-blocker linked reviews yield 15 recurring observations, not 15 distinct defects. Equal prose, file, criterion or blocker counts are not links. Missing/unreadable/ambiguous verdicts remain barriers; unknown finding counts are reported as excluded review rows, not invented zero-finding histories. Approval contributes no current recurring blockers and does not prove that earlier blockers were resolved.
- `unchanged_candidate_attempts` counts the narrower evidenced subset of outer repair executions with a unique, adjacent predecessor, the same validated source review, equal complete open-obligation sets and identical supported candidate snapshots. Both failed passes must be completed, non-interrupted and unambiguously bound to their terminal feedback. Correction reservations are not edits or intervening rejections; other intervening failures and reused attempt numbers prevent a known comparison.
- Completeness matters: the persisted open-ID arrays must cover the entire source checklist. A mixed blocked/unfinished handoff may retain only its blocked subset in structured storage; clipped details or implementer claims cannot recover the missing open set. Such observations remain unknown. A pure unfinished pair can be comparable when its full validated IDs and snapshots are available.
- `changed_candidate_attempts` establishes a candidate-state difference only, **not semantic progress or resolution**. Candidate identity covers the workspace's tracked Git candidate, not ignored files, runtime conditions or external inputs. Review-stall labels or an unchanged-comparison label alone are insufficient evidence.

Review evidence is validated against the matching successful child execution's interval, inclusive of its start and finish. The verdict is stored while that execution is running; requiring it to be created after execution completion would incorrectly exclude normal production reviews. Out-of-interval or incomplete execution evidence remains unavailable.

Each unknown/exclusion reason retains its population and safe contributor IDs. Core and private offline projections retain complete safe references. HTTP exposes at most 100 recurrence cases and 100 repair cases with explicit truncation flags; compact linked reports carry full-population counts/reason dictionaries and no contributor arrays. Neither wire sample is a denominator. New dashboard navigation remains separate work. Candidate snapshots, diffs, claims, finding text and raw feedback are never exported by these added projections.

## Observed panel consolidation

The additive `panel_consolidation` summary measures **recorded grouping of source finding observations within one run and panel round**, not resolved defects, distinct semantic bugs or saved executions. Source identity is the review row plus its zero-based stored finding index. Only readable, consistent panel verdicts created within a matching completed review execution's interval supply Must observations; unavailable/ambiguous documents are excluded review rows with unknowable finding counts.

Authoritative `panel_repair_assignments.findings` supplies recorded membership. Task descriptions and criterion-context references do not. Exact copies of a valid assignment (including replacement tasks) contribute one distinct assigned group, with repeated rows reported separately. A group's task reference is its lowest historical task number, not a claim about latest ownership; the context-only counter denotes rows without finding members, not validation of the uninspected context payload. Nonidentical sets sharing a source are ambiguous, not unioned. Invalid assignments cannot establish ownership from a valid-looking subset. Missing legacy assignment evidence is explicitly unavailable rather than an observed empty table.

A shared task is not evidence that its findings are equivalent. Within a valid assignment, the report reuses the producer's strict structured case key: one usable decision-rule line and matching complete Case, Expected, Proof target and Proof boundary sets. Matching keys consolidate only when at least two reviewer identities participate. Different supported keys batched for one test remain separate groups; loose/partial evidence stays unknown. This is a conservative observed-grouping indicator, not a new semantic classification or allocation decision.

- **Source reduction:** supported source-finding observations minus supported groups; unit is source observations reduced by recorded grouping.
- **Consolidation rate:** source reduction divided by supported source observations. The denominator is only the mapped, structured-evidence subset; zero supported observations yields an unavailable rate, not zero percent. Show mapped and unknown counts alongside it.
- **Coverage:** source observations, mapped and supported observations, consolidated groups/members, excluded review documents, assignment rows/copies/context-only/invalid rows, and unavailable-evidence runs have separate units. Unknown mapping and unknown grouping are overlapping coverage populations, not additive failure totals.

Core and the private offline report retain complete safe contributor references. HTTP exposes at most 100 finding cases and 100 assignment issues with full-population totals and explicit truncation; the compact link carries aggregates/reason breakdowns only. Samples are never denominators. Reviewer prose, raw references, case keys, paths, descriptions and assignment context are not exported by these new projections. Broader case navigation and task-review escape attribution remain separate deliveries.

## Verification time

`verification` reports **observed minutes**, not elapsed execution or coding time. Intervals pair timestamped factory `system` command starts and results by execution ID and command name, in output sequence. Failed checks, timeouts, later attempts and repair passes all participate. Producer output-truncation notices are not starts. Saved `verify_results`, implementation duration and overlapping review duration are not added again.

The total includes valid measured intervals from incomplete runs but reports complete-run coverage, incomplete starts and unpaired/invalid results separately. Missing output is unknown, not zero minutes. An interrupted start has no estimated tail. Out-of-order/invalid timestamps cannot produce negative minutes. `runs[].verification.intervals` retains start/end sequence numbers for audit. With no measured intervals the total is `null`. Complete coverage means the **observed** command stream is paired, not that unrecorded commands can be ruled out.

## Finally failed run cost

`failed_run_verification` uses the same interval accounting and coverage fields as `verification`, restricted to finally Failed runs. It exposes wasted verification minutes even when provider USD charges are unavailable. Recovered successes and stopped runs remain in the all-run timing tally but not this failed-run subtotal; interrupted command tails remain unknown, not estimated.

`failed_run_cost` uses USD charges on non-`factory` executions, matching scorecard conventions. It includes all attempts for finally Failed run IDs, not the spend of recovered successes, stopped runs or benchmark exclusions. `known_usd` sums recorded charges (including partial histories); `complete_run_usd` includes only runs with at least one non-factory execution and every charge known. Coverage shows complete runs and unknown/incomplete runs. Known zero is 0; a missing charge is never converted to zero. With no known charge, the total is `null`. Per-run `cost` gives priced and unknown execution counts. These totals have unit USD, not run-rate numerators.

## Optional regression observations

There is no general CI-results table, and command names do not universally distinguish narrow/full scopes. The report never fetches CI, guesses scope from names, treats a final accepted verify snapshot as all earlier checks, or infers pass from PR state. Supply an optional UTF-8 JSON array with **at most one pair per run and comparison**; duplicate keys are an error rather than cherry-picked or double-counted. Both revisions must exactly match the run's stored `commit_sha`. Unknown final revisions remain unknown. Evidence for earlier changes is intentionally outside this final-change comparison.

Example `check-pairs.json` (replace the SHA and evidence references with actual saved evidence):

```json
[
  {
    "run_id": 61,
    "kind": "full-suite",
    "comparable": true,
    "baseline_scope": "narrow",
    "target_scope": "full",
    "baseline_revision": "<exact-run-commit-sha>",
    "target_revision": "<exact-run-commit-sha>",
    "baseline_result": "passed",
    "target_result": "failed",
    "baseline_evidence": "saved/narrow-log.txt",
    "target_evidence": "saved/full-suite-log.txt"
  },
  {
    "run_id": 61,
    "kind": "ci",
    "comparable": true,
    "baseline_scope": "local",
    "target_scope": "ci",
    "baseline_revision": "<exact-run-commit-sha>",
    "target_revision": "<exact-run-commit-sha>",
    "baseline_result": "passed",
    "target_result": "failed",
    "baseline_evidence": "saved/local-log.txt",
    "target_evidence": "https://hosting.example/check/123"
  }
]
```

Results must be `passed` or `failed`. Scopes must be the exact pairs above. Set `comparable` to true only after checking test selection, configuration and environment; scope/revision agreement alone does not establish comparability. Evidence references must be nonempty strings. They are provenance supplied by the operator, not files fetched or verified by the report. Keep referenced logs with the cohort. Input pairs and invalidity reasons are retained under each run's comparisons for audit. With no observation file, both regression denominators are zero and all included runs are unknown, **not passes**.
