namespace CFactory.Contracts;

/// <summary>Names shared by the factory's SignalR client and the dashboard's hub.</summary>
public static class HubContract
{
    public const string Path = "/factoryhub";

    // Both ends use these: each side pings every KeepAliveInterval and drops a peer silent for ClientTimeoutInterval.
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ClientTimeoutInterval = TimeSpan.FromSeconds(10);

    // factory -> dashboard (hub methods)
    public const string FactoryState = "FactoryState";
    public const string RunChanged = "RunChanged";
    public const string OutputAppended = "OutputAppended";

    // dashboard -> factory (client result invocation)
    public const string GetRunDetail = "GetRunDetail";
    public const string GetExecutionActivity = "GetExecutionActivity";
    public const string GetRunPolicyChunk = "GetRunPolicyChunk";
    public const string GetExternalCompletion = "GetExternalCompletion";
    public const string ListExternalCompletionRevisions = "ListExternalCompletionRevisions";
    public const string GetExternalCompletionNoteChunk = "GetExternalCompletionNoteChunk";
    public const string SetExternalCompletion = "SetExternalCompletion";
    public const string GetScorecard = "GetScorecard";
    public const string GetMetrics = "GetMetrics";
    public const string GetReliabilityReport = "GetReliabilityReport";
    public const string GetReliabilityCases = "GetReliabilityCases";
    public const string GetTaskTimeline = "GetTaskTimeline";
    public const string StopRun = "StopRun";
    public const string HoldRun = "HoldRun";
    public const string UnholdRun = "UnholdRun";
    public const string ResumeRun = "ResumeRun";
    public const string FixRun = "FixRun";
    public const string AcceptRun = "AcceptRun";
    public const string RetryRun = "RetryRun";
    public const string UnblockRun = "UnblockRun";
    public const string ProceedRun = "ProceedRun";
    public const string CleanRun = "CleanRun";
    public const string OpenPullRequest = "OpenPullRequest";
}
