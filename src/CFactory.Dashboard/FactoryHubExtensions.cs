using CFactory.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CFactory.Dashboard;

/// <summary>The factory-link wiring, shared by Program.cs and the tests so both exercise the same thing.</summary>
public static class FactoryHubExtensions
{
    // A run's detail (snapshot plus all output) comes back as one message.
    private const long MaxMessageBytes = 64 * 1024 * 1024;

    public static IServiceCollection AddFactoryHub(this IServiceCollection services)
    {
        services.AddSignalR(o => o.MaximumReceiveMessageSize = MaxMessageBytes)
            .AddHubOptions<FactoryHub>(o =>
            {
                // A half-open factory connection blocks a newcomer until the server drops it: keep that to about 10 s.
                // Only for this hub: Blazor's circuit hub copies the global options, and browsers ping every 15 s.
                o.KeepAliveInterval = HubContract.KeepAliveInterval;
                o.ClientTimeoutInterval = HubContract.ClientTimeoutInterval;
            });
        services.AddSingleton<FactoryStateStore>();
        services.AddSingleton<IRunDetailSource>(sp => sp.GetRequiredService<FactoryStateStore>());
        services.AddSingleton<IMetricsSource>(sp => sp.GetRequiredService<FactoryStateStore>());
        services.AddSingleton<IRunActionSource>(sp => sp.GetRequiredService<FactoryStateStore>());
        services.AddSingleton<IReliabilitySource>(sp => sp.GetRequiredService<FactoryStateStore>());
        services.AddSingleton<ITaskTimelineSource>(sp => sp.GetRequiredService<FactoryStateStore>());
        services.AddSingleton<IReliabilityMetricsSource>(sp => sp.GetRequiredService<FactoryStateStore>());
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    /// <summary>
    /// The factory client sends no Origin; a browser page that tries to reach the hub does. Refuse it.
    /// Add before everything else in the pipeline so nothing answers the request first.
    /// </summary>
    public static IApplicationBuilder UseFactoryHubGuard(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(HubContract.Path) && context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });

    /// <summary>
    /// Only the dashboard's own page may drive the Blazor circuit: refuse a /_blazor request whose Origin
    /// is present and is not this request's own scheme://host:port.
    /// </summary>
    public static IApplicationBuilder UseBlazorOriginGuard(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/_blazor")
                && context.Request.Headers.TryGetValue("Origin", out var origin))
            {
                var own = context.Request.Scheme + "://" + context.Request.Host;
                if (!string.Equals(origin.ToString(), own, StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next();
        });

    public static HubEndpointConventionBuilder MapFactoryHub(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapHub<FactoryHub>(HubContract.Path);
}
