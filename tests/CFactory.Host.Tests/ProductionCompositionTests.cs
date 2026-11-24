using CFactory.Agents;
using CFactory.Core;

namespace CFactory.Host.Tests;

public class ProductionCompositionTests
{
    [Fact]
    public void Default_cli_context_builds_the_claude_runner()
    {
        var config = new FactoryConfig { ClaudePath = "some-claude" };

        Assert.IsType<ClaudeAgentRunner>(CliContext.Default().CreateRunner(config));
    }

    [Theory]
    [InlineData(ToolProfile.None)]
    [InlineData(ToolProfile.WorktreeEdit)]
    public void Claude_runner_arguments_always_carry_the_isolation_flags(ToolProfile tools)
    {
        var args = ClaudeAgentRunner.BuildArguments(new AgentRequest("r", "haiku", "p", Path.GetTempPath(), tools));

        Assert.Equal(ClaudeArgs.For(tools), args.Skip(6));
        Assert.Contains("--safe-mode", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Contains("--no-session-persistence", args);
    }
}
