# Review panel: a built-in security reviewer

Date: 2026-11-30
Status: draft
Source: pi-factory's `agents/security-reviewer.md` (in `C:\Users\AndersLillrank\source\repos\Anders\pi-factory`).

## 1. Intent and why

The review panel has five built-in reviewers: `acceptance`, `code-quality`, `test-coverage`, `edge-cases` and `ui`
(`src/CFactory.Core/Review/ReviewerConfig.cs`, focus texts in `ReviewerFocus.cs`). None of them has security as its
focus. This change adds a sixth built-in reviewer, `security`.

## 2. The reviewer

- Name `security`, added to `Reviewers.BuiltIn`. Like the others it is used only when it is listed in `reviewers` in
  `config.json` (it is not added to the default panel, which stays `acceptance` alone), and it can be overridden by a
  `security.md` file in the reviewers folder.
- Focus text, adapted from pi-factory: review security-relevant changes: authentication, authorization, secrets and
  credentials, injection (command, SQL, path), unsafe deserialization, sensitive data in logs or output, process
  execution and its arguments, file system access outside intended folders, dependencies, and trust boundaries.
  Require concrete evidence and the affected location for a `must` finding; avoid generic security advice. Inspect
  related code rather than trusting the implementer. When the change has no security-relevant part, say so in the
  summary and report no `must` finding. Hardening against threats the PBI does not state is `should`.
- Same tools as the other reviewers (Read, Grep, Glob), same verdict format, same outcome rules.

## 3. Acceptance criteria

1. `security` is a built-in reviewer name: a `reviewers` entry `{ "name": "security" }` needs no `promptFile` and is
   accepted by the config check. Config tests.
2. Its default focus text contains the areas of section 2 and the rules about evidence and stated threats.
   Unit test on the focus text.
3. A `security.md` file in the reviewers folder overrides the default focus text, like for the other built-ins. Test.
4. The default panel without a `reviewers` list is unchanged (`acceptance` only). Existing tests pass unchanged.
5. The README's Review panel section lists `security` with the other built-in reviewers.
