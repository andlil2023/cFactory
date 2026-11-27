namespace CFactory.Contracts;

/// <summary>Cases is empty or null for every case; K null gives the default.</summary>
public sealed record BenchStartRequest(IReadOnlyList<string>? Cases = null, int? K = null, string? Label = null);

public sealed record BenchStartedDto(long BenchId, int RunsQueued);
