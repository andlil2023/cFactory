using CFactory.Core;

namespace CFactory.Agents.Tests;

public class SelfVerifyPromptTests
{
    [Theory]
    [InlineData("dotnet", "test", "--nologo")]
    [InlineData("npm", "test", "")]
    public void The_example_in_the_prompt_matches_a_rule_built_by_ClaudeArgs(string command, string arg1, string arg2)
    {
        List<string> args = arg2 == "" ? [arg1] : [arg1, arg2];
        VerifyCommand[] verify =
        [
            new() { Name = "build", Command = "dotnet", Args = ["build", "-p:A=b"] },
            new() { Name = "test", Command = command, Args = args },
        ];
        var step = new ImplementStep([], verify, selfVerify: true);
        var run = new Run(7, "pbi:42", "title", PbiSnapshot.Create("body"), RunState.Running, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null);
        var prompt = step.BuildPrompt(new RunContext(run, @"C:\wt") { Rules = RuleSet.Empty }, []);

        var prefixes = ClaudeArgs.WorktreeEditVerify(step.AllowedCommands)
            .Where(a => a.StartsWith("Bash(") && a.EndsWith(":*)"))
            .Select(a => a[5..^3]).ToList();
        Assert.NotEmpty(prefixes);

        var start = prompt.IndexOf("Example: ", StringComparison.Ordinal) + "Example: ".Length;
        var example = prompt[start..].Split('\n')[0].TrimEnd('\r');
        Assert.Contains(prefixes, p => example.StartsWith(p + " ", StringComparison.Ordinal));
    }
}
