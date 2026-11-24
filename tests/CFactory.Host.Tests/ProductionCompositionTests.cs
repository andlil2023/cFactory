using CFactory.Agents;
using CFactory.Core;

namespace CFactory.Host.Tests;

public class ProductionCompositionTests
{
    [Fact]
    public void Default_cli_context_builds_the_claude_runner_with_the_isolation_flags()
    {
        var config = new FactoryConfig { ClaudePath = "some-claude" };

        var runner = Assert.IsType<ClaudeAgentRunner>(CliContext.Default().CreateRunner(config));

        Assert.Equal(ClaudeArgs.ReadOnlyIsolated, runner.ExtraArgs);
        Assert.Contains("--safe-mode", runner.ExtraArgs);
        Assert.Contains("--strict-mcp-config", runner.ExtraArgs);
        Assert.Contains("--no-session-persistence", runner.ExtraArgs);
    }
}
