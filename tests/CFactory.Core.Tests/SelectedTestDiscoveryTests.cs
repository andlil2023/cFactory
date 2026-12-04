using CFactory.Core;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Client;

namespace CFactory.Core.Tests;

public sealed class SelectedTestDiscoveryTests
{
    [Fact]
    public void Empty_discovery_requires_the_target_to_be_fully_discovered()
    {
        var source = Path.GetFullPath("target.dll");
        var incomplete = new SelectedTestDiscovery.Handler(source);
        incomplete.HandleDiscoveryComplete(new DiscoveryCompleteEventArgs(0, false)
        {
            PartiallyDiscoveredSources = [source]
        }, null);
        Assert.False(incomplete.Completed);
        Assert.NotNull(incomplete.Error);
        Assert.Empty(incomplete.Tests);

        var notDiscovered = new SelectedTestDiscovery.Handler(source);
        notDiscovered.HandleDiscoveryComplete(new DiscoveryCompleteEventArgs(0, false)
        {
            NotDiscoveredSources = [source]
        }, null);
        Assert.False(notDiscovered.Completed);
        Assert.NotNull(notDiscovered.Error);

        var absentStatus = new SelectedTestDiscovery.Handler(source);
        absentStatus.HandleDiscoveryComplete(new DiscoveryCompleteEventArgs(0, false), null);
        Assert.False(absentStatus.Completed);
        Assert.NotNull(absentStatus.Error);

        var complete = new SelectedTestDiscovery.Handler(source);
        complete.HandleDiscoveryComplete(new DiscoveryCompleteEventArgs(0, false)
        {
            FullyDiscoveredSources = [source]
        }, null);
        Assert.True(complete.Completed);
        Assert.Null(complete.Error);
        Assert.Empty(complete.Tests);
    }
}
