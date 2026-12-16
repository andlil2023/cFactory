using CFactory.Core;

namespace CFactory.Host;

/// <summary>Traverses one host-assigned artifact root. Callback deliveries are provisional until true is returned.</summary>
internal static class ArtifactOutputTraversal
{
    internal static bool Traverse(string hostAssignedPath, ArtifactPolicySnapshot policy, Action<string, Stream> consumer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostAssignedPath);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(consumer);
        using var root = VerifiedArtifactDirectory.OpenRoot(hostAssignedPath);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(root, "", names, policy, consumer);
        return true;
    }

    private static void Walk(VerifiedArtifactDirectory directory, string prefix, HashSet<string> names,
        ArtifactPolicySnapshot policy, Action<string, Stream> consumer)
    {
        // Materialize the verified directory's names before opening children. Any later replacement
        // is still opened relative to the retained handle and rejected by the no-reparse open.
        foreach (var component in directory.EnumerateNames().ToArray())
        {
            if (!IsSafeComponent(component)) throw new IOException("Unsafe artifact entry name.");
            var relative = prefix.Length == 0 ? component : prefix + "/" + component;
            if (!names.Add(relative)) throw new IOException("Case-insensitive artifact name collision.");
            VerifiedArtifactDirectory? childDirectory = null;
            try { childDirectory = directory.OpenChildDirectory(component); }
            catch (VerifiedArtifactDirectory.NotDirectoryException)
            {
                // Only an explicit native not-a-directory result may be retried as a leaf.
                // Reparse-point, access and identity failures must remain fatal.
            }
            if (childDirectory is not null)
            {
                using (childDirectory) Walk(childDirectory, relative, names, policy, consumer);
                continue;
            }
            using var file = VerifiedArtifactFile.Open(directory, component);
            if (policy.EvaluateOutput(relative) != ArtifactPathDecision.Match)
                throw new IOException("Artifact entry is not permitted by the captured output policy.");
            file.WithReadStream(stream => consumer(relative, stream));
        }
    }

    private static bool IsSafeComponent(string value) =>
        value.Length > 0 && value is not "." and not ".." && value.IndexOfAny(['\\', '/', ':', '\0']) < 0 &&
        ArtifactPathPolicy.IsValidPath(value);
}
