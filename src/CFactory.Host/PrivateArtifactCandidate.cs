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
    private readonly List<(string Name, Guid Identity)> payloads = [];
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

    internal FileStream CreatePayload(out string name)
    {
        name = payloads.Count.ToString("D8", System.Globalization.CultureInfo.InvariantCulture);
        return CreateOwnedFile(name);
    }

    internal FileStream CreateManifest() => CreateOwnedFile("manifest.json");

    // Address the prepared set by digest before the ledger can publish it. The same
    // open directory handle still owns cleanup after this no-replacement rename.
    internal void PrepareReference(string digest) => directory.RenameScratchDirectory(root, digest);

    private FileStream CreateOwnedFile(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        payloads.EnsureCapacity(payloads.Count + 1);
        FileStream stream = directory.CreateScratchPayload(name, out Guid identity);
        payloads.Add((name, identity));
        return stream;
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
        disposed = true;
        try
        {
            if (!retained)
            {
                foreach (var (name, identity) in payloads) directory.TryDeleteScratchPayload(name, identity);
                directory.TryDeleteScratchDirectory();
            }
        }
        finally { directory.Dispose(); }
    }
}
