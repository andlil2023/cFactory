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
}
