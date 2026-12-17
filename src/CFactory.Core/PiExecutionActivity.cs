using System.Collections.Concurrent;

namespace CFactory.Core;

/// <summary>One transient slot per active Pi dispatch, scoped to the scheduler's store.</summary>
public sealed class PiExecutionActivities(TimeProvider? timeProvider = null)
{
    private readonly ConcurrentDictionary<long, PiExecutionActivity> active = new();
    public PiActivitySnapshot? GetSnapshot(long executionId) => active.TryGetValue(executionId, out var slot) ? slot.Snapshot : null;
    public DateTimeOffset GetUtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow();
    internal PiExecutionActivity Register(long executionId)
    {
        var slot = new PiExecutionActivity(timeProvider);
        if (!active.TryAdd(executionId, slot)) throw new InvalidOperationException("Duplicate Pi execution.");
        return slot;
    }
    internal void Remove(long executionId)
    {
        if (active.TryRemove(executionId, out var slot)) slot.Close();
    }
}

public sealed record PiActivitySnapshot(string? Phase, DateTimeOffset? PhaseStartedAt,
    DateTimeOffset? LastProgressAt, DateTimeOffset? LastHeartbeatAt,
    IReadOnlyList<string>? ActiveTools = null, int? RetryAttempt = null);

/// <summary>Times are host observations. A phase transition is not evidence of provider progress.</summary>
public sealed class PiExecutionActivity(TimeProvider? timeProvider = null)
{
    private readonly object gate = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private bool closed;
    private PiActivitySnapshot snapshot = new(null, null, null, null);
    public PiActivitySnapshot Snapshot { get { lock (gate) return snapshot; } }
    public void Publish(string? phase, string signal, IReadOnlyList<string>? tools, int? retry)
    {
        lock (gate)
        {
            if (closed) return;
            var now = clock.GetUtcNow();
            snapshot = signal == "heartbeat" ? snapshot with { LastHeartbeatAt = now } : new(phase,
                // Every waiting transition is a new invocation, even if a buffered end was not observed.
                phase is null ? null : phase == snapshot.Phase && phase != "waiting" ? snapshot.PhaseStartedAt : now,
                signal == "progress" ? now : snapshot.LastProgressAt, snapshot.LastHeartbeatAt, tools, retry);
        }
    }
    public void Close() { lock (gate) closed = true; }
}
