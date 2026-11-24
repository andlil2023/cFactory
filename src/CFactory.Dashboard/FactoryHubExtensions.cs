using CFactory.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard;

/// <summary>The factory-link wiring, shared by Program.cs and the tests so both exercise the same thing.</summary>
public static class FactoryHubExtensions
{
    // A run's detail (snapshot plus all output) comes back as one message.
    private const long MaxMessageBytes = 64 * 1024 * 1024;

    public static IServiceCollection AddFactoryHub(this IServiceCollection services)
    {
        services.AddSignalR(o => o.MaximumReceiveMessageSize = MaxMessageBytes);
        services.AddSingleton<FactoryStateStore>();
        services.AddSingleton<IRunDetailSource>(sp => sp.GetRequiredService<FactoryStateStore>());
        return services;
    }

    public static HubEndpointConventionBuilder MapFactoryHub(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapHub<FactoryHub>(HubContract.Path);
}
