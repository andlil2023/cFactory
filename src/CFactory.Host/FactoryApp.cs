using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFactory.Host;

public static class FactoryApp
{
    /// <summary>Builds the loopback-only API plus the scheduler loop (a hosted service). Does not start it.</summary>
    public static WebApplication Build(FactoryConfig config, IRunStore store, IAgentRunner runner,
        IWorkspaceProvider workspaces, ICommandRunner commands, IEnumerable<IRunNotifier> notifiers, string workRoot, string stateDirectory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        // The port comes only from config.json: no Kestrel endpoints or URLs from environment, appsettings or arguments.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls($"http://127.0.0.1:{config.ApiPort}");

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

        // Read once, here. Notifiers that are also hosted services are started and stopped with the app.
        var notifierList = notifiers.ToList();
        foreach (var hosted in notifierList.OfType<IHostedService>())
            builder.Services.AddSingleton<IHostedService>(hosted);
        var notifier = new CompositeNotifier(notifierList);
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(new DtoMapper { Config = config });
        builder.Services.AddSingleton<IRunNotifier>(notifier);
        builder.Services.AddSingleton(workspaces);
        var prGate = new PullRequestGate();
        builder.Services.AddSingleton(prGate);
        builder.Services.AddSingleton(new PullRequestService(store, commands, config, prGate));
        builder.Services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("CFactory.PrSync");
            return new PullRequestSyncService(store, commands, config, TimeProvider.System,
                message => logger.LogWarning("{Message}", message), prGate);
        });
        builder.Services.AddHostedService(sp => new PrSyncScheduler(store, sp.GetRequiredService<PullRequestSyncService>(),
            prGate, config, TimeProvider.System,
            message => sp.GetRequiredService<ILoggerFactory>().CreateLogger("CFactory.PrSync").LogWarning("{Message}", message)));
        builder.Services.AddSingleton(new GitHubIssues(commands, stateDirectory));
        builder.Services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("CFactory.Scheduler");
            var pipelines = new PipelineSelector(store, workspaces, config, config.ResolveWorktreeRoot(stateDirectory),
                commands, config.ResolveRules(stateDirectory), config.ResolveReviewersPath(stateDirectory));
            IBenchGrader? grader = store is IBenchStore graderStore
                ? new BenchGrader(store, graderStore, commands, workspaces, config, stateDirectory)
                : null;
            return new RunScheduler(store, runner, pipelines, workspaces, config, notifier, workRoot,
                (context, ex) => logger.LogError(ex, "{Context}", context),
                log: message => logger.LogWarning("{Message}", message), grader: grader);
        });
        if (store is IBenchStore benchStore)
            builder.Services.AddSingleton(sp => new BenchService(benchStore, config, workspaces, stateDirectory,
                sp.GetRequiredService<RunScheduler>().Wake, runs: store,
                stopRun: async id => (await sp.GetRequiredService<RunActions>().StopAsync(id)).Success));
        builder.Services.AddSingleton<RunActions>();
        builder.Services.AddHostedService<SchedulerService>();

        var app = builder.Build();
        var actions = app.Services.GetRequiredService<RunActions>();
        foreach (var link in notifierList.OfType<DashboardLink>())
        {
            link.Actions = actions;
            link.Config = config;
            link.PiActivities = app.Services.GetRequiredService<RunScheduler>().PiActivities;
        }
        // Browsers can reach loopback: refuse cross-site requests (Origin) and DNS rebinding (foreign Host).
        var allowedHosts = new[] { $"127.0.0.1:{config.ApiPort}", $"localhost:{config.ApiPort}" };
        app.Use(async (context, next) =>
        {
            var host = context.Request.Host.ToString();
            if (context.Request.Headers.ContainsKey("Origin")
                || !allowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });
        MapRoutes(app);
        return app;
    }

    /// <summary>The first server address that is not exactly http://127.0.0.1:port, or null when all are loopback.</summary>
    public static string? FindNonLoopbackAddress(IEnumerable<string> addresses) =>
        addresses.FirstOrDefault(a => !Uri.TryCreate(a, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp || uri.Host != "127.0.0.1");

    /// <summary>Checks the addresses the started server actually bound.</summary>
    public static string? FindNonLoopbackAddress(WebApplication app) =>
        FindNonLoopbackAddress(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? []);

    private static (string? Name, RepoConfig? Repo, IResult? Error) ResolveSubmissionRepo(FactoryConfig config, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return (null, null, null);
        if (config.TryGetRepo(name, out var canonical, out var repo)) return (canonical, repo, null);
        var names = config.Repos.Count == 0 ? "none" : string.Join(", ", config.Repos.Keys);
        return (null, null, Results.BadRequest(new { error = $"Unknown repository '{name}'. Configured repositories: {names}." }));
    }

    private static void MapRoutes(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        api.MapPost("/runs", async (SubmitRequest? request, RunScheduler scheduler, DtoMapper mapper, FactoryConfig config) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Source)
                || string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.SnapshotText))
                return Results.BadRequest(new { error = "Source, title and snapshot text are required." });

            if (GitHubRepository.FromIssueUrl(request.Source) is not null)
                return Results.BadRequest(new { error = "Use --issue for GitHub issue submission." });
            var target = ResolveSubmissionRepo(config, request.Repo);
            if (target.Error is not null) return target.Error;
            if (target.Repo is not null && config.HostingFor(target.Repo) == GitHosting.GitHub
                && request.Source.StartsWith("pbi:", StringComparison.Ordinal))
                return Results.BadRequest(new { error = "Use --issue for a GitHub repository, or submit as text." });

            var run = await scheduler.SubmitAsync(request.Source, request.Title, request.SnapshotText, target.Name, target.Repo?.Path);
            return Results.Created($"/api/runs/{run.Id}", mapper.ToDto(run, []));
        });

        api.MapPost("/runs/github-issue", async (SubmitGitHubIssueRequest? request, GitHubIssues issues,
            RunScheduler scheduler, DtoMapper mapper, FactoryConfig config, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request?.Issue) || request.Issue.Length > 2048)
                return Results.BadRequest(new { error = "An issue number or GitHub issue URL is required." });
            var target = ResolveSubmissionRepo(config, request.Repo);
            if (target.Error is not null) return target.Error;
            try
            {
                var issue = await issues.ReadAsync(request.Issue.Trim(), target.Repo, config, ct);
                var run = await scheduler.SubmitAsync(issue.Url, issue.Title, issue.Text, target.Name, target.Repo?.Path);
                return Results.Created($"/api/runs/{run.Id}", mapper.ToDto(run, []));
            }
            catch (GitHubIssueRefusedException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (GitHubIssueFailedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        api.MapGet("/runs", async (IRunStore store, DtoMapper mapper) =>
        {
            var dtos = new List<RunDto>();
            foreach (var run in await store.ListRunsAsync())
                dtos.Add(mapper.ToDto(run, await store.ListExecutionsAsync(run.Id), await store.ListTasksAsync(run.Id)));
            return Results.Ok(dtos);
        });

        api.MapGet("/runs/{id:long}", async (long id, IRunStore store, DtoMapper mapper) =>
        {
            var detail = await mapper.BuildDetailAsync(store, id);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        api.MapGet("/runs/{id:long}/external-completion", async (long id, IRunStore store) =>
        {
            if (store is not IExternalCompletionStore reports)
                return Results.Json(new { error = RunActions.ExternalCompletionUnavailable }, statusCode: StatusCodes.Status501NotImplemented);
            var history = await DtoMapper.GetExternalCompletionAsync(reports, id);
            return history is null ? Results.NotFound() : Results.Ok(history);
        });

        api.MapPost("/runs/{id:long}/external-completion", async (long id, ExternalCompletionRequest? request, RunActions actions) =>
        {
            var outcome = await actions.SetExternalCompletionAsync(id, request);
            return outcome.Kind switch
            {
                RunActionKind.Ok => Results.Ok(outcome.ToDto()),
                RunActionKind.Invalid => Results.BadRequest(new { error = outcome.Message }),
                RunActionKind.NotFound => Results.NotFound(),
                RunActionKind.Refused => Results.Conflict(new { error = outcome.Message }),
                _ => Results.Json(new { error = outcome.Message }, statusCode: StatusCodes.Status501NotImplemented),
            };
        });

        api.MapGet("/runs/{id:long}/tasks/{taskNumber:int}/timeline", async (long id, int taskNumber, IRunStore store, DtoMapper mapper) =>
        {
            if (id <= 0 || taskNumber <= 0) return Results.BadRequest(new { error = "A positive run ID and task number are required." });
            if (store is not ITaskTimelineReader reader)
                return Results.Json(new { error = ReliabilityMapper.Unavailable }, statusCode: StatusCodes.Status501NotImplemented);
            var timeline = await TaskTimelineMapper.LoadAsync(reader, mapper, new(id, taskNumber));
            return timeline is null ? Results.NotFound() : Results.Ok(timeline);
        });

        api.MapGet("/runs/{id:long}/scorecard", async (long id, IRunStore store) =>
        {
            var scorecard = await MetricsMapper.GetScorecardAsync(store, id);
            return scorecard is null ? Results.NotFound() : Results.Ok(scorecard);
        });

        api.MapGet("/metrics", async (string? repo, string? model, string? since, string? until, bool? includeBench, IRunStore store) =>
        {
            // Legacy callers may supply blank bounds to request unfiltered metrics.
            var (query, error) = ParseMetricsQuery(repo, model,
                string.IsNullOrWhiteSpace(since) ? null : since,
                string.IsNullOrWhiteSpace(until) ? null : until, includeBench);
            return query is null ? Results.BadRequest(new { error }) : Results.Ok(await MetricsMapper.GetMetricsAsync(store, query));
        });

        api.MapGet("/metrics/reliability", async (string? repo, string? model, string? since, string? until, bool? includeBench, IRunStore store) =>
        {
            var (query, error) = ParseMetricsQuery(repo, model, since, until, includeBench);
            if (query is null) return Results.BadRequest(new { error });
            if (store is not IReliabilityReader reader)
                return Results.Json(new { error = ReliabilityMapper.Unavailable }, statusCode: StatusCodes.Status501NotImplemented);
            return Results.Ok(await ReliabilityMapper.GetReportAsync(reader, query));
        });

        api.MapGet("/metrics/reliability/cases", async (string? repo, string? model, string? since, string? until,
            bool? includeBench, ReliabilityFigure? figure, ReliabilityBasis? basis, int? isoYear, int? isoWeek,
            bool? finalReviewFixOnly, string? source, string? reason, string? state, string? legacyCause,
            ReliabilityCaseSort? sort, int? page, int? pageSize, IRunStore store) =>
        {
            var (filter, error) = ParseMetricsQuery(repo, model, since, until, includeBench);
            if (filter is null) return Results.BadRequest(new { error });
            if (figure is null) return Results.BadRequest(new { error = "A figure is required." });
            var query = new ReliabilityCaseQuery(filter, figure.Value, basis ?? ReliabilityBasis.All, isoYear, isoWeek,
                finalReviewFixOnly ?? false, source, reason, state, legacyCause, sort ?? ReliabilityCaseSort.Default,
                page ?? 1, pageSize ?? 50);
            if (ReliabilityCases.Validate(query) is { } validation) return Results.BadRequest(new { error = validation });
            if (store is not IReliabilityReader reader)
                return Results.Json(new { error = ReliabilityMapper.Unavailable }, statusCode: StatusCodes.Status501NotImplemented);
            return Results.Ok(await ReliabilityCases.LoadAsync(reader, query));
        });

        api.MapPost("/runs/{id:long}/stop", async (long id, RunActions actions) =>
        {
            var outcome = await actions.StopAsync(id);
            return outcome.Kind switch
            {
                RunActionKind.Ok => Results.Ok(),
                RunActionKind.NotFound => Results.NotFound(),
                _ => Results.Conflict(),
            };
        });

        api.MapPost("/runs/{id:long}/hold", async (long id, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.SetRunHeldAsync(id, true), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/unhold", async (long id, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.SetRunHeldAsync(id, false), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/resume", async (long id, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.ResumeAsync(id), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/fix", async (long id, FixRequest? request, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.FixAsync(id, request ?? new FixRequest([])), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/accept", async (long id, AcceptRequest? request, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.AcceptAsync(id, request?.Note), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/retry", async (long id, RetryRequest? request, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.RetryAsync(id, request?.Note, request?.Mode, request?.Source, request?.Model), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/unblock", async (long id, UnblockRequest? request, RunActions actions, DtoMapper mapper, IRunStore store) =>
            await ToResultAsync(await actions.UnblockAsync(id, request?.Note), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/clean", async (long id, RunActions actions, IRunStore store, DtoMapper mapper) =>
            await ToResultAsync(await actions.CleanAsync(id), StatusCodes.Status500InternalServerError,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/runs/{id:long}/proceed", async (long id, RunActions actions, DtoMapper mapper) =>
            await ToResultAsync(await actions.ProceedAsync(id), StatusCodes.Status500InternalServerError,
                run => Task.FromResult(Results.Created($"/api/runs/{run.Id}", mapper.ToDto(run, [])))));

        api.MapPost("/runs/{id:long}/pull-request", async (long id, RunActions actions, IRunStore store, DtoMapper mapper) =>
            await ToResultAsync(await actions.OpenPullRequestAsync(id), StatusCodes.Status502BadGateway,
                async run => Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)))));

        api.MapPost("/pr-sync", async (PullRequestSyncService sync, CancellationToken ct) =>
            Results.Ok(ToDto(await sync.SyncAllAsync(ct))));

        api.MapPost("/runs/{id:long}/pr-sync", async (long id, PullRequestSyncService sync, CancellationToken ct) =>
        {
            try
            {
                var result = await sync.SyncRunAsync(id, ct);
                return result is null ? Results.NotFound(new { error = $"Run #{id} not found." }) : Results.Ok(ToDto(result));
            }
            catch (PullRequestRefusedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        });

        api.MapGet("/runs/{id:long}/proposal", async (long id, IRunStore store, DtoMapper mapper) =>
        {
            var run = await store.GetRunAsync(id);
            if (run is null) return Results.NotFound();
            var (proposal, reason) = Proposal.For(run, await store.GetSpecificationAsync(id));
            return proposal is null ? Results.Conflict(new { error = reason }) : Results.Ok(mapper.ToDto(proposal));
        });

        api.MapPost("/bench", async (BenchStartRequest? request, IServiceProvider services, CancellationToken ct) =>
        {
            var service = services.GetService<BenchService>();
            if (service is null) return Results.Json(new { error = "This store does not support benchmarks." }, statusCode: 500);
            try
            {
                var started = await service.StartAsync(request?.Cases, request?.K, request?.Label, ct);
                return Results.Created($"/api/bench/{started.Bench.Id}", new BenchStartedDto(started.Bench.Id, started.RunsQueued));
            }
            catch (BenchStartException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapGet("/bench", async (IServiceProvider services) =>
        {
            var service = services.GetService<BenchService>();
            if (service is null) return NoBenchStore();
            return Results.Ok((await service.ListAsync()).Select(s => BenchMapper.ToDto(s)).ToList());
        });

        api.MapGet("/bench/{id:long}", async (long id, IServiceProvider services) =>
        {
            var service = services.GetService<BenchService>();
            if (service is null) return NoBenchStore();
            var report = await service.GetReportAsync(id);
            return report is null ? Results.NotFound(new { error = $"Benchmark #{id} not found." }) : Results.Ok(BenchMapper.ToDto(report));
        });

        api.MapGet("/bench/{id:long}/compare/{other:long}", async (long id, long other, IServiceProvider services) =>
        {
            var service = services.GetService<BenchService>();
            if (service is null) return NoBenchStore();
            var comparison = await service.CompareAsync(id, other);
            return comparison is null
                ? Results.NotFound(new { error = $"Benchmark #{id} or #{other} not found." })
                : Results.Ok(BenchMapper.ToDto(comparison));
        });

        api.MapPost("/bench/{id:long}/stop", async (long id, IServiceProvider services) =>
        {
            var service = services.GetService<BenchService>();
            if (service is null) return NoBenchStore();
            var stopped = await service.StopAsync(id);
            return stopped is null ? Results.NotFound(new { error = $"Benchmark #{id} not found." }) : Results.Ok(new BenchStopDto(stopped.Value));
        });

        api.MapPost("/shutdown",(HttpContext context, IHostApplicationLifetime lifetime) =>
        {
            // Stop only once the 202 has been sent.
            context.Response.OnCompleted(() =>
            {
                lifetime.StopApplication();
                return Task.CompletedTask;
            });
            return Results.Accepted();
        });
    }

    private static IResult NoBenchStore() =>
        Results.Json(new { error = "This store does not support benchmarks." }, statusCode: 500);

    private static (MetricsQuery? Query, string? Error) ParseMetricsQuery(
        string? repo, string? model, string? since, string? until, bool? includeBench)
    {
        if (!TryParseDate(since, out var sinceDate) || !TryParseDate(until, out var untilDate))
            return (null, "since and until must be dates: yyyy-mm-dd.");
        if (sinceDate > untilDate) return (null, ReliabilityMapper.ReversedDates);
        return (new MetricsQuery(string.IsNullOrWhiteSpace(repo) ? null : repo,
            string.IsNullOrWhiteSpace(model) ? null : model, sinceDate, untilDate, includeBench == true), null);
    }

    private static bool TryParseDate(string? text, out DateOnly? date)
    {
        date = null;
        if (text is null) return true;
        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed)) return false;
        date = parsed;
        return true;
    }

    private static PrSyncResultDto ToDto(PrSyncResult result) => new(
        [.. result.Synced.Select(o => new PrOutcomeDto(o.RunId, o.Status, o.CreatedAt, o.ClosedAt, o.MergedAsIs, o.HumanCommits,
            o.HumanLinesAdded, o.HumanLinesRemoved, o.RevertPrId, o.Final, o.SyncedAt))],
        [.. result.Failures.Select(f => new PrSyncFailureDto(f.RunId, f.Command, f.Message))]);

    private static async Task<IResult> ToResultAsync(RunActionOutcome outcome, int failedStatus, Func<Run, Task<IResult>> ok) =>
        outcome.Kind switch
        {
            RunActionKind.Ok => await ok(outcome.Run!),
            RunActionKind.NotFound => Results.NotFound(),
            RunActionKind.Refused => Results.Conflict(new { error = outcome.Message }),
            _ => Results.Json(new { error = outcome.Message }, statusCode: failedStatus),
        };

    private sealed class SchedulerService(RunScheduler scheduler) : BackgroundService
    {
        // On cancellation the loop stops running agents and marks their runs Stopped before returning.
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => scheduler.RunLoopAsync(stoppingToken);
    }
}
