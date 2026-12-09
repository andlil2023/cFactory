namespace CFactory.Core;

/// <summary>Private policy inputs keyed by repository run, independent of execution history.</summary>
public interface IRuleSnapshotStore
{
    /// <summary>Null means no capture. An empty set is a capture; unreadable data must fail, not return null.</summary>
    Task<RuleSnapshot?> GetRuleSnapshotAsync(long runId);

    /// <summary>Atomically capture on a miss, returning the committed definitions even if another writer won.</summary>
    Task<RuleSnapshot> CaptureRuleSnapshotAsync(long runId, RuleSnapshot candidate);
}
