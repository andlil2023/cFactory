using CFactory.Core;

namespace CFactory.Agents;

public static class ClaudeArgs
{
    /// <summary>
    /// Flags for an agent with no tools that ignores the developer's own Claude Code configuration
    /// (user settings, hooks, plugins, skills, CLAUDE.md, MCP servers). Verified against CLI 2.1.331;
    /// see docs/claude-cli-notes.md. The empty strings are real arguments ("" means none).
    /// </summary>
    public static IReadOnlyList<string> ReadOnlyIsolated { get; } =
    [
        "--safe-mode",
        "--setting-sources", "",
        "--tools", "",
        "--strict-mcp-config",
        "--disable-slash-commands",
        "--no-session-persistence",
    ];

    /// <summary>
    /// The same isolation with exactly five file tools and no tool that runs commands. Edits inside the working
    /// directory are accepted without a prompt; everything that would need approval (any path outside the working
    /// directory, .git, .claude) is denied, because no prompt can be answered. Verified against CLI 2.1.331;
    /// see docs/claude-cli-notes.md, "File tools (worktree edit)".
    /// </summary>
    public static IReadOnlyList<string> WorktreeEdit { get; } =
    [
        "--safe-mode",
        "--setting-sources", "",
        "--tools", "Read,Grep,Glob,Edit,Write",
        "--strict-mcp-config",
        "--disable-slash-commands",
        "--no-session-persistence",
        "--permission-mode", "acceptEdits",
        "--permission-prompts", "none",
    ];

    /// <summary>
    /// The same isolation with exactly three read tools: no tool that edits files or runs commands. Reads outside
    /// the working directory are denied, because no prompt can be answered. Verified against CLI 2.1.331;
    /// see docs/claude-cli-notes.md, "Read tools (worktree read)".
    /// </summary>
    public static IReadOnlyList<string> WorktreeRead { get; } =
    [
        "--safe-mode",
        "--setting-sources", "",
        "--tools", "Read,Grep,Glob",
        "--strict-mcp-config",
        "--disable-slash-commands",
        "--no-session-persistence",
        "--permission-prompts", "none",
    ];

    /// <summary>
    /// The WorktreeEdit isolation plus the Bash tool, restricted by one allow rule per command line
    /// (<c>Bash(&lt;line&gt;:*)</c>, a prefix rule: arguments may be appended). Everything else Bash would run is
    /// denied, because no prompt can be answered. Verified against CLI 2.1.332;
    /// see docs/claude-cli-notes.md, "Verify commands (worktree edit verify)".
    /// </summary>
    public static IReadOnlyList<string> WorktreeEditVerify(IReadOnlyList<string> commandLines) =>
    [
        "--safe-mode",
        "--setting-sources", "",
        "--tools", "Read,Grep,Glob,Edit,Write,Bash",
        "--strict-mcp-config",
        "--allowedTools", .. commandLines.Select(line => $"Bash({line}:*)"),
        "--disable-slash-commands",
        "--no-session-persistence",
        "--permission-mode", "acceptEdits",
        "--permission-prompts", "none",
    ];

    public static IReadOnlyList<string> For(ToolProfile profile) => profile switch
    {
        ToolProfile.None => ReadOnlyIsolated,
        ToolProfile.WorktreeEdit => WorktreeEdit,
        ToolProfile.WorktreeRead => WorktreeRead,
        _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, "unknown tool profile"),
    };

    /// <summary>Longest text kept from one tool call or tool error in the run output.</summary>
    public const int MaxToolText = 2000;
}
