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
        var services = new FakeAttemptServices();
        var check = new VerifyCommandCheck(command ?? BuildCommand, runner);
        var feedback = await check.CheckAsync(Context(), new AttemptInfo(2, []), services, CancellationToken.None);
        return (feedback, services.Lines);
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
    public async Task The_request_carries_the_expanded_env_and_the_output_line_does_not_show_it()
    {
        Environment.SetEnvironmentVariable("CFACTORY_TEST_VALUE", "from-factory");
        try
        {
            var runner = new FakeCommandRunner();
            var command = BuildCommand with
            {
                Env = new() { ["MY_PATH"] = "%CFACTORY_TEST_VALUE%;tail", ["OTHER"] = "%CFACTORY_NO_SUCH_VARIABLE%" },
            };

            var (_, lines) = await CheckAsync(runner, command);

            var request = Assert.Single(runner.Requests);
            Assert.Equal(
                new Dictionary<string, string> { ["MY_PATH"] = "from-factory;tail", ["OTHER"] = "%CFACTORY_NO_SUCH_VARIABLE%" },
                request.Env);
            Assert.Equal(("system", "verify build: dotnet build"), lines[0]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CFACTORY_TEST_VALUE", null);
        }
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

    private const string BuildError =
        @"C:\wt\run-1\src\A.cs(3,5): error CS1002: ; expected [C:\wt\run-1\src\A.csproj]";

    [Fact]
    public async Task A_non_zero_exit_with_build_errors_gives_the_digest()
    {
        var runner = new FakeCommandRunner().On("dotnet build", FakeCommand.Fail(1, "noise", BuildError, "Build FAILED.", BuildError));

        var (feedback, _) = await CheckAsync(runner);

        Assert.NotNull(feedback);
        Assert.StartsWith("Build errors (1):", feedback.Details);
        Assert.Contains("src/A.cs(3,5): error CS1002: ; expected", feedback.Details);
        Assert.DoesNotContain("noise", feedback.Details);
    }

    [Fact]
    public async Task A_timeout_with_build_errors_still_gives_the_tail()
    {
        var runner = new FakeCommandRunner().On("dotnet build", FakeCommand.Timeout(BuildError, "waiting"));

        var (feedback, _) = await CheckAsync(runner);

        Assert.NotNull(feedback);
        Assert.Equal(BuildError + "\nwaiting", feedback.Details);
    }

    [Fact]
    public async Task Output_that_is_not_recognised_gives_the_tail()
    {
        var runner = new FakeCommandRunner().On("dotnet build", FakeCommand.Fail(1, "one", "two", "warning only"));

        var (feedback, _) = await CheckAsync(runner);

        Assert.NotNull(feedback);
        Assert.Equal("one\ntwo\nwarning only", feedback.Details);
    }

    [Theory]
    [InlineData("pass", true, 0)]
    [InlineData("fail", false, 3)]
    [InlineData("timeout", false, null)]
    public async Task Each_command_records_its_result_on_the_context(string kind, bool passed, int? exitCode)
    {
        var behaviour = kind switch
        {
            "pass" => FakeCommand.Pass("ok"),
            "fail" => FakeCommand.Fail(3, "bad"),
            _ => FakeCommand.Timeout("waiting"),
        };
        var runner = new FakeCommandRunner().On("dotnet build", behaviour);
        var context = Context();

        await new VerifyCommandCheck(BuildCommand, runner)
            .CheckAsync(context, new AttemptInfo(1, []), new FakeAttemptServices(), CancellationToken.None);

        Assert.Equal(new VerifyResult("build", passed, exitCode, TimeSpan.FromSeconds(65)), Assert.Single(context.VerifyResults));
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
