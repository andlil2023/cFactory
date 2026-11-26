using CFactory.Contracts;
using CFactory.Core;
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
        builder.Services.AddSingleton(new DtoMapper());
        builder.Services.AddSingleton<IRunNotifier>(notifier);
        builder.Services.AddSingleton(workspaces);
        builder.Services.AddSingleton(new PullRequestService(store, commands, config));
        builder.Services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("CFactory.Scheduler");
            var pipelines = new PipelineSelector(store, workspaces, config, config.ResolveWorktreeRoot(stateDirectory),
                commands, config.ResolveRules(stateDirectory));
            return new RunScheduler(store, runner, pipelines, workspaces, config, notifier, workRoot,
                (context, ex) => logger.LogError(ex, "{Context}", context),
                log: message => logger.LogWarning("{Message}", message));
        });
        builder.Services.AddHostedService<SchedulerService>();

        var app = builder.Build();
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

    private static void MapRoutes(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        api.MapPost("/runs", async (SubmitRequest? request, RunScheduler scheduler, DtoMapper mapper, FactoryConfig config) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Source)
                || string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.SnapshotText))
                return Results.BadRequest(new { error = "Source, title and snapshot text are required." });

            string? repoName = null, repoPath = null;
            if (!string.IsNullOrWhiteSpace(request.Repo))
            {
                if (!config.TryGetRepo(request.Repo, out var canonical, out var repo))
                {
                    var names = config.Repos.Count == 0 ? "none" : string.Join(", ", config.Repos.Keys);
                    return Results.BadRequest(new { error = $"Unknown repository '{request.Repo}'. Configured repositories: {names}." });
                }
                repoName = canonical;
                repoPath = repo.Path;
            }

            var run = await scheduler.SubmitAsync(request.Source, request.Title, request.SnapshotText, repoName, repoPath);
            return Results.Created($"/api/runs/{run.Id}", mapper.ToDto(run, []));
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

        api.MapPost("/runs/{id:long}/stop", async (long id, IRunStore store, RunScheduler scheduler) =>
        {
            var run = await store.GetRunAsync(id);
            if (run is null) return Results.NotFound();
            if (run.State is not (RunState.Queued or RunState.Running or RunState.Paused)) return Results.Conflict();
            return await scheduler.StopAsync(id) ? Results.Ok() : Results.Conflict();
        });

        api.MapPost("/runs/{id:long}/resume", async (long id, RunScheduler scheduler, DtoMapper mapper, IRunStore store) =>
        {
            try
            {
                var run = await scheduler.ResumeAsync(id);
                return run is null
                    ? Results.NotFound()
                    : Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)));
            }
            catch (ProceedRefusedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        });

        api.MapPost("/runs/{id:long}/clean", async (long id, IRunStore store, IWorkspaceProvider provider,
            IRunNotifier notifier, DtoMapper mapper) =>
        {
            var run = await store.GetRunAsync(id);
            if (run is null) return Results.NotFound();
            if (run.State is RunState.Queued or RunState.Running)
                return Results.Conflict(new { error = $"Run #{id} is still {run.State}." });
            if (run.WorktreePath is null || run.RepoPath is null)
                return Results.Conflict(new { error = $"Run #{id} has no worktree." });

            try
            {
                await provider.RemoveAsync(run.RepoPath, run.WorktreePath, run.Branch, CancellationToken.None);
            }
            catch (WorkspaceException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
            var cleaned = await store.ClearRunWorktreeAsync(id);
            await notifier.RunChangedAsync(cleaned);
            return Results.Ok(mapper.ToDto(cleaned, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)));
        });

        api.MapPost("/runs/{id:long}/proceed", async (long id, RunScheduler scheduler, DtoMapper mapper) =>
        {
            try
            {
                var run = await scheduler.ProceedAsync(id);
                return run is null ? Results.NotFound() : Results.Created($"/api/runs/{run.Id}", mapper.ToDto(run, []));
            }
            catch (ProceedRefusedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        });

        api.MapPost("/runs/{id:long}/pull-request", async (long id, IRunStore store, PullRequestService pullRequests,
            IRunNotifier notifier, DtoMapper mapper, FactoryConfig config) =>
        {
            try
            {
                var run = await pullRequests.OpenAsync(id, async () =>
                {
                    var detail = await mapper.BuildDetailAsync(store, id);
                    return PullRequestDescription.Build(detail!, $"http://localhost:{config.DashboardPort}/runs/{id}");
                });
                if (run is null) return Results.NotFound();
                await notifier.RunChangedAsync(run);
                return Results.Ok(mapper.ToDto(run, await store.ListExecutionsAsync(id), await store.ListTasksAsync(id)));
            }
            catch (PullRequestRefusedException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (PullRequestFailedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        api.MapGet("/runs/{id:long}/proposal", async (long id, IRunStore store, DtoMapper mapper) =>
        {
            var run = await store.GetRunAsync(id);
            if (run is null) return Results.NotFound();
            var (proposal, reason) = Proposal.For(run, await store.GetSpecificationAsync(id));
            return proposal is null ? Results.Conflict(new { error = reason }) : Results.Ok(mapper.ToDto(proposal));
        });

        api.MapPost("/shutdown", (HttpContext context, IHostApplicationLifetime lifetime) =>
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

    private sealed class SchedulerService(RunScheduler scheduler) : BackgroundService
    {
        // On cancellation the loop stops running agents and marks their runs Stopped before returning.
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => scheduler.RunLoopAsync(stoppingToken);
    }
}
