using System.Globalization;
using System.Text.RegularExpressions;

namespace CFactory.Core;

internal enum RepairLocation { Unknown, Unchanged, Changed }

/// <summary>Post-image coordinates from an unclipped Git unified diff, not from its hunk ranges alone.</summary>
internal sealed class RepairLineMap
{
    private const string Header = "diff --git ";
    private static readonly Regex Hunk = new(@"^@@ -([0-9]+)(?:,([0-9]+))? \+([0-9]+)(?:,([0-9]+))? @@(?: |$)");
    private const string NoNewline = @"\ No newline at end of file";
    private sealed record PostImage(HashSet<int> Changed, HashSet<int> Context, int MinimumLineCount, int? LastLine);
    private readonly Dictionary<string, PostImage?> files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> lineCounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> unmappedPaths = new(StringComparer.Ordinal);
    private bool hasUnidentifiedSection;

    public static RepairLineMap? Read(string? delta)
    {
        if (delta is null) return null;
        var map = new RepairLineMap();
        using var reader = new StringReader(delta);
        var header = reader.ReadLine();
        while (header is not null)
        {
            if (!header.StartsWith(Header, StringComparison.Ordinal))
            {
                map.hasUnidentifiedSection = true;
                header = reader.ReadLine();
                continue;
            }
            var section = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null && !line.StartsWith(Header, StringComparison.Ordinal))
                section.Add(line);
            map.ReadFile(header[Header.Length..], section);
            header = line;
        }
        return map;
    }

    public async Task<RepairLocation> LocateAsync(string? path, int? line,
        Func<string, CancellationToken, Task<int?>>? countPostImageLines, CancellationToken ct)
    {
        if (path is null || !IsRelativePath(path) || line is not int current || current <= 0) return RepairLocation.Unknown;
        if (files.TryGetValue(path, out var image))
        {
            if (image is null || (image.LastLine is int last && current > last)) return RepairLocation.Unknown;
            if (image.Changed.Contains(current)) return RepairLocation.Changed;
            // A complete file mapping proves that lines up to this bound exist, even outside hunk context.
            if (image.Context.Contains(current) || current <= image.MinimumLineCount) return RepairLocation.Unchanged;
        }
        // Beyond the diff's known coordinates, a snapshot can confirm existence but cannot resolve an ambiguous delta.
        if (hasUnidentifiedSection || unmappedPaths.Contains(path)) return RepairLocation.Unknown;
        if (countPostImageLines is null) return RepairLocation.Unknown;
        if (!lineCounts.TryGetValue(path, out var count))
        {
            count = await countPostImageLines(path, ct);
            lineCounts.Add(path, count);
        }
        return count >= current ? RepairLocation.Unchanged : RepairLocation.Unknown;
    }

    private void ReadFile(string header, List<string> section)
    {
        var markers = section.FindIndex(line => line.StartsWith("--- ", StringComparison.Ordinal));
        if (markers < 0 || markers + 1 >= section.Count || !section[markers + 1].StartsWith("+++ ", StringComparison.Ordinal))
        {
            RecordUnmappedPaths(header);
            return;
        }
        var before = section[markers][4..];
        var after = section[markers + 1][4..];
        var oldFile = PathAfterPrefix(before, "a/");
        var newFile = PathAfterPrefix(after, "b/");
        if ((oldFile is null && before != "/dev/null") || (newFile is null && after != "/dev/null") ||
            (oldFile is null && newFile is null))
        {
            RecordUnmappedPaths(header);
            return;
        }
        if (oldFile is not null && oldFile != newFile) unmappedPaths.Add(oldFile);
        if (newFile is not null)
        {
            // Gitlinks and symlinks do not report source line coordinates.
            var nonSource = section.Take(markers).Any(line => line.EndsWith(" 160000", StringComparison.Ordinal) ||
                line.EndsWith(" 120000", StringComparison.Ordinal));
            var image = nonSource ? null : ReadHunks(section, markers + 2, addedFile: oldFile is null);
            if (!files.TryAdd(newFile, image)) files[newFile] = null;
        }
    }

    private void RecordUnmappedPaths(string header)
    {
        // Binary and mode-only sections have no text markers. In an unquoted header a space followed by b/
        // may be in a filename: exclude every possible path rather than guessing the split.
        const string separator = " b/";
        if (!header.StartsWith("a/", StringComparison.Ordinal) || header.Contains('"') || header.Contains('\\') ||
            header.IndexOf(separator, StringComparison.Ordinal) < 0)
        {
            hasUnidentifiedSection = true;
            return;
        }
        for (var split = header.IndexOf(separator, StringComparison.Ordinal); split >= 0;
             split = header.IndexOf(separator, split + 1, StringComparison.Ordinal))
        {
            if (PathAfterPrefix(header[..split], "a/") is { } oldPath) unmappedPaths.Add(oldPath);
            if (PathAfterPrefix(header[(split + 1)..], "b/") is { } newPath) unmappedPaths.Add(newPath);
        }
    }

    private static PostImage? ReadHunks(List<string> section, int index, bool addedFile)
    {
        if (index >= section.Count) return null;
        var changed = new HashSet<int>();
        var context = new HashSet<int>();
        long nextOld = 1, nextNew = 1;
        int? lastLine = null;
        var reachedOldEof = false;
        while (index < section.Count)
        {
            var match = Hunk.Match(section[index++]);
            if (!match.Success || !Range(match, 1, out var oldStart, out var before) ||
                !Range(match, 3, out var newStart, out var after) || (before == 0 && after == 0)) return null;
            long previous = before == 0 ? (long)oldStart + 1 : oldStart;
            long current = after == 0 ? (long)newStart + 1 : newStart;
            if (previous < nextOld || current < nextNew ||
                previous + before - 1 > int.MaxValue || current + after - 1 > int.MaxValue ||
                (addedFile && (oldStart != 0 || before != 0 || current != nextNew)) ||
                (reachedOldEof && (before != 0 || previous != nextOld || current != nextNew)) ||
                (lastLine is not null && (after != 0 || current != nextNew))) return null;
            nextOld = previous + before;
            while (before > 0 || after > 0)
            {
                if (index >= section.Count || section[index].Length == 0) return null;
                var kind = section[index++][0];
                switch (kind)
                {
                    case ' ' when before > 0 && after > 0 && lastLine is null: before--; after--; context.Add((int)current++); break;
                    case '-' when before > 0: before--; break;
                    case '+' when after > 0 && lastLine is null: after--; changed.Add((int)current++); break;
                    default: return null;
                }
                if (index < section.Count && section[index] == NoNewline)
                {
                    if (kind == '-')
                    {
                        if (before != 0) return null;
                        reachedOldEof = true;
                    }
                    else lastLine = (int)(current - 1);
                    index++;
                }
            }
            nextNew = current;
        }
        // No unchanged tail can follow old EOF. Count any replacement lines before bounding the post-image.
        var minimum = (int)(nextNew - 1);
        return new PostImage(changed, context, minimum, addedFile || reachedOldEof ? minimum : lastLine);
    }

    private static bool Range(Match match, int group, out int start, out int count)
    {
        count = 1;
        return Number(match.Groups[group].Value, out start) &&
            (!match.Groups[group + 1].Success || Number(match.Groups[group + 1].Value, out count));
    }

    private static bool Number(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static string? PathAfterPrefix(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.Ordinal) && IsRelativePath(text[prefix.Length..].TrimEnd('\t'))
            ? text[prefix.Length..].TrimEnd('\t') : null;

    private static bool IsRelativePath(string path) => !string.IsNullOrWhiteSpace(path) &&
        !path.Contains('\\') && !path.Contains(':') && !path.Any(char.IsControl) &&
        path.Split('/').All(part => part is not ("" or "." or ".."));
}
