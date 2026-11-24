using CFactory.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Host.Tests;

[CollectionDefinition("environment", DisableParallelization = true)]
public sealed class EnvironmentCollection;

[Collection("environment")]
public class LoopbackTests
{
    [Fact]
    public async Task Environment_endpoint_configuration_cannot_widen_the_listener()
    {
        var wide = TestPorts.Free();
        var saved = new Dictionary<string, string?>
        {
            ["Kestrel__Endpoints__Wide__Url"] = Environment.GetEnvironmentVariable("Kestrel__Endpoints__Wide__Url"),
            ["ASPNETCORE_URLS"] = Environment.GetEnvironmentVariable("ASPNETCORE_URLS"),
            ["DOTNET_URLS"] = Environment.GetEnvironmentVariable("DOTNET_URLS"),
        };
        try
        {
            Environment.SetEnvironmentVariable("Kestrel__Endpoints__Wide__Url", $"http://0.0.0.0:{wide}");
            Environment.SetEnvironmentVariable("ASPNETCORE_URLS", $"http://0.0.0.0:{wide}");
            Environment.SetEnvironmentVariable("DOTNET_URLS", $"http://0.0.0.0:{wide}");

            await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
            var addresses = factory.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            Assert.Equal([$"http://127.0.0.1:{factory.Config.ApiPort}"], addresses);
            Assert.Null(FactoryApp.FindNonLoopbackAddress(factory.App));

            using var tcp = new System.Net.Sockets.TcpClient();
            await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(() =>
                tcp.ConnectAsync(System.Net.IPAddress.Loopback, wide));
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Theory]
    [InlineData("http://0.0.0.0:5000", "http://0.0.0.0:5000")]
    [InlineData("http://127.0.0.1:5080", null)]
    [InlineData("http://localhost:5080", "http://localhost:5080")]
    public void Address_check_accepts_only_127_0_0_1(string address, string? offending) =>
        Assert.Equal(offending, FactoryApp.FindNonLoopbackAddress([address]));
}
