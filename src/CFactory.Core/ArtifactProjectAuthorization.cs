namespace CFactory.Core;

/// <summary>Checks live project identity without granting or changing captured permissions.</summary>
public static class ArtifactProjectAuthorization
{
    public static bool IsAllowed(ArtifactPolicySnapshot capture, string alias, ArtifactGenerationConfig? live)
    {
        var captured = capture.Settings;
        if (!captured.Enabled || live?.Enabled != true || captured.Projects is null || live.Projects is null)
            return false;

        // Enumerate keys rather than using the dictionaries' potentially different comparers.
        var capturedProject = captured.Projects.FirstOrDefault(p => string.Equals(p.Key, alias, StringComparison.Ordinal)).Value;
        var liveProject = live.Projects.FirstOrDefault(p => string.Equals(p.Key, alias, StringComparison.Ordinal)).Value;
        return capturedProject?.Project is { } target && liveProject?.Project is { } liveTarget &&
            string.Equals(target, liveTarget, StringComparison.Ordinal);
    }
}
