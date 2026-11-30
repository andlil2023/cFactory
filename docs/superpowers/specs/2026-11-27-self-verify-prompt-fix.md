# Self-verify prompt: say how an allowed command must be written, and test narrowly while working

Date: 2026-11-27
Status: draft, fix to the self-verify feature (run 41)
Found in: run 44, the first run with self-verify.

## 1. The problems

Self-verify (run 41) lets the implement agent run the repository's verify commands. Each offered command line
becomes a prefix rule for `claude`: `Bash(<line>:*)` (`src/CFactory.Agents/ClaudeArgs.cs`). A command is allowed only
when it **starts with the offered line exactly**; extra arguments may only come after it.

The prompt (`src/CFactory.Core/Steps/ImplementStep.cs`, `CommandSentence` and `RunVerifySection`) says only "you may
append arguments to them (for example a test filter)" and "Run the build and the tests before you finish".

1. **Denied commands.** In run 44 the agent ran
   `dotnet test tests/CFactory.Host.Tests --nologo -nodeReuse:false -p:UseSharedCompilation=false --filter "..."`.
   The project path sits between `dotnet test` and the rest of the offered line, so the command does not start with
   the offered line and was denied. Claude Code's denial text tells the agent not to retry anything that needs
   approval, so the agent may stop testing for the rest of the attempt. The same command with the path and the filter
   at the end is allowed and works:
   `dotnet test --nologo -nodeReuse:false -p:UseSharedCompilation=false tests/CFactory.Host.Tests --filter "..."`.
2. **Slow attempts.** The agent ran the whole test suite (several minutes in this repository) while it was still
   working, and the factory then runs every verify command again after the attempt. Implement attempts went from
   about 3 to 4 minutes to more than 7.

## 2. The fix

Change only the prompt text that self-verify adds. When no command is offered, the prompt stays byte-for-byte as it is.

1. State the rule: a command must start with one of the listed lines exactly, character for character. Anything
   added (a project or file path, a test filter, a flag such as `--no-build`) goes **after** the listed line.
2. Give one example built from the first offered command line: `<offered line> <extra arguments>`. When an offered
   line starts with `dotnet test`, the example is `<that line> <test project path> --filter "<expression>"`.
3. Say that a denied command was written in the wrong form: write it again starting with the listed line. Do not
   give up testing because of one denied command.
4. Say how to test: while working, run only what the change affects (one test project or a filter); run each listed
   command once in full, unchanged, as the last step before finishing.
5. Keep the existing sentence that the factory runs the commands again after the attempt and judges it by that run.

No change to which commands are offered, to the permission rules, to the tool profile or to the factory's own verify
step.

## 3. Acceptance criteria

1. With offered commands, the implement prompt holds the prefix rule of section 2.1, the example of section 2.2
   built from the first offered line, the instruction of section 2.3, and the testing order of section 2.4.
   Unit tests on the prompt.
2. With an offered line starting with `dotnet test`, the example has a test project path and `--filter` after the
   offered line. With another command (for example `npm test`), the example is the line followed by
   `<extra arguments>`. Unit tests.
3. Without offered commands (self-verify off, no verify commands, or every command refused), the prompt is exactly as
   today. The existing tests for that keep passing unchanged.
4. A test proves that the example command in the prompt starts with the offered line, so it matches the
   `Bash(<line>:*)` rule that `ClaudeArgs` builds for that line.
5. The README's self-verify section says that extra arguments go after the listed command line, and that the agent
   tests narrowly while working and runs the full commands once at the end.
