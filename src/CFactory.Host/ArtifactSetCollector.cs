using CFactory.Core;
using System.Security.Cryptography;

namespace CFactory.Host;

/// <summary>Collects verified traversal streams into bounded private scratch. Instances are single-use.</summary>
internal sealed class ArtifactSetCollector
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    internal sealed record Entry(string Name, long Length, byte[] Sha256, string ScratchName);
    internal sealed record Collection(PrivateArtifactCandidate Candidate, IReadOnlyList<Entry> Entries, long TotalBytes) : IDisposable
    {
        internal VerifiedArtifactDirectory? OwnedRoot { get; init; }
        internal VerifiedArtifactDirectory? SourceRoot { get; init; }

        public void Dispose()
        {
            // Retry authority lives in the candidate's own pinned directory handle.
            try { Candidate.Dispose(); }
            finally
            {
                OwnedRoot?.Dispose();
                SourceRoot?.Dispose();
            }
        }
    }

    internal static Collection Collect(string sourceRoot, string privateRoot, ArtifactStorageBoundaries boundaries, ArtifactPolicySnapshot policy, long remainingRunAllowance, Action<string>? rejectedScratchObserver = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingRunAllowance);
        var verifiedSource = VerifiedArtifactDirectory.OpenRoot(sourceRoot);
        VerifiedArtifactDirectory? root = null;
        try
        {
            root = PrivateArtifactCandidate.OpenStorage(privateRoot, verifiedSource, sourceRoot, boundaries);
            return CollectCore(verifiedSource, root, policy, remainingRunAllowance, rejectedScratchObserver, null) with { OwnedRoot = root, SourceRoot = verifiedSource };
        }
        catch
        {
            root?.Dispose();
            verifiedSource.Dispose();
            throw;
        }
    }

    internal static Collection Collect(string sourceRoot, VerifiedArtifactDirectory privateRoot,
        ArtifactPolicySnapshot policy, long remainingRunAllowance, Action<string>? rejectedScratchObserver = null,
        Action? collectionStarted = null)
    {
        var verifiedSource = VerifiedArtifactDirectory.OpenRoot(sourceRoot);
        try
        {
            var result = CollectCore(verifiedSource, privateRoot, policy, remainingRunAllowance, rejectedScratchObserver, collectionStarted);
            return result with { SourceRoot = verifiedSource };
        }
        catch { verifiedSource.Dispose(); throw; }
    }

    // The host may pin the source before validating private storage and retain that exact
    // directory identity through traversal. Ownership remains with the caller.
    internal static Collection Collect(VerifiedArtifactDirectory sourceRoot, VerifiedArtifactDirectory privateRoot,
        ArtifactPolicySnapshot policy, long remainingRunAllowance, Action<string>? rejectedScratchObserver = null,
        Action? collectionStarted = null) =>
        CollectCore(sourceRoot, privateRoot, policy, remainingRunAllowance, rejectedScratchObserver, collectionStarted);

    private static Collection CollectCore(VerifiedArtifactDirectory sourceRoot, VerifiedArtifactDirectory privateRoot,
        ArtifactPolicySnapshot policy, long remainingRunAllowance, Action<string>? rejectedScratchObserver,
        Action? collectionStarted)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegative(remainingRunAllowance);
        var settings = policy.Settings;
        var entries = new List<Entry>();
        var candidate = new PrivateArtifactCandidate(privateRoot);
        long total = 0;
        try
        {
            collectionStarted?.Invoke();
            ArtifactOutputTraversal.Traverse(sourceRoot, policy, (name, input) =>
            {
                // JSON would silently replace malformed UTF-16 with U+FFFD.
                _ = StrictUtf8.GetByteCount(name);
                if (entries.Count >= settings.MaxFiles) throw new InvalidDataException("Artifact file count exceeds policy.");
                long allowance = Math.Min(settings.MaxFileBytes, Math.Min(settings.MaxGenerationBytes - total, remainingRunAllowance - total));
                if (allowance < 0) throw new InvalidDataException("Artifact byte allowance exceeded.");
                string scratchName;
                BoundedUtf8Copy.Result result;
                using (var output = candidate.CreatePayload(out scratchName))
                {
                    result = BoundedUtf8Copy.Copy(input, output, allowance);
                    output.Flush(flushToDisk: true);
                }
                total = checked(total + result.Length);
                entries.Add(new Entry(name, result.Length, result.Sha256, scratchName));
            });
            return new Collection(candidate, entries.AsReadOnly(), total);
        }
        catch (Exception rejection)
        {
            try { rejectedScratchObserver?.Invoke(candidate.Path); }
            catch (Exception observerFailure)
            {
                candidate.CleanupAfterFailure(observerFailure);
                throw;
            }
            candidate.CleanupAfterFailure(rejection);
            throw;
        }
    }
}
