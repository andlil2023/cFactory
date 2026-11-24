using CFactory.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CFactory.Dashboard.Tests;

public class HubOptionsTests
{
    private static ServiceProvider BuildLikeProgram()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddFactoryHub();
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Short_timeouts_apply_to_the_factory_hub_only_not_to_Blazor_circuits()
    {
        using var provider = BuildLikeProgram();

        // Blazor's ComponentHub copies the global options; browsers ping every 15 s, so these must stay at the defaults.
        var global = provider.GetRequiredService<IOptions<HubOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(30), global.ClientTimeoutInterval ?? TimeSpan.FromSeconds(30)); // unset means the framework default
        Assert.Equal(TimeSpan.FromSeconds(15), global.KeepAliveInterval ?? TimeSpan.FromSeconds(15));

        var factory = provider.GetRequiredService<IOptions<HubOptions<FactoryHub>>>().Value;
        Assert.Equal(HubContract.ClientTimeoutInterval, factory.ClientTimeoutInterval);
        Assert.Equal(HubContract.KeepAliveInterval, factory.KeepAliveInterval);
    }

    [Fact]
    public void Factory_client_pings_more_often_than_the_hub_times_out_and_waits_longer_than_the_hub_pings()
    {
        // Client pings every KeepAliveInterval and the hub drops a silent client after ClientTimeoutInterval;
        // the hub pings every KeepAliveInterval and the client's ServerTimeout is HubContract.ClientTimeoutInterval.
        Assert.True(HubContract.ClientTimeoutInterval >= HubContract.KeepAliveInterval * 2);
    }
}
