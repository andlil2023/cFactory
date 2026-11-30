# Change impact: existing tests that break, and existing functions that change

Date: 2026-11-30
Status: draft
Builds on: run metrics (scorecard and factory metrics, `src/CFactory.Core/Metrics`), the verify feedback digest
(`VerifyOutputDigest`, which already finds failing .NET tests in verify output), and the stored base commit, tasks and
attempts of a run.

## 1. Intent and why

Two signals tell whether a change fits the code it lands in:

1. **Existing tests that break.** A test that passed before the run and fails during it means the change broke
   behaviour that someone relied on. A test that is not part of the change should not break at all. When it does, the
   change reached further than it should, often because of tight coupling.
2. **Existing functions that change.** A change that adds new code is cheap and safe. A change that has to modify many
   existing methods, or the same methods again and again across runs, points to code that does not follow the
   open/closed principle or has unclear responsibilities. Such methods are candidates for refactoring.

This change measures both per run, shows them in the scorecard and the factory metrics, and flags hotspots.
It measures and flags only. It does not reject attempts or runs.

## 2. Existing tests

Definitions, for a repository run:

- An **existing test** is a test method that exists at the run's base commit (the commit the branch was cut from).
- A **broken existing test** is an existing test that failed in at least one factory verify run of the run (any task,
  any attempt). Failing tests are read from the verify output with the parser of `VerifyOutputDigest` (fully qualified
  name of each failed test). A failing test whose method does not exist at the base commit is a new test, not counted.
- A broken existing test is **in scope** when its test file is changed by the final result of the run, or its file or
  class is named in the specification's expected areas. Otherwise it is **out of scope**: it broke although the change
  was not about it. Out of scope breaks are the main signal.
- A **modified existing test** is an existing test method whose body the final result changed; a **deleted existing
  test** is one the final result removed. Changing an existing test after it broke is the strongest signal that the
  implementer adjusted the test to the code instead of the other way round: record it as **changed after break**.

To decide whether a method exists at the base commit, read the file at the base commit (`git show <base>:<path>`) and
parse it (section 4). Find the file from the fully qualified name: namespace and class, then the files at the base
commit that declare that class.

## 3. Existing functions

From the diff between the run's base commit and its final commit, for each changed source file:

- parse the file at the base commit and at the final commit (section 4), and list its members: methods,
  constructors, properties with bodies, operators and local functions are part of their containing method;
- per member that exists in both: **modified** when its body or signature differs (ignoring whitespace and comments),
  **signature changed** when its parameters, return type or accessibility differ;
- members only at the base commit are **deleted**; members only at the final commit are **added**;
- for each modified member, the number of changed lines inside it.

Per run: existing members modified, signature changed, deleted, and members added. The ratio
"modified existing / (modified existing + added)" shows how much of the change had to edit old code.

**Hotspots** across runs: in the factory metrics, the members and the files that the most runs modified, over the
selected date range, with the run ids. A member modified by 3 or more runs in the range is flagged
"refactoring candidate".

Test methods count for section 2, not for section 3.

## 4. Parsing

- C# (`.cs`) files are parsed with Roslyn (`Microsoft.CodeAnalysis.CSharp`), in a project of its own or in
  `CFactory.Core` (the investigator decides). Only syntax is needed, no compilation.
- Other file types are not parsed: their changes count as "lines changed in existing files, not analysed", so the
  scorecard is honest about what it does not know.
- A test method is a method with an attribute named `Fact`, `Theory`, `Test`, `TestCase`, `TestMethod` or `DataTestMethod`.

## 5. Where it shows

- **Scorecard** (run page and API): broken existing tests (in scope / out of scope, with names), modified, deleted and
  changed-after-break existing tests, existing members modified / signature changed / deleted, members added, the
  ratio, and the members modified (name and file).
- **Factory metrics** (`cfactory metrics`, API, Metrics page): per week and in total, runs with any out-of-scope break,
  out-of-scope breaks per run, modified existing tests per run, existing members modified per run, the ratio, and the
  hotspot tables.
- **Review**: the per-task review prompt and the panel prompt get a block listing the existing tests that the change
  modified or deleted, and the reviewer is asked to judge, for each, whether the PBI requires it. A test changed
  without a reason in the PBI is a `must` finding.

## 6. Storage

One schema upgrade with the next free `user_version` (V16 at the time of writing; check `Schema.cs`):

- `run_test_breaks (run_id, task NULL, attempt NULL, test_name, file NULL, in_scope INTEGER NULL)`: one row per broken
  existing test per attempt;
- `run_member_changes (run_id, file, member, kind, is_test INTEGER, public INTEGER NULL, lines_changed INTEGER NULL)`:
  `kind` is `modified`, `signature`, `deleted` or `added`, computed when the run ends (Succeeded, Failed, Stopped or
  Review failed).

Older runs have no rows and show as unknown, not as zero.

## 7. Non-goals

- No rejection of attempts or runs because of these numbers.
- No parsing of languages other than C# in this change.
- No mutation testing and no coverage measurement.

## 8. Acceptance criteria

1. A verify run with a failing test that exists at the base commit stores a broken existing test; a failing test that
   is new in the run stores nothing. Unit tests with a fake git and sample `dotnet test` output.
2. In scope and out of scope follow section 2. Unit tests.
3. A test method changed by the final result is a modified existing test; one that broke in an earlier attempt and was
   then changed is changed after break; a removed one is deleted. Unit tests.
4. Member changes follow section 3 for sample base and final C# files: modified, signature changed, deleted, added,
   whitespace-only and comment-only changes ignored, local functions counted in their method. Unit tests.
5. Non-C# changes are counted as "not analysed" and never as zero changes. Unit test.
6. The scorecard, the factory metrics and the API show the figures of section 5; older runs show unknown.
7. The hotspot table lists the members modified by the most runs in the range, and flags members modified by 3 or more
   runs as refactoring candidates. Unit test with hand-built data.
8. The review prompts list existing tests that the change modified or deleted, with the instruction of section 5.
   Prompt tests.
9. The schema upgrade runs on a database of the previous version without losing data. Upgrade test.
10. The README has a "Change impact" section with the definitions.
