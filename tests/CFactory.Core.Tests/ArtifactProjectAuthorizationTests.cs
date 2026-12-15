namespace CFactory.Core.Tests;

public class ArtifactProjectAuthorizationTests
{
    private static ArtifactGenerationConfig Config() => new()
    {
        Enabled = true,
        Projects = new() { ["app"] = new() { Project = "One.csproj", BaselineInputs = ["input/**"] } },
        AllowedDestinations = ["output/**"], AllowedExtensions = [".txt"], ProtectedPaths = ["output/secret.cs"],
        MaxCallsPerAttempt = 4, TimeoutSeconds = 121, MaxFiles = 33,
        MaxFileBytes = 100, MaxGenerationBytes = 200, MaxRunBytes = 300
    };

    private static ArtifactPolicySnapshot Restore(ArtifactGenerationConfig config)
    {
        var snapshot = ArtifactPolicySnapshot.Capture(config);
        return ArtifactPolicySnapshot.Restore(snapshot.Version, snapshot.Payload, snapshot.Revision);
    }

    [Fact]
    public void Live_identity_is_an_exact_per_call_veto()
    {
        var policy = Restore(Config());
        var live = Config();
        Assert.True(ArtifactProjectAuthorization.IsAllowed(policy, "app", live));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", null));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", live with { Enabled = false }));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", live with { Projects = new() }));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", live with { Projects = new() { ["app"] = new() { Project = "Other.csproj" } } }));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", live with { Projects = new() { ["app"] = new() { Project = "one.csproj" } } }));
        var insensitive = new Dictionary<string, ArtifactProject>(StringComparer.OrdinalIgnoreCase) { ["APP"] = new() { Project = "One.csproj" } };
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", live with { Projects = insensitive }));
        insensitive.Clear();
        insensitive.Add("app", new() { Project = "One.csproj" });
        Assert.True(ArtifactProjectAuthorization.IsAllowed(policy, "app", live with { Projects = insensitive }));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "APP", live with { Projects = new() { ["APP"] = new() { Project = "One.csproj" } } }));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "new", live with { Projects = new() { ["new"] = new() { Project = "One.csproj" } } }));
        Assert.False(ArtifactProjectAuthorization.IsAllowed(Restore(Config() with { Enabled = false }), "app", live));
        Assert.True(ArtifactProjectAuthorization.IsAllowed(policy, "app", live));
    }

    [Fact]
    public void Wider_live_settings_do_not_expand_captured_grants_or_limits()
    {
        var policy = Restore(Config());
        var live = Config() with
        {
            Projects = new() { ["app"] = new() { Project = "One.csproj", BaselineInputs = ["input/**", "extra/**"] } },
            AllowedDestinations = ["output/**", "extra/**"], AllowedExtensions = [".txt", ".md"],
            MaxCallsPerAttempt = 10, TimeoutSeconds = 500, MaxFiles = 100,
            MaxFileBytes = 1000, MaxGenerationBytes = 2000, MaxRunBytes = 3000
        };
        Assert.True(ArtifactProjectAuthorization.IsAllowed(policy, "app", live));
        Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateBaseline("app", "input/a"));
        Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateBaseline("app", "extra/a"));
        Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateOutput("output/a.txt"));
        Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateOutput("extra/a.txt"));
        Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateOutput("output/a.md"));
        var settings = policy.Settings;
        Assert.Equal((4, 121, 33, 100L, 200L, 300L), (settings.MaxCallsPerAttempt, settings.TimeoutSeconds, settings.MaxFiles, settings.MaxFileBytes, settings.MaxGenerationBytes, settings.MaxRunBytes));
    }

    [Fact]
    public void Denial_does_not_change_captured_protection_or_output_classification()
    {
        var policy = Restore(Config());
        var live = Config() with { Projects = new(), ProtectedPaths = [] };
        foreach (var current in new[] { live, Config() with { Enabled = false } })
        {
            Assert.False(ArtifactProjectAuthorization.IsAllowed(policy, "app", current));
            Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateProtection("output/secret.cs"));
            Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateProtection("output/safe.cs"));
            Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateOutput("output/secret.cs"));
        }
    }
}
