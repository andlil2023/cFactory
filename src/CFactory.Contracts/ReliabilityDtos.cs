namespace CFactory.Contracts;

// A missing state is not a withdrawal. The host requires an explicit true or false.
public sealed record ExternalCompletionRequest(bool? Reported, string? Note = null);

public sealed record ExternalCompletionRevisionDto(long Id, bool Reported, string? Note, DateTimeOffset CreatedAt);

/// <summary>Oldest revision first. An empty history means Not reported; a missing response does not.</summary>
public sealed record ExternalCompletionHistoryDto(long RunId, IReadOnlyList<ExternalCompletionRevisionDto> Revisions)
{
    public bool Reported => Revisions.Count > 0 && Revisions[^1].Reported;
}

/// <summary>Current marker without note text. A null response is not a negative report.</summary>
public sealed record ExternalCompletionMarkerDto(long RunId, long? LatestRevisionId, bool Reported);

/// <summary>Start after ID 0, with ThroughRevisionId from the marker; keep that upper bound for every page.</summary>
public sealed record ExternalCompletionPageQuery(long RunId, long AfterRevisionId, long ThroughRevisionId);

public sealed record ExternalCompletionRevisionHeaderDto(long Id, bool Reported, DateTimeOffset CreatedAt, int? NoteUtf8Length);

/// <summary>Oldest first; pass NextAfterRevisionId to get the next page, or stop when it is null.</summary>
public sealed record ExternalCompletionPageDto(IReadOnlyList<ExternalCompletionRevisionHeaderDto> Revisions, long? NextAfterRevisionId);

/// <summary>
/// Requests a bounded byte array (null for a missing note, wrong run/revision or out-of-range offset).
/// Start at zero and advance by bytes returned, up to NoteUtf8Length. Decode the joined bytes as UTF-8,
/// not individual chunks: a multibyte character can straddle the boundary.
/// </summary>
public sealed record ExternalCompletionNoteQuery(long RunId, long RevisionId, int Offset);
