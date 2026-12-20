using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CFactory.Core;

namespace CFactory.Host;

/// <summary>Reconstructs usage from ledger winners while the sealer holds the run gate.</summary>
internal static class ArtifactRunBudget
{
    internal static bool IsDigest(string? text) => text is { Length: 64 } &&
        text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool TryGetRemaining(IReadOnlyList<GenerationHistoryRecord> history,
        VerifiedArtifactDirectory storage, long limit, CancellationToken cancellationToken, out long remaining)
    {
        remaining = 0;
        try
        {
            var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in history)
            {
                if ((row.FinishedAt is null) != (row.Result is null)) return false;
                if (row.Result is not { Outcome: GenerationOutcome.Sealed } result) continue;
                if (!IsDigest(result.ManifestHash) || !required.Add(result.ManifestHash!)) return false;
            }

            long used = 0;
            if (required.Count != 0)
            {
                // Only ledger digests select candidate names. Other sets (including
                // unpublished candidates) are never opened, regardless of their contents.
                var found = new Dictionary<string, VerifiedArtifactDirectory.Entry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in storage.EnumerateEntries())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (required.Contains(entry.Name) && (!IsDigest(entry.Name) || !found.TryAdd(entry.Name, entry)))
                        return false;
                }
                if (found.Count != required.Count) return false;

                byte[] buffer = new byte[64 * 1024];
                foreach (var entry in found.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var candidate = storage.OpenChildDirectory(entry.Name, entry.FileId);
                    used = checked(used + VerifySet(candidate, entry.Name, buffer, cancellationToken));
                    if (used > limit) return false;
                }
            }
            remaining = checked(limit - used);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Win32Exception or JsonException or OverflowException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static long VerifySet(VerifiedArtifactDirectory candidate, string digest, byte[] buffer,
        CancellationToken cancellationToken)
    {
        const string manifestName = "manifest.json";
        // Use the enumeration identity to bind the relative open, not just the spelling.
        VerifiedArtifactDirectory.Entry manifestEntry = default;
        foreach (var entry in candidate.EnumerateEntries())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Name != manifestName) continue;
            manifestEntry = entry;
            break;
        }
        if (manifestEntry.FileId == Guid.Empty) throw new InvalidDataException("Sealed manifest is unavailable.");

        long used = 0;
        using var manifestFile = VerifiedArtifactFile.Open(candidate, manifestEntry);
        manifestFile.WithReadStream(stream =>
        {
            VerifyBytes(stream, stream.Length, digest, buffer, cancellationToken);
            stream.Position = 0;
            var manifest = JsonSerializer.Deserialize<Manifest>(stream);
            if (manifest is not { Version: 1, Entries.Length: > 0 } || !Guid.TryParseExact(manifest.CandidateId, "N", out _))
                throw new InvalidDataException("Invalid candidate manifest.");
            used = VerifyInventory(candidate, manifestEntry, manifest.Entries, buffer, cancellationToken);
        });
        return used;
    }

    private static long VerifyInventory(VerifiedArtifactDirectory candidate, VerifiedArtifactDirectory.Entry manifestEntry,
        ManifestEntry[] entries, byte[] buffer, CancellationToken cancellationToken)
    {
        var expected = new Dictionary<string, ManifestEntry>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (entry is null || entry.Payload != i.ToString("D8", CultureInfo.InvariantCulture) ||
                !ArtifactPathPolicy.IsValidPath(entry.Name) || !names.Add(entry.Name) || entry.Size < 0 || !IsDigest(entry.Sha256))
                throw new InvalidDataException("Invalid manifest entry.");
            expected.Add(entry.Payload, entry);
        }

        long used = 0;
        bool sawManifest = false;
        foreach (var entry in candidate.EnumerateEntries())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry == manifestEntry && !sawManifest)
            {
                sawManifest = true;
                continue;
            }
            if (!expected.Remove(entry.Name, out var payload))
                throw new InvalidDataException("Unexpected private candidate entry.");
            using var file = VerifiedArtifactFile.Open(candidate, entry);
            file.WithReadStream(stream => VerifyBytes(stream, payload.Size, payload.Sha256, buffer, cancellationToken));
            used = checked(used + payload.Size);
        }
        if (!sawManifest || expected.Count != 0) throw new InvalidDataException("Incomplete private candidate.");
        return used;
    }

    private static void VerifyBytes(Stream stream, long length, string digest, byte[] buffer, CancellationToken cancellationToken)
    {
        if (stream.Length != length) throw new InvalidDataException("Candidate file length differs from its manifest.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long readTotal = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readTotal = checked(readTotal + read);
            if (readTotal > length) throw new InvalidDataException("Candidate file grew during verification.");
            hash.AppendData(buffer, 0, read);
        }
        if (readTotal != length || Convert.ToHexStringLower(hash.GetHashAndReset()) != digest)
            throw new InvalidDataException("Candidate file digest or length differs from its reference.");
    }

    internal sealed record Manifest([property: JsonRequired] int Version, [property: JsonRequired] string CandidateId,
        [property: JsonRequired] ManifestEntry[] Entries);
    internal sealed record ManifestEntry([property: JsonRequired] string Name, [property: JsonRequired] string Payload,
        [property: JsonRequired] long Size, [property: JsonRequired] string Sha256);
}
