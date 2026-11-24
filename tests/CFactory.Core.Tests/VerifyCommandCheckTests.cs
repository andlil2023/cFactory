using CFactory.Core;

namespace CFactory.Core.Tests;

public class VerifyCommandCheckTests
{
    private static readonly VerifyCommand BuildCommand =
        new() { Name = "build", Command = "dotnet", Args = ["build"], TimeoutMinutes = 15 };

    private static RunContext Context() =>
        new(new Run(1, "text", "t", PbiSnapshot.Create("body"), RunState.Running, null, DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, null), @"C:\wt\run-1");

    private static async Task<(AttemptFeedback? Feedback, List<(string Kind, string Text)> Lines)> CheckAsync(
        FakeCommandRunner runner, VerifyCommand? command = null)
    {
        var lines = new List<(string Kind, string Text)>();
        var check = new VerifyCommandCheck(command ?? BuildCommand, runner);
        var feedback = await check.CheckAsync(Context(), new AttemptInfo(2, []),
            (kind, text) => { lines.Add((kind, text)); return Task.CompletedTask; }, CancellationToken.None);
        return (feedback, lines);
    }

    [Fact]
    public async Task The_command_runs_in_the_working_directory_with_its_timeout()
    {
        var runner = new FakeCommandRunner();

        var (feedback, lines) = await CheckAsync(runner);

        Assert.Null(feedback);
        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal(["build"], request.Args);
        Assert.Equal(@"C:\wt\run-1", request.WorkingDirectory);
        Assert.Equal(TimeSpan.FromMinutes(15), request.Timeout);
        Assert.Equal([("system", "verify build: dotnet build"), ("system", "verify build: passed in 1:05")], lines);
    }

    [Fact]
    public async Task A_line_over_the_limit_is_cut_with_a_marker()
    {
        var runner = new FakeCommandRunner().On("dotnet build", FakeCommand.Fail(2, new string('x', 2500), "short"));

        var (feedback, lines) = await CheckAsync(runner);

        Assert.Equal(("verify", new string('x', VerifyCommandCheck.MaxLineLength) + "… [truncated]"), lines[1]);
        Assert.Equal(("verify", "short"), lines[2]);
        Assert.Equal(("system", "verify build: failed with exit code 2 after 1:05"), lines[^1]);
        Assert.NotNull(feedback);
        Assert.Equal(2, feedback.Attempt);
        Assert.EndsWith("short", feedback.Details);
    }

    [Fact]
    public async Task Output_over_the_line_limit_is_not_written_but_the_feedback_keeps_its_end()
    {
        var output = Enumerable.Range(1, VerifyCommandCheck.MaxStoredLines + 3).Select(i => $"line {i}").ToArray();
        var runner = new FakeCommandRunner().On("dotnet build", FakeCommand.Fail(1, output));

        var (feedback, lines) = await CheckAsync(runner);

        var written = lines.Where(l => l.Kind == "verify").Select(l => l.Text).ToList();
        Assert.Equal(VerifyCommandCheck.MaxStoredLines, written.Count);
        Assert.Equal("line 5000", written[^1]);
        Assert.Equal(
        [
            ("system", "verify build: 3 more lines not shown"),
            ("system", "verify build: failed with exit code 1 after 1:05"),
        ], lines[^2..]);

        Assert.NotNull(feedback);
        Assert.EndsWith("line 5003", feedback.Details);
        Assert.Contains("line 5001\nline 5002\nline 5003", feedback.Details);
        Assert.True(feedback.Details.Length >= AttemptFeedback.MaxDetails - "line 5003".Length);
        Assert.True(feedback.Details.Length <= AttemptFeedback.MaxDetails);
    }

    [Fact]
    public async Task A_timeout_reports_the_configured_minutes()
    {
        var runner = new FakeCommandRunner().On("dotnet build", FakeCommand.Timeout("waiting"));

        var (feedback, lines) = await CheckAsync(runner);

        Assert.Equal(("system", "verify build: timed out after 15 min"), lines[^1]);
        Assert.NotNull(feedback);
        Assert.Equal("timeout", feedback.Reason);
        Assert.Equal("build did not finish within 15 minutes.", feedback.Summary);
        Assert.Equal("waiting", feedback.Details);
    }

    [Fact]
    public async Task A_command_that_cannot_start_throws_with_the_verify_name()
    {
        var runner = new FakeCommandRunner().On("dotnet build",
            new FakeCommand(Throws: new CommandStartException("'dotnet' could not be started: The system cannot find the file specified.")));

        var ex = await Assert.ThrowsAsync<CommandStartException>(() => CheckAsync(runner));

        Assert.Equal("verify 'build': 'dotnet' could not be started: The system cannot find the file specified.", ex.Message);
    }
}
