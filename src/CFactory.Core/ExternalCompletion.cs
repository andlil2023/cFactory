namespace CFactory.Core;

public sealed record ExternalCompletionIntent(bool? Reported, string? Note = null);

public sealed record ExternalCompletionRevision(long Id, bool Reported, string? Note, DateTimeOffset CreatedAt);

/// <summary>Revisions for one run, ordered oldest to newest by revision ID.</summary>
public sealed record ExternalCompletionHistory(long RunId, IReadOnlyList<ExternalCompletionRevision> Revisions)
{
    public ExternalCompletionRevision? Latest => Revisions.Count == 0 ? null : Revisions[^1];
    public bool Reported => Latest?.Reported ?? false;
}

public sealed record ExternalCompletionMarker(long RunId, long? LatestRevisionId, bool Reported);

public sealed record ExternalCompletionRevisionHeader(long Id, bool Reported, DateTimeOffset CreatedAt, int? NoteUtf8Length);

public enum ExternalCompletionWriteResult { Changed, Unchanged, InvalidIntent, RunNotFound, Ineligible }

/// <summary>Optional persistence capability; independent of execution and run interventions.</summary>
public interface IExternalCompletionStore
{
    /// <summary>Returns null for a missing run, and empty history for a run with no reports.</summary>
    Task<ExternalCompletionHistory?> GetExternalCompletionAsync(long runId);

    Task<ExternalCompletionMarker?> GetExternalCompletionMarkerAsync(long runId);

    Task<IReadOnlyList<ExternalCompletionRevisionHeader>> ListExternalCompletionRevisionsAsync(
        long runId, long afterRevisionId, long throughRevisionId, int limit);

    Task<byte[]?> ReadExternalCompletionNoteChunkAsync(long runId, long revisionId, int offset, int limit);

    Task<ExternalCompletionWriteResult> SetExternalCompletionAsync(long runId, ExternalCompletionIntent? intent);
}
