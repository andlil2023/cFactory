using CFactory.Core;

namespace CFactory.Agents.Tests;

public class ClaudeArgsTests
{
    [Fact]
    public void ReadOnlyIsolated_is_exactly_the_verified_isolation_flags()
    {
        // Dropping or changing one of these lets the developer's hooks, plugins, MCP servers or tools into an agent.
        // See docs/claude-cli-notes.md before changing this list.
        Assert.Equal(
            [
                "--safe-mode",
                "--setting-sources", "",
                "--tools", "",
                "--strict-mcp-config",
                "--disable-slash-commands",
                "--no-session-persistence",
            ],
            ClaudeArgs.ReadOnlyIsolated);
    }

    [Fact]
    public void None_profile_is_the_slice1_flag_set()
    {
        var args = ClaudeArgs.For(ToolProfile.None);

        Assert.Equal(ClaudeArgs.ReadOnlyIsolated, args);
        Assert.Equal("", ValueAfter(args, "--tools"));
    }

    [Fact]
    public void WorktreeEdit_allows_exactly_the_five_file_tools()
    {
        Assert.Equal("Read,Grep,Glob,Edit,Write", ValueAfter(ClaudeArgs.For(ToolProfile.WorktreeEdit), "--tools"));
    }

    [Fact]
    public void WorktreeEdit_keeps_every_isolation_flag()
    {
        var args = ClaudeArgs.For(ToolProfile.WorktreeEdit);

        Assert.Contains("--safe-mode", args);
        Assert.Equal("", ValueAfter(args, "--setting-sources"));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--disable-slash-commands", args);
        Assert.Contains("--no-session-persistence", args);
    }

    [Fact]
    public void WorktreeEdit_never_names_a_command_tool()
    {
        var joined = string.Join(" ", ClaudeArgs.For(ToolProfile.WorktreeEdit));

        Assert.DoesNotContain("Bash", joined);
        Assert.DoesNotContain("PowerShell", joined);
        Assert.DoesNotContain("bypassPermissions", joined);
        Assert.DoesNotContain("dangerously", joined);
    }

    [Fact]
    public void WorktreeEdit_accepts_edits_and_denies_every_permission_prompt()
    {
        // Verified against CLI 2.1.331 (docs/claude-cli-notes.md, "File tools (worktree edit)"): edits inside the
        // working directory are accepted; anything that would need approval (outside paths, .git, .claude) is denied.
        var args = ClaudeArgs.For(ToolProfile.WorktreeEdit);

        Assert.Equal("acceptEdits", ValueAfter(args, "--permission-mode"));
        Assert.Equal("none", ValueAfter(args, "--permission-prompts"));
    }

    [Fact]
    public void WorktreeRead_has_the_three_read_tools_and_no_write_or_command_tool()
    {
        var args = ClaudeArgs.For(ToolProfile.WorktreeRead);

        Assert.Same(ClaudeArgs.WorktreeRead, args);
        Assert.Equal("Read,Grep,Glob", ValueAfter(args, "--tools"));
        var joined = string.Join(" ", args);
        foreach (var forbidden in new[] { "Bash", "PowerShell", "Edit", "Write", "bypassPermissions", "acceptEdits", "dangerously" })
            Assert.DoesNotContain(forbidden, joined);

        // Every isolation flag of the no-tools profile, with only the --tools value differing.
        var isolation = ClaudeArgs.ReadOnlyIsolated.ToList();
        isolation[isolation.IndexOf("--tools") + 1] = "Read,Grep,Glob";
        foreach (var flag in isolation) Assert.Contains(flag, args);

        // The flag set recorded in docs/claude-cli-notes.md, "Read tools (worktree read)".
        Assert.Equal(
            [
                "--safe-mode",
                "--setting-sources", "",
                "--tools", "Read,Grep,Glob",
                "--strict-mcp-config",
                "--disable-slash-commands",
                "--no-session-persistence",
                "--permission-prompts", "none",
            ],
            args);
    }

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        var index = args.ToList().IndexOf(flag);
        Assert.True(index >= 0 && index + 1 < args.Count, $"{flag} with a value is missing");
        return args[index + 1];
    }
}
