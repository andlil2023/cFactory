# Repository artifact generation configuration

`repos.<name>.artifactGeneration` is a repository-local declaration. It is opt-in: an absent or `null` section, or one with `enabled` omitted or `false`, does not enable generation. Saving an absent section does not create one. Configuration alone exposes no agent tools and does not enforce these limits or grant filesystem access.

For example, the following is an excerpt of a repository entry (the repository's other required configuration is not shown):

```json
"artifactGeneration": {
  "enabled": true,
  "projects": {
    "tests": {
      "project": "tests/Example.Tests.csproj",
      "baselineInputs": ["tests/**/Generators/*.cs"]
    }
  },
  "allowedExtensions": [".verified.txt", ".json"],
  "allowedDestinations": ["tests/**/TestData/**"],
  "protectedPaths": ["tests/secret/**"]
}
```

## Keys

When `enabled` is true, the declarations below are validated. With `enabled` omitted or false, these semantic checks are skipped; normal JSON binding still applies.

| Key | Meaning and enabled-section requirements |
| --- | --- |
| `enabled` | Boolean, default `false`. Opts this repository in. |
| `projects` | Required nonempty object mapping aliases to project declarations. Each alias is 1–64 ASCII letters, digits, `_` or `-`; each value must be an object. |
| `projects.<alias>.project` | Required concrete, repository-relative `.csproj` path, at most 256 characters. Each slash-separated component starts with an ASCII letter, digit or `_` and otherwise uses ASCII letters, digits, `_`, `.`, space or `-`. The final suffix must be lowercase `.csproj`. It must also satisfy the safe path rules below; globs are not allowed. |
| `projects.<alias>.baselineInputs` | Optional or `null` list of safe repository-relative glob patterns; an empty list matches nothing. These inputs are specific to this alias. |
| `allowedExtensions` | Required nonempty list of supported suffixes: `.txt`, `.md`, `.json`, `.xml`, `.csv`, `.yaml`, `.snap`, `.verified.txt` (case-insensitive). These are full end-of-name suffix matches: `.verified.txt` alone does not match `result.txt`; configuring `.txt` also matches a name ending in `.verified.txt`. |
| `allowedDestinations` | Required nonempty list of safe repository-relative glob patterns for output names. |
| `protectedPaths` | Required nonempty list of safe repository-relative glob patterns for independent protection matching. |

The three required lists may not contain blank entries. `baselineInputs` entries must also be valid patterns. Omitting the limits below uses their defaults for each present section; partial overrides leave the other defaults intact.

| Key | Default | Unit |
| --- | ---: | --- |
| `maxCallsPerAttempt` | 3 | generator launches per implementation attempt |
| `timeoutSeconds` | 120 | seconds per launch |
| `maxFiles` | 32 | files per generation |
| `maxFileBytes` | 2097152 | bytes per file |
| `maxGenerationBytes` | 8388608 | bytes per generation |
| `maxRunBytes` | 67108864 | bytes per run |

Supplied limits must be JSON integer numbers, not quoted numbers, fractions, `null` or overflow: the first three must fit a signed 32-bit integer and the byte limits a signed 64-bit integer. This binding requirement applies even when disabled. When enabled, all six effective values must be positive, and `maxFileBytes <= maxGenerationBytes <= maxRunBytes`; equality is allowed. These are configuration declarations, not runtime metering.

## Internal sealing boundary

`ArtifactSealService` is a Windows host primitive, not a workflow step or agent tool. Its caller supplies an unfinished reservation, a disposable source and an existing host-only local storage root outside the source, worktree and both Git directories. Keep that root exclusive to one host and ledger, inaccessible to producers, and stable across retries. The per-run admission gate coordinates service instances in that host, not separate host processes.

Sealing applies the captured count and raw-byte limits during collection. Before collecting, it verifies the complete inventory and hashes of prior winners. Unknown usage stops admission. A private candidate is published only by a matching `Sealed` ledger result. Neither its presence nor a protected baseline match authorizes promotion. Payloads, paths and cleanup receipts stay outside permanent run JSON.

Before renaming a prepared candidate the host flushes a private `pending-<run>-<checksum>` receipt containing its directory and file identities. A subsequent same-run seal reconciles receipts against SQLite before admission, even for an already finished reservation. It preserves winners and retries identity-checked cleanup of unpublished sets; it does not sweep unrelated directories. An interrupted history read leaves the candidate private. For failures during collection before a receipt exists, a cleanup obstruction is attached to the original exception as a host-only retry handle. This is not a general orphan sweeper for crashes during collection.

## Lexical paths and matching

All paths and patterns are repository-relative and slash-separated. Validation is lexical only: it does not check existence, inspect the filesystem, resolve links or establish physical containment. A successful match does not authorize filesystem access.

Empty components (including leading, trailing or repeated `/`), `.` and `..`, components ending in a dot or space, and `.git` components (case-insensitive) are invalid. Windows device-name components such as `CON`, `NUL`, `COM1` and `LPT1`, including names with extensions, are invalid. Control characters, backslash, colon, `<`, `>`, double quote and `|` are invalid. `*` and `?` are permitted only in patterns, not concrete paths or project paths.

Patterns are matched case-insensitively against the whole root-relative path. `*` matches zero or more characters within one component, `?` matches one character within a component, and `**` can cross components; `**/` can also match zero directories. For example, `tests/**/TestData/**` matches `tests/TestData/result.json` and `tests/unit/TestData/result.json`, but not `src/tests/TestData/result.json`. A pattern such as `*.txt` matches only at the repository root.

Output eligibility requires **both** a destination pattern and a configured suffix to match. Protection is a separate query, not an output permission or a suffix filter. For example, with destination `tests/**`, suffix `.txt` and protected pattern `tests/secret/**`, `tests/secret/a.cs` matches protection but is not eligible output because `.cs` is not allowed. Conversely, an output eligibility match does not by itself negate protection.

Baseline matching is also independent of output and protection, and is scoped to the requested project alias. If project `A` has `tests/**/Generators/*.cs` as a baseline pattern, `tests/unit/Generators/Example.cs` matches for `A`; that match grants nothing to project `B`, an unknown alias, or a project with no matching baseline patterns. It can match a baseline even when it is not eligible output. These examples describe lexical decisions only; they neither check a physical path nor launch a tool.
