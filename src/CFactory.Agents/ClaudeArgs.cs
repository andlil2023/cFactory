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
}
