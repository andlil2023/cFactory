using CFactory.Contracts;

namespace CFactory.Dashboard;

public sealed record ExecutionActivitySample(ExecutionActivityDto Activity, long ReceivedAt)
{
    public DateTimeOffset? Now(TimeProvider clock) => Activity.ObservedAt is { } observed
        ? observed + clock.GetElapsedTime(ReceivedAt) : null;
}

/// <summary>Presentation only. Liveness and confirmed provider progress are independent observations.</summary>
public static class ExecutionActivityView
{
    public static bool IsLive(ExecutionDto execution) => execution is
        { AgentBackend: "pi", Role: not "factory", State: "Running", FinishedAt: null };

    public static string Phase(ExecutionActivityDto? activity) => activity?.Phase switch
    {
        "tools" => "Tools", "waiting" => "Waiting for provider", "streaming" => "Provider streaming",
        "backoff" => "Retry backoff", _ => "Unknown"
    };

    public static string Elapsed(DateTimeOffset? start, DateTimeOffset? now) =>
        start is { } from && now is { } to && to >= from ? Elapsed(to - from) : "Unknown";

    private static string Elapsed(TimeSpan elapsed) => $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

    public static string Liveness(ExecutionActivityDto? activity, DateTimeOffset? now)
    {
        if (activity is not { LastHeartbeatAt: { } beat, HeartbeatIntervalSeconds: > 0 } || now is null || now < beat)
            return "Unknown";
        return now - beat >= TimeSpan.FromSeconds(3L * activity.HeartbeatIntervalSeconds.Value) ? "Stale" : "Responsive";
    }

    public static bool Warn(ExecutionActivityDto? activity, DateTimeOffset? now)
    {
        if (activity is not { Phase: "waiting" or "streaming", PhaseStartedAt: { } start, ActiveTools.Count: 0,
            ProviderSilenceWarningSeconds: > 0 } || now is null) return false;
        var baseline = activity.LastProgressAt is { } progress && progress > start ? progress : start;
        return now - baseline >= TimeSpan.FromSeconds(activity.ProviderSilenceWarningSeconds.Value);
    }
}
