using System.Security.Cryptography;
using System.Text.Json;
using CFactory.Core;

namespace CFactory.Host;

// A private write-ahead receipt, not a second source of publication truth. The host
// owns this root exclusively. Never infer ownership from a digest-shaped name.
internal sealed record ArtifactPublication(string Generation, string Original, string Digest,
    Guid DirectoryId, Guid[] Files)
{
    private static string Prefix(long run) => FormattableString.Invariant($"pending-{run}-");

    internal static VerifiedArtifactDirectory.Entry Record(VerifiedArtifactDirectory storage,
        PrivateArtifactCandidate candidate, long run, string generation, string digest)
    {
        var receipt = new ArtifactPublication(generation, candidate.Id, digest, candidate.DirectoryId, candidate.OwnedFiles);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        string name = Prefix(run) + Convert.ToHexStringLower(SHA256.HashData(bytes));
        Guid identity = default;
        try
        {
            using var stream = storage.CreateScratchPayload(name, id => identity = id);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return new(name, identity);
        }
        catch
        {
            if (identity != Guid.Empty) storage.DeleteOwnedScratchPayload(name, identity);
            throw;
        }
    }

    internal static void Reconcile(VerifiedArtifactDirectory storage, long run,
        IReadOnlyList<GenerationHistoryRecord> history, int maxFiles)
    {
        var prefix = Prefix(run);
        var entries = storage.EnumerateEntries().ToArray();
        foreach (var marker in entries.Where(e => e.Name.StartsWith(prefix, StringComparison.Ordinal) &&
            ArtifactRunBudget.IsDigest(e.Name[prefix.Length..])))
        {
            ArtifactPublication? receipt = null;
            using (var file = VerifiedArtifactFile.Open(storage, marker))
            {
                file.WithReadStream(stream =>
                {
                    if (stream.Length > 4096L + 40L * maxFiles) throw new InvalidDataException("Oversized publication receipt.");
                    if (Convert.ToHexStringLower(SHA256.HashData(stream)) != marker.Name[prefix.Length..])
                        throw new InvalidDataException("Incomplete publication receipt.");
                    stream.Position = 0;
                    receipt = JsonSerializer.Deserialize<ArtifactPublication>(stream);
                });
            }
            if (receipt is not { Files.Length: > 0 } || !ArtifactRunBudget.IsDigest(receipt.Digest) ||
                !Guid.TryParseExact(receipt.Original, "N", out _) || receipt.DirectoryId == Guid.Empty || receipt.Files.Contains(Guid.Empty))
                throw new InvalidDataException("Invalid publication receipt.");
            var row = history.SingleOrDefault(r => r.GenerationId == receipt.Generation && r.RunId == run);
            if (row is null || (row.FinishedAt is null) != (row.Result is null)) continue;
            if (!history.Any(r => r.Result?.ManifestHash == receipt.Digest))
            {
                var entry = entries.SingleOrDefault(e => e.FileId == receipt.DirectoryId &&
                    (e.Name == receipt.Original || e.Name == receipt.Digest));
                if (entry.FileId != Guid.Empty)
                {
                    var candidate = new PrivateArtifactCandidate(storage, entry.Name, entry.FileId, receipt.Files);
                    try { candidate.Dispose(); }
                    catch (PrivateArtifactCandidate.CleanupPendingException)
                    {
                        // The receipt keeps retry authority even across host restarts.
                        candidate.Retain();
                        candidate.Dispose();
                        throw;
                    }
                }
            }
            storage.DeleteOwnedScratchPayload(marker.Name, marker.FileId);
        }
    }
}
