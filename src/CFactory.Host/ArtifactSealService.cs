using System.Security.Cryptography;
using System.Text.Json;
using CFactory.Core;

namespace CFactory.Host;

/// <summary>Host-only sealing boundary. A successful ledger completion is the publication decision.</summary>
internal sealed class ArtifactSealService(IGenerationResultStore results, IArtifactPolicyStore policies,
    Action<string>? rejectedScratchObserver = null, Action? collectionStarted = null)
{
    // Run IDs are shared across service/store instances in the host. A run with the same
    // numeric ID in another database also waits; store-object identity cannot split the gate.
    private static readonly Dictionary<long, RunGate> Gates = new();

    internal async Task<bool> SealAsync(long runId, string generationId, string sourceRoot, string privateRoot,
        ArtifactStorageBoundaries boundaries, string inputFingerprint, string inputHash,
        GenerationMethodEvidence methodEvidence, CancellationToken cancellationToken = default)
    {
        RunGate gate;
        lock (Gates)
        {
            if (!Gates.TryGetValue(runId, out gate!)) Gates.Add(runId, gate = new());
            gate.Users++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Traversal and scratch I/O are synchronous, even when a store supplies
                // an already-completed task. Keep them off the caller's context.
                return await Task.Run(SealUnderGateAsync, cancellationToken).ConfigureAwait(false);
            }
            finally { gate.Semaphore.Release(); }
        }
        finally
        {
            lock (Gates)
            {
                if (--gate.Users == 0)
                {
                    Gates.Remove(runId);
                    gate.Semaphore.Dispose();
                }
            }
        }

        async Task<bool> SealUnderGateAsync()
        {
            var history = await results.GetGenerationHistoryAsync(runId).ConfigureAwait(false);
            var reservation = history.SingleOrDefault(x => x.GenerationId == generationId && x.FinishedAt is null && x.Result is null);
            if (reservation is null) return false;
            var capture = await policies.GetArtifactPolicyAsync(runId).ConfigureAwait(false);
            if (capture is null || capture.Policy.Revision != reservation.PolicyRevision) return false;
            var settings = capture.Policy.Settings;
            if (!settings.Enabled) return false;
            using var verifiedSource = VerifiedArtifactDirectory.OpenRoot(sourceRoot);
            using var storage = PrivateArtifactCandidate.OpenStorage(privateRoot, verifiedSource, sourceRoot, boundaries);
            if (!ArtifactRunBudget.TryGetRemaining(history, storage, settings.MaxRunBytes,
                cancellationToken, out long remaining)) return false;

            cancellationToken.ThrowIfCancellationRequested();
            using var collection = ArtifactSetCollector.Collect(verifiedSource, storage, capture.Policy, remaining,
                rejectedScratchObserver, collectionStarted);
            if (collection.Entries.Count == 0) return false;

            var candidate = collection.Candidate;
            var entries = collection.Entries.Select(e => new ArtifactRunBudget.ManifestEntry(e.Name, e.ScratchName, e.Length,
                Convert.ToHexStringLower(e.Sha256))).ToArray();
            // Bind the digest to this exact private candidate, not merely to the set of
            // payload bytes (which another attempt could also have staged).
            byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new ArtifactRunBudget.Manifest(1, candidate.Id, entries));
            string digest = Convert.ToHexStringLower(SHA256.HashData(manifest));
            using (var stream = candidate.CreateManifest()) stream.Write(manifest);
            candidate.PrepareReference(digest);

            var completion = new GenerationCompletion(generationId, GenerationOutcome.Sealed,
                GenerationDiagnostic.Sealed, inputFingerprint, inputHash, methodEvidence, digest);
            cancellationToken.ThrowIfCancellationRequested();
            bool won;
            try
            {
                won = await results.CompleteGenerationAsync(completion).ConfigureAwait(false);
            }
            catch
            {
                // Completion can throw after commit. Reconcile under the same gate,
                // and never discard data if the durable outcome cannot be established.
                if (await CouldReferenceCandidateAsync(runId, generationId, digest).ConfigureAwait(false))
                    candidate.Retain();
                throw;
            }
            // A false return proves this call did not write the row, not that a
            // different completion did not publish this exact prepared reference.
            if (won || await CouldReferenceCandidateAsync(runId, generationId, digest).ConfigureAwait(false))
                candidate.Retain();
            return won;
        }
    }

    private async Task<bool> CouldReferenceCandidateAsync(long runId, string generationId, string digest)
    {
        try
        {
            var history = await results.GetGenerationHistoryAsync(runId).ConfigureAwait(false);
            var row = history.SingleOrDefault(x => x.GenerationId == generationId);
            if (row is null || (row.FinishedAt is null) != (row.Result is null)) return true;
            return row.Result is { Outcome: GenerationOutcome.Sealed } result && result.ManifestHash == digest;
        }
        catch
        {
            // Preserve the original completion exception and leave uncertain bytes private.
            return true;
        }
    }

    private sealed class RunGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int Users;
    }
}
