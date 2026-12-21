using System.CommandLine;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CFactory.Agents;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace CFactory.Host;

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int NotRunning = 2;
    public const int AlreadyRunning = 3;
}

/// <summary>Everything the command tree needs from its surroundings, so tests can replace it.</summary>
public sealed record CliContext(
    string StateDirectory,
    TextWriter Out,
    TextWriter Err,
    IDashboardLauncher Dashboard,
    Func<FactoryConfig, IAgentRunner> CreateRunner,
    Func<FactoryConfig, IWorkspaceProvider> CreateWorkspaces,
    TimeProvider Time)
{
    public static CliContext Default()
    {
        var stateDirectory = FactoryConfig.DefaultDirectory;
        return new(stateDirectory, Console.Out, Console.Error, new PodmanDashboardLauncher(),
            config => CreateAgentRunner(config, stateDirectory),
            _ => new GitWorkspaceProvider(), TimeProvider.System);
    }

    internal static IAgentRunner CreateAgentRunner(FactoryConfig config, string stateDirectory) =>
        config.AgentBackend == AgentBackends.Pi
            ? new PiAgentRunner(config.Pi!.NodePath, stateDirectory, config.Pi.HeartbeatIntervalSeconds, config.Pi.LocalProviders)
            : new ClaudeAgentRunner(config.ClaudePath);

    /// <summary>Runs the repositories' verify commands.</summary>
    public Func<FactoryConfig, ICommandRunner> CreateCommandRunner { get; init; } = _ => new ProcessCommandRunner();

    /// <summary>Builds the client of the factory API from its port and an optional timeout.</summary>
    public Func<int, TimeSpan?, FactoryClient> CreateClient { get; init; } = (port, timeout) => new FactoryClient(port, timeout);
}

public static class Commands
{
    private const string NotRunningMessage = "Factory is not running. Start it with: cfactory start";
    private const int TitleLength = 60;
    /// <summary>Removing the worktree of a large repository can take minutes.</summary>
    private static readonly TimeSpan CleanTimeout = TimeSpan.FromMinutes(5);
    /// <summary>A git push and az call can take minutes.</summary>
    private static readonly TimeSpan PrTimeout = TimeSpan.FromMinutes(10);
    private static readonly System.Text.RegularExpressions.Regex PbiHeading = new(@"^# PBI \d+:\s*(.*)$");

    public static async Task<int> RunAsync(string[] args, CliContext context, CancellationToken ct = default)
    {
        try
        {
            var configuration = new InvocationConfiguration
            {
                Output = context.Out, Error = context.Err, EnableDefaultExceptionHandler = false,
                // Ctrl+C: leave time for the host to stop running agents (host ShutdownTimeout is 30 s).
                ProcessTerminationTimeout = TimeSpan.FromSeconds(45),
            };
            return await Build(context).Parse(args).InvokeAsync(configuration, ct);
        }
        catch (ConfigInvalidException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
        catch (FactoryNotRunningException)
        {
            context.Err.WriteLine(NotRunningMessage);
            return ExitCodes.NotRunning;
        }
        catch (FactoryTimeoutException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Error;
        }
        catch (Exception ex)
        {
            context.Err.WriteLine($"Error: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    public static RootCommand Build(CliContext context)
    {
        var root = new RootCommand("cFactory: the software factory host and its command-line client.");
        root.Subcommands.Add(BuildStart(context));
        root.Subcommands.Add(BuildSubmit(context));
        root.Subcommands.Add(BuildStatus(context));
        root.Subcommands.Add(BuildMetrics(context));
        root.Subcommands.Add(BuildStop(context));
        root.Subcommands.Add(BuildResume(context));
        root.Subcommands.Add(BuildFix(context));
        root.Subcommands.Add(BuildAccept(context));
        root.Subcommands.Add(BuildRetry(context));
        root.Subcommands.Add(BuildUnblock(context));
        root.Subcommands.Add(BuildClean(context));
        root.Subcommands.Add(BuildProceed(context));
        root.Subcommands.Add(BuildPr(context));
        root.Subcommands.Add(BuildPrSync(context));
        root.Subcommands.Add(BuildProposal(context));
        root.Subcommands.Add(BuildShutdown(context));
        root.Subcommands.Add(BuildRules(context));
        root.Subcommands.Add(BuildBench(context));
        return root;
    }

    private static Command BuildStart(CliContext context)
    {
        var noDashboard = new Option<bool>("--no-dashboard") { Description = "Do not start the dashboard container." };
        var command = new Command("start", "Run the factory (API and scheduler) in the foreground.");
        command.Options.Add(noDashboard);
        command.SetAction((parse, ct) => StartAsync(context, parse.GetValue(noDashboard), ct));
        return command;
    }

    private static Command BuildSubmit(CliContext context)
    {
        var pbi = new Option<int?>("--pbi") { Description = "PBI number; use with --title and --snapshot-file." };
        var title = new Option<string?>("--title") { Description = "Run title for a PBI." };
        var snapshotFile = new Option<string?>("--snapshot-file") { Description = "UTF-8 file holding the PBI text." };
        var text = new Option<string?>("--text") { Description = "Free text to run instead of a work item." };
        var issue = new Option<string?>("--issue") { Description = "GitHub issue URL, or an issue number with --repo." };
        var repo = new Option<string?>("--repo") { Description = "Name of a configured repository to implement the change in." };
        var command = new Command("submit", "Queue a run.");
        command.Options.Add(repo);
        command.Options.Add(pbi);
        command.Options.Add(title);
        command.Options.Add(snapshotFile);
        command.Options.Add(text);
        command.Options.Add(issue);
        command.SetAction((parse, ct) => SubmitAsync(context, parse.GetValue(pbi), parse.GetValue(title),
            parse.GetValue(snapshotFile), parse.GetValue(text), parse.GetValue(repo), parse.GetValue(issue), ct));
        return command;
    }

    private static Command BuildStatus(CliContext context)
    {
        var command = new Command("status", "Show queued, active and recently finished runs.");
        command.SetAction((_, ct) => StatusAsync(context, ct));
        return command;
    }

    private static Command BuildMetrics(CliContext context)
    {
        var repo = new Option<string?>("--repo") { Description = "Only runs of this repository." };
        var model = new Option<string?>("--model") { Description = "Only runs whose implement model is this." };
        var since = new Option<string?>("--since") { Description = "First day (yyyy-mm-dd, UTC, inclusive) of finished_at." };
        var until = new Option<string?>("--until") { Description = "Last day (yyyy-mm-dd, UTC, inclusive) of finished_at." };
        var command = new Command("metrics", "Show factory metrics of finished repository runs, in total and per ISO week.");
        command.Options.Add(repo);
        command.Options.Add(model);
        command.Options.Add(since);
        command.Options.Add(until);
        var includeBench = new Option<bool>("--include-bench") { Description = "Include benchmark runs." };
        command.Options.Add(includeBench);
        command.SetAction((parse, ct) => MetricsAsync(context, parse.GetValue(repo), parse.GetValue(model),
            parse.GetValue(since), parse.GetValue(until), parse.GetValue(includeBench), ct));
        return command;
    }

    private static async Task<int> MetricsAsync(CliContext context, string? repo, string? model, string? since, string? until,
        bool includeBench, CancellationToken ct)
    {
        DateOnly? ParseDate(string? text, string name, out bool bad)
        {
            bad = false;
            if (text is null) return null;
            if (DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date)) return date;
            context.Err.WriteLine($"--{name} must be a date: yyyy-mm-dd.");
            bad = true;
            return null;
        }
        var sinceDate = ParseDate(since, "since", out var badSince);
        var untilDate = ParseDate(until, "until", out var badUntil);
        if (badSince || badUntil) return ExitCodes.Error;

        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var metrics = await client.GetMetricsAsync(new MetricsQuery(repo, model, sinceDate, untilDate, includeBench), ct);
            MetricsFormatter.Write(context.Out, metrics);
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildStop(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the run to stop." };
        var command = new Command("stop", "Stop a queued, running or paused run.");
        command.Arguments.Add(runId);
        command.SetAction((parse, ct) => StopAsync(context, parse.GetValue(runId), ct));
        return command;
    }

    private static Command BuildResume(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the paused run to resume." };
        var command = new Command("resume", "Resume a run that is paused by a usage limit at once.");
        command.Arguments.Add(runId);
        command.SetAction((parse, ct) => ResumeAsync(context, parse.GetValue(runId), ct));
        return command;
    }

    private static async Task<int> ResumeAsync(CliContext context, long runId, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var run = await client.ResumeRunAsync(runId, ct);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Resuming run #{runId}.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildFix(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the run whose review failed." };
        var all = new Option<bool>("--all") { Description = "Send back every blocking item." };
        var findings = new Option<string[]>("--finding") { Description = "Item reference to send back, e.g. 12:0, 12:criterion:AC2 or 12:error. Repeatable.", AllowMultipleArgumentsPerToken = false };
        var note = new Option<string?>("--note") { Description = "A note stored with the decision." };
        var command = new Command("fix", "Send review findings of a run with failed review back for a fix round.");
        command.Arguments.Add(runId);
        command.Options.Add(all);
        command.Options.Add(findings);
        command.Options.Add(note);
        command.SetAction((parse, ct) => FixAsync(context, parse.GetValue(runId), parse.GetValue(all),
            parse.GetValue(findings) ?? [], parse.GetValue(note), ct));
        return command;
    }

    private static async Task<int> FixAsync(CliContext context, long runId, bool all, string[] findings, string? note, CancellationToken ct)
    {
        if (!all && findings.Length == 0)
        {
            context.Err.WriteLine("Give --all or at least one --finding.");
            return ExitCodes.Error;
        }
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var run = await client.FixRunAsync(runId, new FixRequest(findings, note, all), ct);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Sent run #{runId} back for a fix round.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildAccept(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the run whose review failed." };
        var note = new Option<string?>("--note") { Description = "A note stored with the decision." };
        var command = new Command("accept", "Accept a run with failed review with its open findings; it becomes Succeeded.");
        command.Arguments.Add(runId);
        command.Options.Add(note);
        command.SetAction((parse, ct) => AcceptAsync(context, parse.GetValue(runId), parse.GetValue(note), ct));
        return command;
    }

    private static async Task<int> AcceptAsync(CliContext context, long runId, string? note, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var run = await client.AcceptRunAsync(runId, note, ct);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Accepted run #{runId}.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildRetry(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the failed or stopped run to retry." };
        var note = new Option<string?>("--note") { Description = "A note stored in the retry log line." };
        var command = new Command("retry", "Queue a failed or stopped run again from the task that failed.");
        command.Arguments.Add(runId);
        command.Options.Add(note);
        var mode = new Option<string?>("--mode") { Description = "Failed-task recovery: resume, handoff (read-only handoff, fresh checks and independent review), or clean (discard edits). Requires --plan, --task and --execution." };
        var plan = new Option<int?>("--plan");
        var task = new Option<int?>("--task");
        var execution = new Option<long?>("--execution");
        var model = new Option<string?>("--model") { Description = "Resume only: configured implement or implement-escalation model for the replacement task." };
        command.Options.Add(model);
        command.Options.Add(mode);
        command.Options.Add(plan);
        command.Options.Add(task);
        command.Options.Add(execution);
        command.SetAction((parse, ct) => RetryAsync(context, parse.GetValue(runId), parse.GetValue(note), ct,
            parse.GetValue(mode), parse.GetValue(plan), parse.GetValue(task), parse.GetValue(execution), parse.GetValue(model)));
        return command;
    }

    private static async Task<int> RetryAsync(CliContext context, long runId, string? note, CancellationToken ct,
        string? mode = null, int? plan = null, int? task = null, long? execution = null, string? model = null)
    {
        if (model is not null && (mode != "resume" || string.IsNullOrWhiteSpace(model)))
        {
            context.Err.WriteLine("Use --model with --mode resume and a configured implementation model.");
            return ExitCodes.Error;
        }
        RecoverySourceDto? source = null;
        if (mode is not null || plan is not null || task is not null || execution is not null)
        {
            if (plan is null || task is null || execution is null || mode is not (null or "resume" or "handoff" or "clean"))
            {
                context.Err.WriteLine("Use --mode resume|handoff|clean with --plan, --task and --execution to name the failed attempt.");
                return ExitCodes.Error;
            }
            source = new(plan.Value, task.Value, execution.Value);
        }
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var run = await client.RetryRunAsync(runId, note, ct, mode, source, model);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Retrying run #{runId}.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildUnblock(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the blocked run to unblock." };
        var note = new Option<string?>("--note") { Description = "A note added to the descriptions of the unblocked tasks." };
        var command = new Command("unblock", "Continue a blocked run: its blocked tasks become pending and the run is queued again.");
        command.Arguments.Add(runId);
        command.Options.Add(note);
        command.SetAction((parse, ct) => UnblockAsync(context, parse.GetValue(runId), parse.GetValue(note), ct));
        return command;
    }

    private static async Task<int> UnblockAsync(CliContext context, long runId, string? note, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var run = await client.UnblockRunAsync(runId, note, ct);
            if (run is null)
            {
                context.Err.WriteLine(RunActions.NotFoundMessage(runId));
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Unblocking run #{runId}.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildClean(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the finished run whose worktree to remove." };
        var command = new Command("clean", "Remove the worktree of a finished run; its branch is kept.");
        command.Arguments.Add(runId);
        command.SetAction((parse, ct) => CleanAsync(context, parse.GetValue(runId), ct));
        return command;
    }

    private static Command BuildProceed(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the run that needs clarification." };
        var command = new Command("proceed", "Implement a run that needs clarification anyway, as a new run without investigation.");
        command.Arguments.Add(runId);
        command.SetAction((parse, ct) => ProceedAsync(context, parse.GetValue(runId), ct));
        return command;
    }

    private static Command BuildPr(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the succeeded run to open a pull request for." };
        var command = new Command("pr", "Push the branch of a succeeded run and open a draft pull request on the configured hosting provider with the evidence report.");
        command.Arguments.Add(runId);
        command.SetAction((parse, ct) => PrAsync(context, parse.GetValue(runId), ct));
        return command;
    }

    private static async Task<int> PrAsync(CliContext context, long runId, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, PrTimeout);
        try
        {
            var run = await client.OpenPullRequestAsync(runId, ct);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Opened draft pull request #{run.PullRequestId} for run #{runId}: {run.PullRequestUrl}");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildPrSync(CliContext context)
    {
        var runId = new Argument<long?>("run-id") { Description = "Id of one run to sync; every non-final pull request when left out.", Arity = ArgumentArity.ZeroOrOne };
        var command = new Command("pr-sync", "Read the current outcome of factory pull requests from Azure DevOps (read only).");
        command.Arguments.Add(runId);
        command.SetAction((parse, ct) => PrSyncAsync(context, parse.GetValue(runId), ct));
        return command;
    }

    private static async Task<int> PrSyncAsync(CliContext context, long? runId, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, PrTimeout);
        try
        {
            var result = await client.SyncPullRequestsAsync(runId, ct);
            if (result is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            foreach (var o in result.Synced)
            {
                var detail = "";
                if (o.Status == "completed")
                {
                    detail = o.MergedAsIs switch
                    {
                        true => ", merged as-is",
                        false => $", {o.HumanCommits} human commit(s), +{o.HumanLinesAdded} -{o.HumanLinesRemoved} lines",
                        _ => "",
                    };
                    if (o.RevertPrId is { } revert) detail += $", possible revert #{revert}";
                }
                context.Out.WriteLine($"Run #{o.RunId}: pull request {o.Status}{detail}{(o.Final ? " (final)" : "")}");
            }
            context.Out.WriteLine($"Synced {result.Synced.Count} pull request(s), {result.Failures.Count} failed.");
            foreach (var f in result.Failures)
                context.Err.WriteLine($"Run #{f.RunId}: {f.Message}");
            return result.Failures.Count > 0 ? ExitCodes.Error : ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static Command BuildProposal(CliContext context)
    {
        var runId = new Argument<long>("run-id") { Description = "Id of the run whose restated criteria to write." };
        var output = new Option<string>("--out") { Description = "File to write the proposal to; an existing file is overwritten.", Required = true };
        var command = new Command("proposal", "Write the restated acceptance criteria of a PBI run to a JSON file.");
        command.Arguments.Add(runId);
        command.Options.Add(output);
        command.SetAction((parse, ct) => ProposalAsync(context, parse.GetValue(runId), parse.GetValue(output)!, ct));
        return command;
    }

    private static Command BuildRules(CliContext context)
    {
        var repo = new Option<string?>("--repo") { Description = "Only the rules that apply to this configured repository." };
        var command = new Command("rules", "List the rules and check them. Needs no running factory.");
        command.Options.Add(repo);
        command.SetAction((parse, _) => Task.FromResult(Rules(context, parse.GetValue(repo))));
        return command;
    }

    private static Command BuildBench(CliContext context)
    {
        var command = new Command("bench", "Benchmark the factory by replaying fixed cases.");
        var check = new Command("check", "Validate the benchmark cases without running them. Needs no running factory.");
        check.SetAction((_, ct) => BenchCheckAsync(context, ct));
        command.Subcommands.Add(check);

        var cases = new Option<string[]>("--case") { Description = "Name of a case to run. Repeatable; every case when omitted.", AllowMultipleArgumentsPerToken = false };
        var k = new Option<int?>("--k") { Description = "Runs per case (default 3, at least 1)." };
        var label = new Option<string?>("--label") { Description = "A label stored with the benchmark." };
        var run = new Command("run", "Queue a benchmark: k runs of each selected case.");
        run.Options.Add(cases);
        run.Options.Add(k);
        run.Options.Add(label);
        run.SetAction((parse, ct) => BenchRunAsync(context, parse.GetValue(cases) ?? [], parse.GetValue(k), parse.GetValue(label), ct));
        command.Subcommands.Add(run);

        var statusId = new Argument<long?>("bench-id") { Description = "Benchmark to show; every benchmark when omitted.", Arity = ArgumentArity.ZeroOrOne };
        var status = new Command("status", "Show the benchmarks, or the items of one benchmark.");
        status.Arguments.Add(statusId);
        status.SetAction((parse, ct) => BenchStatusAsync(context, parse.GetValue(statusId), ct));
        command.Subcommands.Add(status);

        var reportId = new Argument<long>("bench-id") { Description = "Benchmark to report on." };
        var compare = new Option<long?>("--compare") { Description = "Another benchmark to compare with." };
        var report = new Command("report", "Show the configuration and the pass@k and pass^k results of a benchmark.");
        report.Arguments.Add(reportId);
        report.Options.Add(compare);
        report.SetAction((parse, ct) => BenchReportAsync(context, parse.GetValue(reportId), parse.GetValue(compare), ct));
        command.Subcommands.Add(report);

        var stopId = new Argument<long>("bench-id") { Description = "Benchmark whose queued and running runs to stop." };
        var stop = new Command("stop", "Stop the queued and running runs of a benchmark.");
        stop.Arguments.Add(stopId);
        stop.SetAction((parse, ct) => BenchStopAsync(context, parse.GetValue(stopId), ct));
        command.Subcommands.Add(stop);
        return command;
    }

    private static async Task<int> BenchStatusAsync(CliContext context, long? id, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            if (id is null)
            {
                BenchFormatter.WriteList(context.Out, await client.ListBenchesAsync(ct));
                return ExitCodes.Ok;
            }
            if (await client.GetBenchAsync(id.Value, ct) is not { } bench) return BenchNotFound(context, id.Value);
            BenchFormatter.WriteStatus(context.Out, bench);
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> BenchReportAsync(CliContext context, long id, long? compare, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, TimeSpan.FromMinutes(1));
        try
        {
            if (compare is null)
            {
                if (await client.GetBenchAsync(id, ct) is not { } bench) return BenchNotFound(context, id);
                BenchFormatter.WriteReport(context.Out, bench);
                return ExitCodes.Ok;
            }
            if (await client.CompareBenchAsync(id, compare.Value, ct) is not { } comparison)
            {
                context.Err.WriteLine($"Benchmark #{id} or #{compare.Value} not found.");
                return ExitCodes.Error;
            }
            BenchFormatter.WriteCompare(context.Out, comparison);
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> BenchStopAsync(CliContext context, long id, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, TimeSpan.FromMinutes(1));
        try
        {
            if (await client.StopBenchAsync(id, ct) is not { } stopped) return BenchNotFound(context, id);
            context.Out.WriteLine($"Benchmark #{id}: stopping {stopped.Stopped} run(s).");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static int BenchNotFound(CliContext context, long id)
    {
        context.Err.WriteLine($"Benchmark #{id} not found.");
        return ExitCodes.Error;
    }

    private static async Task<int> BenchRunAsync(CliContext context, string[] cases, int? k, string? label, CancellationToken ct)
    {
        if (k < 1)
        {
            context.Err.WriteLine("--k must be at least 1.");
            return ExitCodes.Error;
        }
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, TimeSpan.FromMinutes(2));
        try
        {
            var started = await client.StartBenchAsync(new BenchStartRequest(cases, k, label), ct);
            context.Out.WriteLine($"Benchmark #{started.BenchId} queued: {started.RunsQueued} runs.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> BenchCheckAsync(CliContext context, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        var folder = config.ResolveBenchPath(context.StateDirectory);
        var root = config.ResolveWorktreeRoot(context.StateDirectory);
        if (ConfigLoader.IsSameOrInsideFolder(folder, root) || ConfigLoader.IsSameOrInsideFolder(root, folder))
        {
            context.Err.WriteLine($"The benchmark folder '{folder}' and the worktree root '{root}' must not contain each other.");
            return ExitCodes.Error;
        }
        var load = await BenchCases.LoadAsync(folder, config, context.CreateWorkspaces(config), ct);
        foreach (var problem in load.Problems)
            context.Err.WriteLine($"Malformed: {problem.Case}: {problem.Reason}");
        if (load.Problems.Count == 0)
            context.Out.WriteLine(load.Cases.Count == 0 ? $"No cases in {folder}." : $"{load.Cases.Count} case(s) valid.");
        return load.Problems.Count > 0 ? ExitCodes.Error : ExitCodes.Ok;
    }

    private static Command BuildShutdown(CliContext context)
    {
        var command = new Command("shutdown", "Stop running agents and shut the factory down.");
        command.SetAction((_, ct) => ShutdownAsync(context, ct));
        return command;
    }

    private static async Task<int> StartAsync(CliContext context, bool noDashboard, CancellationToken ct)
    {
        try
        {
            return await StartCoreAsync(context, noDashboard, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ctrl+C before the factory finished starting: everything started has been disposed by now.
            return ExitCodes.Ok;
        }
    }

    private static async Task<int> StartCoreAsync(CliContext context, bool noDashboard, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);

        if (ConfigLoader.RulesWorktreeConflict(config, context.StateDirectory) is { } conflict)
        {
            context.Err.WriteLine($"Refusing to start: {conflict}");
            return ExitCodes.Error;
        }

        using (var probe = context.CreateClient(config.ApiPort, TimeSpan.FromSeconds(2)))
        {
            if (await probe.IsHealthyAsync(ct))
            {
                context.Err.WriteLine($"Factory is already running on port {config.ApiPort}.");
                return ExitCodes.AlreadyRunning;
            }
        }
        if (!PortIsFree(config.ApiPort))
        {
            context.Err.WriteLine(PortInUseMessage(config.ApiPort));
            return ExitCodes.Error;
        }

        foreach (var (name, repo) in config.Repos)
            if (!Directory.Exists(repo.Path))
                context.Err.WriteLine($"Warning: repository '{name}' path not found: {repo.Path}");

        foreach (var problem in RuleSet.Load(config.ResolveRules(context.StateDirectory)).Problems)
            context.Err.WriteLine($"Warning: rule file {problem.File}: {problem.Reason}");

        Directory.CreateDirectory(context.StateDirectory);
        await using var stateLock = TryLockState(context.StateDirectory);
        if (stateLock is null)
        {
            context.Err.WriteLine($"Cannot lock factory state at '{context.StateDirectory}'. Is another factory using it?");
            return ExitCodes.AlreadyRunning;
        }
        await using var store = new SqliteRunStore(Path.Combine(context.StateDirectory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();

        var blocking = (await store.ListRunsAsync()).Where(r => r.AgentBackend != config.AgentBackend
            && r.State is RunState.Queued or RunState.Running or RunState.Paused or RunState.Blocked or RunState.ReviewFailed)
            .Select(r => $"#{r.Id} ({r.State}, {r.AgentBackend})").ToList();
        if (blocking.Count != 0)
        {
            context.Err.WriteLine($"Cannot switch to '{config.AgentBackend}'. Unfinished runs: {string.Join(", ", blocking)}. "
                + "Start with their original backend and finish or stop them before switching.");
            return ExitCodes.Error;
        }

        var runner = context.CreateRunner(config);
        if (runner is PiAgentRunner piRunner)
        {
            var piFolder = PiAgentRunner.FactoryPiDirectory(context.StateDirectory);
            var worktrees = config.ResolveWorktreeRoot(context.StateDirectory);
            if (ConfigLoader.IsSameOrInsideFolder(piFolder, worktrees) ||
                ConfigLoader.IsSameOrInsideFolder(worktrees, piFolder))
            {
                context.Err.WriteLine("Refusing to start: the Pi profile/worker and worktree root must not overlap.");
                return ExitCodes.Error;
            }

            var check = await piRunner.CheckAsync(config.PiModelIds(), ct);
            if (!check.Success)
            {
                context.Err.WriteLine($"Pi is not ready: {check.Error}");
                return ExitCodes.Error;
            }
        }

        // Read once by FactoryApp.Build; a notifier that is also an IHostedService is started with the app.
        List<IRunNotifier> notifiers = [];
        // --no-dashboard means no container and no link.
        // The factory dials 127.0.0.1: podman publishes on 127.0.0.1 only and localhost tries ::1 first.
        using var logFactory = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Information));
        if (!noDashboard) notifiers.Add(new DashboardLink(new Uri($"http://127.0.0.1:{config.DashboardPort}"), store,
            logger: logFactory.CreateLogger<DashboardLink>()));
        var app = FactoryApp.Build(config, store, runner, context.CreateWorkspaces(config),
            context.CreateCommandRunner(config), notifiers,
            Path.Combine(context.StateDirectory, "work"), context.StateDirectory);
        await using var _ = app;

        try
        {
            await app.StartAsync(ct);
        }
        catch (IOException)
        {
            context.Err.WriteLine(PortInUseMessage(config.ApiPort));
            return ExitCodes.Error;
        }

        if (FactoryApp.FindNonLoopbackAddress(app) is { } wide)
        {
            await app.StopAsync(CancellationToken.None);
            context.Err.WriteLine($"Refusing to start: API would listen on a non-loopback address: {wide}");
            return ExitCodes.Error;
        }

        var banner = $"Factory running. API http://127.0.0.1:{config.ApiPort}";
        if (!noDashboard)
        {
            var warning = await context.Dashboard.EnsureRunningAsync(config, ct);
            if (warning is not null) context.Err.WriteLine($"Warning: {warning}");
            banner += $"  Dashboard http://localhost:{config.DashboardPort}";
        }
        context.Out.WriteLine($"{banner} (backend: {config.AgentBackend})");

        await app.WaitForShutdownAsync(ct);
        return ExitCodes.Ok;
    }

    private static FileStream? TryLockState(string stateDirectory)
    {
        try
        {
            return new FileStream(Path.Combine(stateDirectory, "host.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<int> SubmitAsync(CliContext context, int? pbi, string? title, string? snapshotFile,
        string? text, string? repo, string? issue, CancellationToken ct)
    {
        SubmitRequest? request = null;
        if (issue is not null)
        {
            if (pbi is not null || title is not null || snapshotFile is not null || text is not null)
            {
                context.Err.WriteLine("--issue cannot be combined with --pbi, --title, --snapshot-file, or --text.");
                return ExitCodes.Error;
            }
        }
        else if (text is not null && pbi is null && title is null && snapshotFile is null)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                context.Err.WriteLine("The text must not be empty.");
                return ExitCodes.Error;
            }
            request = new SubmitRequest("text", FirstLineTitle(text), text, repo);
        }
        else if (pbi is not null && snapshotFile is not null && text is null)
        {
            if (!File.Exists(snapshotFile))
            {
                context.Err.WriteLine($"Snapshot file not found: {snapshotFile}");
                return ExitCodes.Error;
            }
            var snapshot = await File.ReadAllTextAsync(snapshotFile, new UTF8Encoding(false), ct);
            request = new SubmitRequest($"pbi:{pbi}", title ?? PbiTitle(pbi.Value, snapshot), snapshot, repo);
        }
        else
        {
            context.Err.WriteLine("Use --text, --issue, or --pbi with --snapshot-file (and optionally --title).");
            return ExitCodes.Error;
        }

        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, issue is null ? null : TimeSpan.FromSeconds(45));
        try
        {
            var run = issue is null ? await client.SubmitAsync(request!, ct)
                : await client.SubmitGitHubIssueAsync(new SubmitGitHubIssueRequest(issue, repo), ct);
            context.Out.WriteLine($"Queued run #{run.Id}: {run.Title}");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> StatusAsync(CliContext context, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        var runs = await client.ListRunsAsync(ct);
        var evidence = new Dictionary<long, EvidenceDto>();
        foreach (var run in runs.Where(r => r.State == "ReviewFailed"))
        {
            try
            {
                if ((await client.GetRunAsync(run.Id, ct))?.Evidence is { } e) evidence[run.Id] = e;
            }
            catch (Exception ex) when (ex is FactoryApiException or HttpRequestException)
            {
                // The run line is still shown without its reviewer lines.
            }
        }
        StatusFormatter.Write(context.Out, runs, context.Time.GetUtcNow(), evidence);
        return ExitCodes.Ok;
    }

    private static async Task<int> StopAsync(CliContext context, long runId, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        switch (await client.StopRunAsync(runId, ct))
        {
            case StopOutcome.Stopping:
                context.Out.WriteLine($"Stopping run #{runId}.");
                return ExitCodes.Ok;
            case StopOutcome.NotFound:
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            default:
                context.Err.WriteLine($"Run #{runId} has already finished.");
                return ExitCodes.Error;
        }
    }

    private static async Task<int> CleanAsync(CliContext context, long runId, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, CleanTimeout);
        try
        {
            var run = await client.CleanRunAsync(runId, ct);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Removed worktree of run #{runId}. Branch {run.Branch} was kept.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> ProceedAsync(CliContext context, long runId, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var run = await client.ProceedRunAsync(runId, ct);
            if (run is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            context.Out.WriteLine($"Queued run #{run.Id}: {run.Title}");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
    }

    private static async Task<int> ProposalAsync(CliContext context, long runId, string file, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            var proposal = await client.GetProposalAsync(runId, ct);
            if (proposal is null)
            {
                context.Err.WriteLine($"Run #{runId} not found.");
                return ExitCodes.Error;
            }
            var json = System.Text.Json.JsonSerializer.Serialize(proposal,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true });
            await File.WriteAllTextAsync(file, json, new UTF8Encoding(false), ct);
            context.Out.WriteLine($"Wrote the proposal of run #{runId} to {file}.");
            return ExitCodes.Ok;
        }
        catch (FactoryApiException ex)
        {
            context.Err.WriteLine(ex.Message);
            return ExitCodes.Error;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Err.WriteLine($"Could not write {file}: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    private static int Rules(CliContext context, string? repo)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        string? canonical = null;
        if (repo is not null)
        {
            if (!config.TryGetRepo(repo, out var name, out _))
            {
                var known = config.Repos.Count == 0 ? "none" : string.Join(", ", config.Repos.Keys);
                context.Err.WriteLine($"Unknown repository '{repo}'. Configured repositories: {known}.");
                return ExitCodes.Error;
            }
            canonical = name;
        }

        var location = config.ResolveRules(context.StateDirectory);
        var set = RuleSet.Load(location);
        if (set.Rules.Count == 0 && set.Problems.Count == 0)
        {
            context.Out.WriteLine($"No rules in {location.Path}.");
            return ExitCodes.Ok;
        }

        static string Tag(IReadOnlyList<string> values) => values.Count == 0 ? "all" : string.Join(", ", values);
        foreach (var rule in set.Rules.Where(r => canonical is null || r.AppliesTo(canonical)).OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            context.Out.WriteLine($"{rule.Id}  {rule.Kind.ToString().ToLowerInvariant()}  {rule.Severity.ToString().ToLowerInvariant()}  " +
                $"repos: {Tag(rule.Repos)}  paths: {Tag(rule.Paths)}");
            foreach (var name in rule.Repos.Where(n => !config.TryGetRepo(n, out _, out _)))
                context.Out.WriteLine($"Note: {rule.Id}: repository '{name}' is not configured here.");
            foreach (var glob in rule.Paths.Where(RuleGlob.LooksUnanchored))
                context.Out.WriteLine($"Note: {rule.Id}: path '{glob}' matches only in the repository root; use '**/{glob}' for any depth.");
        }
        foreach (var problem in set.Problems)
            context.Err.WriteLine($"Malformed: {problem.File}: {problem.Reason}");
        return set.Problems.Count > 0 ? ExitCodes.Error : ExitCodes.Ok;
    }

    private static async Task<int> ShutdownAsync(CliContext context, CancellationToken ct)
    {
        var config = ConfigLoader.Load(context.StateDirectory);
        using var client = context.CreateClient(config.ApiPort, null);
        try
        {
            await client.ShutdownAsync(ct);
        }
        catch (Exception ex) when (ex is FactoryConnectionLostException or FactoryTimeoutException)
        {
            // The factory may have closed the connection while shutting down: confirm with one probe.
            using var probe = context.CreateClient(config.ApiPort, TimeSpan.FromSeconds(2));
            if (await probe.IsHealthyAsync(ct))
                throw;
        }
        context.Out.WriteLine("Factory is shutting down.");
        return ExitCodes.Ok;
    }

    /// <summary>The title from a "# PBI &lt;id&gt;: &lt;title&gt;" first line, else "PBI &lt;id&gt;".</summary>
    private static string PbiTitle(int pbi, string snapshot)
    {
        var firstLine = snapshot.Split('\n')[0].Trim();
        var match = PbiHeading.Match(firstLine);
        return match.Success && match.Groups[1].Value.Length > 0 ? match.Groups[1].Value : $"PBI {pbi}";
    }

    private static string FirstLineTitle(string text)
    {
        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        return firstLine.Length <= TitleLength ? firstLine : firstLine[..TitleLength];
    }

    private static string PortInUseMessage(int port) => $"Port {port} is in use by another program.";

    private static bool PortIsFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
