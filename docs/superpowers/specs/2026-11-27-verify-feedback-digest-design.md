# Verify feedback digest: send the errors, not the end of the output

Date: 2026-11-27
Status: draft
Related: `2026-11-27-implementer-verify-design.md` (independent; either can be merged first).

## 1. Intent and why

When a verify command fails, `VerifyCommandCheck` gives the next attempt the last 8000 characters of the command's
output (`AttemptFeedback.MaxDetails`, kept by `OutputTail`). For `dotnet build` and `dotnet test` that tail is mostly
noise: restore lines, `Project -> path.dll` lines, `Test run for ...`, `Passed!` summaries of the other test
projects, and MSBuild's second copy of every error. What the agent needs is often cut off or buried.

In run #38, a test failure's details were 7630 characters. About 3000 were build and test-run noise. The third of
three failing tests was cut in the middle of its stack trace. A failure in a big test run, or a build with many
errors, loses the first errors entirely, because the tail keeps the end.

This change replaces the tail with a digest when the output can be read as .NET build or test output: each distinct
compiler/MSBuild error once, each failing test with its message and the stack frames in the repository, and the
summary lines. Output that cannot be read that way keeps today's tail.

## 2. Goals

1. A build failure's details list each distinct error once, with a path relative to the worktree, line, column,
   code and message.
2. A test failure's details list each failing test with its error message and its stack frames inside the worktree.
3. The details never exceed `AttemptFeedback.MaxDetails`; when they would, whole items are left out and counted.
4. Anything not recognised falls back to today's tail, so no information is lost for other tools.

## 3. Non-goals

- No change to the run log: every output line is still written there as today (up to `MaxStoredLines`).
- No change to the stored feedback shape, the schema, the dashboard or the API.
- No parsing of test result files (TRX); console output only.

## 4. Design

A new static class `VerifyOutputDigest` in `CFactory.Core` with

```csharp
public static string? Build(IReadOnlyList<string> lines, string workingDirectory, int maxLength);
```

It returns null when it found no build error and no failing test; the caller then uses the tail as today.
`VerifyCommandCheck` keeps all output lines of the command in memory (each line already capped at `MaxLineLength`;
keep at most the last 20000 lines) in addition to the tail, and on a failure (exit code non-zero) uses
`VerifyOutputDigest.Build(...) ?? tail`. A timeout keeps the tail (the interesting part of a hang is the end).

### 4.1 Build errors

A line is a build error when it matches

```
^\s*(?<file>.+?)\((?<line>\d+)(,(?<col>\d+))?\)\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(\s+\[[^\]]+\])?\s*$
```

or, for errors without a file (`MSBUILD : error MSB1003: ...`, `CSC : error CS2001: ...`),

```
^\s*(?<file>[^:()]+?)\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(\s+\[[^\]]+\])?\s*$
```

The trailing `[project.csproj]` is dropped. A `file` under `workingDirectory` (compare case-insensitively, either
slash) becomes relative with forward slashes. Errors are deduplicated on (file, line, col, code, message) and kept in
first-seen order. Warnings are left out.

Format, one line per error:

```
Build errors (<n>):
- src/CFactory.Core/TaskPlan.cs(130,21): error CS0136: A local or parameter named 'written' cannot be declared ...
```

### 4.2 Test failures

The `dotnet test` console logger prints, for every adapter (xUnit, NUnit, MSTest):

```
  Failed <Full.Test.Name> [<duration>]
  Error Message:
   <message lines>
  Stack Trace:
     at <frame> in <path>:line <n>
   ...
```

A failing test starts at a line matching `^\s+Failed\s+(?<name>\S.*?)\s+\[[^\]]*\]\s*$`. Its message is the lines after
`Error Message:` up to `Stack Trace:`, `Standard Output Messages:` or the next item. Its frames are the lines after
`Stack Trace:` that match `^\s*at\s+(?<frame>.+?)\s+in\s+(?<path>.+):line\s+(?<n>\d+)\s*$` with `path` under
`workingDirectory`; at most 5, path made relative as in 4.1. Frames outside the worktree (framework, xUnit) and
`--- End of stack trace from previous location ---` are left out. A message longer than 1500 characters keeps its
first 1500 and gets `… [truncated]`. Failing tests are deduplicated on name.

The summary lines matching `^\s*(Failed!|Passed!)\s+-\s+Failed:` are kept as they are, in order.

Format:

```
Failed tests (<n>):
- CFactory.Core.Tests.RunSchedulerTests.A_run_parks_Blocked_when_its_next_task_is_blocked
  Assert.Equal() Failure: Strings differ
  ...
  at CFactory.Core.Tests.RunSchedulerTests.A_run_parks_Blocked_when_its_next_task_is_blocked() in tests/CFactory.Core.Tests/RunSchedulerBlockedTests.cs:line 87

Test summary:
Failed!  - Failed:     3, Passed:   412, Skipped:     0, Total:   415, Duration: 11 s - CFactory.Core.Tests.dll (net10.0)
```

The `[xUnit.net 00:00:09.22] ... [FAIL]` lines are not used (they repeat the `Failed` line).

### 4.3 Both and size

When the output has build errors and failing tests, the build errors come first. The digest is cut to `maxLength`
by leaving out whole items from the end of each list (build errors before test failures are kept), with a final line
`… <k> more build error(s) and <m> more failing test(s) not shown.` Items are never cut in the middle, except a single
item longer than `maxLength` on its own, which is cut at `maxLength` minus the marker.

## 5. Acceptance criteria

1. `VerifyOutputDigest.Build` returns null for output with no build error and no failing test, and
   `VerifyCommandCheck` then gives today's tail as details. Covered by a test.
2. For build output in which MSBuild prints each error twice (inline and in the summary), each error appears once,
   relative to the working directory with forward slashes, without the `[project]` suffix, in first-seen order.
   Warnings do not appear. File-less errors (`MSBUILD : error MSB1003: ...`) are kept. Covered by tests with real
   output samples kept as test data.
3. For `dotnet test` output with several failing tests in one project and passing other projects, the details have the
   three tests with their messages, only frames under the working directory (at most 5 each, relative paths), and
   the `Failed!`/`Passed!` summary lines; no `Project -> ...dll`, `Test run for ...` or `Determining projects ...`
   lines. Covered by a test using the sample of section 6.
4. Output over `maxLength` drops whole items and ends with the "… more" line; the result is never longer than
   `maxLength`. A single over-long message is cut with `… [truncated]` at 1500 characters. Covered by tests.
5. A timeout still gives the tail. A non-zero exit gives the digest when there is one. Covered by tests on
   `VerifyCommandCheck` with a fake `ICommandRunner`.
6. The run log is unchanged: every line still goes to `services.WriteAsync("verify", ...)` up to `MaxStoredLines`.
7. The README's description of attempt feedback says that a failed .NET build or test gives the errors and failing
   tests, and other commands the end of the output.

## 6. Sample (from run #38, task 13, attempt 1; shortened and edited, two failing tests)

```
  CFactory.Core.Tests -> C:\cf\run-38\tests\CFactory.Core.Tests\bin\Debug\net10.0\CFactory.Core.Tests.dll
Test run for C:\cf\run-38\tests\CFactory.Core.Tests\bin\Debug\net10.0\CFactory.Core.Tests.dll (.NETCoreApp,Version=v10.0)
A total of 1 test files matched the specified pattern.

Passed!  - Failed:     0, Passed:   189, Skipped:     0, Total:   189, Duration: 2 s - CFactory.Dashboard.Tests.dll (net10.0)
[xUnit.net 00:00:09.22]     CFactory.Core.Tests.RunSchedulerTests.A_plan_where_every_task_is_blocked_parks_right_after_investigation [FAIL]
  Failed CFactory.Core.Tests.RunSchedulerTests.A_plan_where_every_task_is_blocked_parks_right_after_investigation [5 s]
  Error Message:
   System.TimeoutException : The operation has timed out.
  Stack Trace:
     at CFactory.Core.Tests.RunSchedulerTests.A_plan_where_every_task_is_blocked_parks_right_after_investigation() in C:\cf\run-38\tests\CFactory.Core.Tests\RunSchedulerBlockedTests.cs:line 87
   at CFactory.Core.Tests.RunSchedulerTests.A_plan_where_every_task_is_blocked_parks_right_after_investigation() in C:\cf\run-38\tests\CFactory.Core.Tests\RunSchedulerBlockedTests.cs:line 91
--- End of stack trace from previous location ---
[xUnit.net 00:00:10.76]     CFactory.Core.Tests.RunSchedulerTests.A_run_parks_Blocked_when_its_next_task_is_blocked [FAIL]
  Failed CFactory.Core.Tests.RunSchedulerTests.A_run_parks_Blocked_when_its_next_task_is_blocked [6 ms]
  Error Message:
   Assert.Equal() Failure: Strings differ
           ↓ (pos 0)
Expected: "1111111111111111111111111111111111111111"
Actual:   "0123456789abcdef0123456789abcdef01234567"
           ↑ (pos 0)
  Stack Trace:
     at CFactory.Core.Tests.RunSchedulerTests.A_run_parks_Blocked_when_its_next_task_is_blocked() in C:\cf\run-38\tests\CFactory.Core.Tests\RunSchedulerBlockedTests.cs:line 120

Failed!  - Failed:     2, Passed:   410, Skipped:     0, Total:   412, Duration: 11 s - CFactory.Core.Tests.dll (net10.0)
```

Working directory: `C:\cf\run-38`. Build sample:

```
C:\cf\run-38\src\CFactory.Core\TaskPlan.cs(130,21): error CS0136: A local or parameter named 'written' cannot be declared in this scope because that name is used in an enclosing local scope to define a local or parameter [C:\cf\run-38\src\CFactory.Core\CFactory.Core.csproj]

Build FAILED.

C:\cf\run-38\src\CFactory.Core\TaskPlan.cs(130,21): error CS0136: A local or parameter named 'written' cannot be declared in this scope because that name is used in an enclosing local scope to define a local or parameter [C:\cf\run-38\src\CFactory.Core\CFactory.Core.csproj]
    0 Warning(s)
    1 Error(s)
```
