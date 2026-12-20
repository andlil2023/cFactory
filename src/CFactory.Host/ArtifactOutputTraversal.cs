using CFactory.Core;

namespace CFactory.Host;

/// <summary>Traverses one host-assigned artifact root. Callback deliveries are provisional until true is returned.</summary>
internal static class ArtifactOutputTraversal
{
    internal static bool Traverse(string hostAssignedPath, ArtifactPolicySnapshot policy, Action<string, Stream> consumer,
        Action<string>? afterEnumeration = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostAssignedPath);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(consumer);
        using var root = VerifiedArtifactDirectory.OpenRoot(hostAssignedPath);
        return Traverse(root, policy, consumer, afterEnumeration);
    }

    internal static bool Traverse(VerifiedArtifactDirectory root, ArtifactPolicySnapshot policy,
        Action<string, Stream> consumer, Action<string>? afterEnumeration = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(consumer);
        Walk(root, "", policy, consumer, afterEnumeration);
        return true;
    }

    private static void Walk(VerifiedArtifactDirectory directory, string prefix,
        ArtifactPolicySnapshot policy, Action<string, Stream> consumer, Action<string>? afterEnumeration)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        var entries = directory.EnumerateEntries().ToArray();
        // Reject colliding siblings before a case-insensitive open can select either spelling.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (!IsSafeComponent(entry.Name)) throw new IOException("Unsafe artifact entry name.");
            if (!names.Add(entry.Name)) throw new IOException("Case-insensitive artifact name collision.");
        }
        afterEnumeration?.Invoke(prefix);
        foreach (var entry in entries)
        {
            var component = entry.Name;
            var relative = prefix.Length == 0 ? component : prefix + "/" + component;
            VerifiedArtifactDirectory? childDirectory = null;
            try { childDirectory = directory.OpenChildDirectory(component, entry.FileId); }
            catch (VerifiedArtifactDirectory.NotDirectoryException)
            {
                // Only an explicit native not-a-directory result may be retried as a leaf.
                // Reparse-point, access and identity failures must remain fatal.
            }
            if (childDirectory is not null)
            {
                using (childDirectory) Walk(childDirectory, relative, policy, consumer, afterEnumeration);
                continue;
            }
            using var file = VerifiedArtifactFile.Open(directory, entry);
            if (policy.EvaluateOutput(relative) != ArtifactPathDecision.Match)
                throw new IOException("Artifact entry is not permitted by the captured output policy.");
            file.WithReadStream(stream => consumer(relative, stream));
        }
    }

    private static bool IsSafeComponent(string value) =>
        value.Length > 0 && value is not "." and not ".." && value.IndexOfAny(['\\', '/', ':', '\0']) < 0 &&
        ArtifactPathPolicy.IsValidPath(value);
}
