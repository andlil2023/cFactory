namespace CFactory.Core;

public enum ArtifactPolicyOrigin { Native, PostUpgradeBaseline }

public sealed record ArtifactPolicyCapture(ArtifactPolicySnapshot Policy, ArtifactPolicyOrigin Origin, DateTimeOffset CapturedAt);

public interface IArtifactPolicyStore
{
    Task<ArtifactPolicyCapture?> GetArtifactPolicyAsync(long runId);
    Task<ArtifactPolicyCapture> CaptureArtifactPolicyAsync(long runId, ArtifactPolicySnapshot candidate);
}
