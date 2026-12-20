using CFactory.Core;
using System.Security.Cryptography;

namespace CFactory.Host;

/// <summary>Collects verified traversal streams into bounded private scratch. Instances are single-use.</summary>
internal sealed class ArtifactSetCollector
{
    internal sealed record Entry(string Name, long Length, byte[] Sha256, string ScratchName);
    internal sealed record Collection(PrivateArtifactCandidate Candidate, IReadOnlyList<Entry> Entries, long TotalBytes) : IDisposable
    { public void Dispose() => Candidate.Dispose(); }

    internal static Collection Collect(string sourceRoot, string privateRoot, ArtifactStorageBoundaries boundaries, ArtifactPolicySnapshot policy, long remainingRunAllowance, Action<string>? rejectedScratchObserver = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingRunAllowance);
        var settings = policy.Settings;
        var entries = new List<Entry>();
        var candidate = new PrivateArtifactCandidate(privateRoot, sourceRoot, boundaries);
        long total = 0;
        try
        {
            ArtifactOutputTraversal.Traverse(sourceRoot, policy, (name, input) =>
            {
                if (entries.Count >= settings.MaxFiles) throw new InvalidDataException("Artifact file count exceeds policy.");
                long allowance = Math.Min(settings.MaxFileBytes, Math.Min(settings.MaxGenerationBytes - total, remainingRunAllowance - total));
                if (allowance < 0) throw new InvalidDataException("Artifact byte allowance exceeded.");
                string scratchName;
                BoundedUtf8Copy.Result result;
                using (var output = candidate.CreatePayload(out scratchName))
                    result = BoundedUtf8Copy.Copy(input, output, allowance);
                total = checked(total + result.Length);
                entries.Add(new Entry(name, result.Length, result.Sha256, scratchName));
            });
            return new Collection(candidate, entries.AsReadOnly(), total);
        }
        catch
        {
            try { rejectedScratchObserver?.Invoke(candidate.Path); }
            finally { candidate.Dispose(); }
            throw;
        }
    }
}
