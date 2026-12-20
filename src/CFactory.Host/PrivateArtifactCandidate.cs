namespace CFactory.Host;

/// <summary>
/// Host-provisioned directories, never taken from artifact names or repository policy.
/// Supply both Git directories explicitly; for a standalone repository they can be the same.
/// </summary>
internal sealed record ArtifactStorageBoundaries(string GitDirectory, string Worktree, string DisposableSourceCopy, string CommonGitDirectory);

/// <summary>Unpublished scratch anchored to a verified, host-provisioned private directory.</summary>
internal sealed class PrivateArtifactCandidate : IDisposable
{
    private readonly VerifiedArtifactDirectory root;
    private readonly VerifiedArtifactDirectory directory;
    private readonly HashSet<Guid> payloads = [];
    private VerifiedArtifactDirectory.PendingRollback? rollback;
    internal Guid DirectoryId => directory.ScratchId;
    internal Guid[] OwnedFiles => [.. payloads];
    private bool disposed;
    private bool retained;

    internal void Retain() => retained = true;

    internal string Id { get; }
    internal string Path { get; }

    internal PrivateArtifactCandidate(VerifiedArtifactDirectory privateRoot)
    {
        root = privateRoot;
        Id = Guid.NewGuid().ToString("N");
        Path = System.IO.Path.Combine(root.GetPhysicalPath(), Id);
        directory = root.CreateScratchDirectory(Id);
    }

    internal PrivateArtifactCandidate(VerifiedArtifactDirectory privateRoot, string name, Guid directoryId, Guid[] ownedFiles)
    {
        root = privateRoot;
        Id = name;
        Path = System.IO.Path.Combine(root.GetPhysicalPath(), name);
        payloads.UnionWith(ownedFiles);
        directory = root.ReopenScratch(name, directoryId);
    }

    // The host must provide an existing private root that is not writable by the producer.
    // Merely being outside the source tree is not a substitute for that access boundary.
    internal static VerifiedArtifactDirectory OpenStorage(string privateRoot, string sourceRoot, ArtifactStorageBoundaries boundaries)
    {
        using var source = VerifiedArtifactDirectory.OpenRoot(sourceRoot);
        return OpenStorage(privateRoot, source, sourceRoot, boundaries);
    }

    internal static VerifiedArtifactDirectory OpenStorage(string privateRoot, VerifiedArtifactDirectory sourceRoot,
        string sourcePath, ArtifactStorageBoundaries boundaries)
    {
        ArgumentNullException.ThrowIfNull(boundaries);
        ArgumentNullException.ThrowIfNull(sourceRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(boundaries.CommonGitDirectory, nameof(boundaries.CommonGitDirectory));
        var root = VerifiedArtifactDirectory.OpenRoot(privateRoot);
        try
        {
            string physical = root.GetPhysicalPath();
            // Refuse to use aliases or DOS-normalized spellings for the destination. By this
            // point OpenRoot has already rejected redirects in the entire handle chain.
            if (privateRoot.StartsWith(@"\\?\", StringComparison.Ordinal)) privateRoot = privateRoot[4..];
            int volumeEnd = physical.IndexOf('}');
            if (volumeEnd < 0 || !string.Equals(physical[(volumeEnd + 1)..].TrimEnd('\\'),
                privateRoot[2..].Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Ambiguous private storage path.");

            string sourcePhysical = sourceRoot.GetPhysicalPath();
            if (IsWithin(physical, sourcePhysical) || IsWithin(sourcePhysical, physical))
                throw new IOException("Private storage must be separate from source and excluded host trees.");
            foreach (string excluded in new[] { boundaries.DisposableSourceCopy, boundaries.Worktree, boundaries.GitDirectory, boundaries.CommonGitDirectory })
            {
                using var exclusion = VerifiedArtifactDirectory.OpenRoot(excluded);
                string excludedPhysical = exclusion.GetPhysicalPath();
                if (IsWithin(physical, excludedPhysical) || IsWithin(excludedPhysical, physical))
                    throw new IOException("Private storage must be separate from source and excluded host trees.");
            }

            return root;
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    internal FileStream CreatePayload(out string name, Action? initializing = null)
    {
        name = payloads.Count.ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
        return CreateOwnedFile(name, initializing);
    }

    internal FileStream CreateManifest() => CreateOwnedFile("manifest.json");

    // Address the prepared set by digest before the ledger can publish it. The same
    // open directory handle still owns cleanup after this no-replacement rename.
    internal void PrepareReference(string digest, Action? beforeFlush)
    {
        directory.RenameScratchDirectory(root, digest);
        beforeFlush?.Invoke();
        directory.FlushScratch();
    }

    private FileStream CreateOwnedFile(string name, Action? initializing = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        payloads.EnsureCapacity(payloads.Count + 1);
        try { return directory.CreateScratchPayload(name, id => payloads.Add(id), initializing); }
        catch (Exception failure)
        {
            rollback = failure.Data[typeof(VerifiedArtifactDirectory.PendingRollback)] as VerifiedArtifactDirectory.PendingRollback;
            throw;
        }
    }

    private static bool IsWithin(string child, string parent)
    {
        parent = parent.TrimEnd('\\');
        return child.TrimEnd('\\').Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (retained)
        {
            disposed = true;
            directory.Dispose();
            return;
        }

        // Keep the pinned directory and identities on failure. Retry never reopens
        // the candidate by name, and rechecks the identity of each payload it finds.
        string? pendingName = null;
        try
        {
            rollback?.Retry();
            Exception? firstFailure = null;
            // Names can be replaced or moved. Never even open unrelated entries.
            foreach (var entry in directory.EnumerateEntries().Where(e => payloads.Contains(e.FileId)).ToArray())
            {
                try { directory.DeleteOwnedScratchPayload(entry.Name, entry.FileId); }
                catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
                {
                    pendingName ??= entry.Name;
                    firstFailure ??= error;
                }
            }
            if (firstFailure is not null) throw firstFailure;
            if (!directory.TryDeleteScratchDirectory())
            {
                // A delete-pending owned file can keep the directory nonempty until
                // another handle closes. Only a directory with demonstrably unowned
                // contents is safe to leave behind without a retry.
                bool foundUnowned = false;
                foreach (var entry in directory.EnumerateEntries())
                {
                    if (entry.FileId == Guid.Empty || payloads.Contains(entry.FileId))
                        throw new IOException("Private candidate still contains owned or unverified entries.");
                    foundUnowned = true;
                }
                if (!foundUnowned) throw new IOException("Private candidate deletion remains pending.");
            }
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
        {
            throw new CleanupPendingException(this, pendingName, error);
        }
        disposed = true;
        directory.Dispose();
    }

    internal void CleanupAfterFailure(Exception failure)
    {
        try { Dispose(); }
        catch (CleanupPendingException pending)
        {
            // Preserve the original rejection, with a host-only retry token attached.
            failure.Data[typeof(CleanupPendingException)] = pending;
        }
    }

    internal sealed class CleanupPendingException(PrivateArtifactCandidate candidate, string? scratchName, Exception cause)
        : IOException("Owned private candidate cleanup remains pending.", cause)
    {
        internal string? ScratchName { get; } = scratchName;
        internal void Retry() => candidate.Dispose();
    }
}
