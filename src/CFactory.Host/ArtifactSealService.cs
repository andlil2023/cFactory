using System.Security.Cryptography;
using System.Text.Json;
using CFactory.Core;

namespace CFactory.Host;

/// <summary>Host-only sealing boundary. A successful ledger completion is the publication decision.</summary>
internal sealed class ArtifactSealService(IGenerationResultStore results, IArtifactPolicyStore policies,
    Action<string>? rejectedScratchObserver = null, Action? collectionStarted = null,
    Action? waitingForRun = null, Action? beforeReferenceFlush = null)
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
            if (!gate.Semaphore.Wait(0, cancellationToken))
            {
                waitingForRun?.Invoke();
                await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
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
            var capture = await policies.GetArtifactPolicyAsync(runId).ConfigureAwait(false);
            if (capture is null) return false;
            var settings = capture.Policy.Settings;
            if (!settings.Enabled) return false;
            using var verifiedSource = VerifiedArtifactDirectory.OpenRoot(sourceRoot);
            using var storage = PrivateArtifactCandidate.OpenStorage(privateRoot, verifiedSource, sourceRoot, boundaries);
            ArtifactPublication.Reconcile(storage, runId, history, settings.MaxFiles);
            if (reservation is null || capture.Policy.Revision != reservation.PolicyRevision) return false;
            if (!ArtifactRunBudget.TryGetRemaining(history, storage, settings.MaxRunBytes,
                cancellationToken, out long remaining)) return false;

            cancellationToken.ThrowIfCancellationRequested();
            var collection = ArtifactSetCollector.Collect(verifiedSource, storage, capture.Policy, remaining,
                rejectedScratchObserver, collectionStarted);
            var candidate = collection.Candidate;
            VerifiedArtifactDirectory.Entry? marker = null;
            bool uncertain = false;
            try
            {
                bool won = await PublishAsync().ConfigureAwait(false);
                try { collection.Dispose(); }
                catch (PrivateArtifactCandidate.CleanupPendingException) when (!won && marker.HasValue)
                {
                    // Preserve the terminal loss. The next same-run call retries from disk.
                    candidate.Retain();
                    collection.Dispose();
                    return false;
                }
                ForgetReceipt();
                return won;
            }
            catch (Exception failure)
            {
                candidate.CleanupAfterFailure(failure);
                if (!failure.Data.Contains(typeof(PrivateArtifactCandidate.CleanupPendingException))) ForgetReceipt();
                throw;
            }

            void ForgetReceipt()
            {
                if (!uncertain && marker is { } entry)
                {
                    try { storage.DeleteOwnedScratchPayload(entry.Name, entry.FileId); }
                    catch (IOException) { /* Reconcile idempotently on the next seal. */ }
                }
            }

            async Task<bool> PublishAsync()
            {
                if (collection.Entries.Count == 0) return false;
                var entries = collection.Entries.Select(e => new ArtifactRunBudget.ManifestEntry(e.Name, e.ScratchName, e.Length,
                    Convert.ToHexStringLower(e.Sha256))).ToArray();
                // Bind the digest to this exact private candidate, not merely to the set of
                // payload bytes (which another attempt could also have staged).
                byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new ArtifactRunBudget.Manifest(1, candidate.Id, entries));
                string digest = Convert.ToHexStringLower(SHA256.HashData(manifest));
                using (var stream = candidate.CreateManifest())
                {
                    stream.Write(manifest);
                    stream.Flush(flushToDisk: true);
                }
                marker = ArtifactPublication.Record(storage, candidate, runId, generationId, digest);
                candidate.PrepareReference(digest, beforeReferenceFlush);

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
                    await ReconcileCompletionAsync(digest).ConfigureAwait(false);
                    throw;
                }
                // A false return proves this call did not write the row, not that a
                // different completion did not publish this exact prepared reference.
                if (won) candidate.Retain();
                else await ReconcileCompletionAsync(digest).ConfigureAwait(false);
                return won;
            }

            async Task ReconcileCompletionAsync(string digest)
            {
                try
                {
                    var current = await results.GetGenerationHistoryAsync(runId).ConfigureAwait(false);
                    var row = current.SingleOrDefault(x => x.GenerationId == generationId);
                    if (row is not null && (row.FinishedAt is null) == (row.Result is null))
                    {
                        if (current.Any(x => x.Result?.ManifestHash == digest)) candidate.Retain();
                        return;
                    }
                }
                catch { /* Do not replace a completion error with an unavailable history read. */ }
                uncertain = true;
                candidate.Retain();
            }
        }
    }

    private sealed class RunGate
    {
        internal readonly SemaphoreSlim Semaphore = new(1, 1);
        internal int Users;
    }
}
