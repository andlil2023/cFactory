using System.Text;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Reads .NET build and test console output and keeps the errors and failing tests.</summary>
public static class VerifyOutputDigest
{
    private const int MaxMessageLength = 1500;
    private const int MaxFrames = 5;
    private const string TruncatedMarker = "… [truncated]";

    private static readonly Regex BuildErrorWithLine = new(
        @"^\s*(?<file>.+?)\((?<line>\d+)(,(?<col>\d+))?\)\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(\s+\[[^\]]+\])?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BuildErrorNoFile = new(
        @"^\s*(?<file>[^:()]+?)\s*:\s*error\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.*?)(\s+\[[^\]]+\])?\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FailedTest = new(
        @"^\s+Failed\s+(?<name>\S.*?)\s+\[[^\]]*\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Match before digest clipping. Never fold arguments, paths or case for identity.
    internal static IReadOnlyList<string>? CaseIdentities(IEnumerable<string> lines)
    {
        var names = lines.Select(line => FailedTest.Match(line)).Where(m => m.Success)
            .Select(m => m.Groups["name"].Value)
            .Where(name => name.Length <= 512 && name.Contains('.') && !name.Contains('…') &&
                !name.Contains("···", StringComparison.Ordinal) && !name.Contains("...", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(16).ToArray();
        return names.Length == 0 ? null : names;
    }

    private static readonly Regex Frame = new(
        @"^\s*at\s+(?<frame>.+?)\s+in\s+(?<path>.+):line\s+(?<n>\d+)\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Summary = new(
        @"^\s*(Failed!|Passed!)\s+-\s+Failed:",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class TestItem
    {
        public string Name = "";
        public List<string> Message = new();
        public List<string> Frames = new();
        public bool MessageTruncated;
        public int MessageLength;
    }

    public static string? Build(IReadOnlyList<string> lines, string workingDirectory, int maxLength)
    {
        var root = (workingDirectory ?? "").Replace('\\', '/').TrimEnd('/');

        var errors = new List<string>();
        var seenErrors = new HashSet<string>();
        var tests = new List<TestItem>();
        var seenTests = new HashSet<string>();
        var summaries = new List<string>();

        TestItem? current = null;
        var mode = 0; // 0 none, 1 message, 2 stack, 3 other

        foreach (var raw in lines)
        {
            var line = raw ?? "";

            if (Summary.IsMatch(line))
            {
                summaries.Add(line.Trim());
                current = null;
                continue;
            }

            var failed = FailedTest.Match(line);
            if (failed.Success)
            {
                var name = failed.Groups["name"].Value;
                if (seenTests.Add(name))
                {
                    current = new TestItem { Name = name };
                    tests.Add(current);
                }
                else
                {
                    current = null;
                }
                mode = 0;
                continue;
            }

            if (line.TrimStart().StartsWith("[xUnit.net", StringComparison.Ordinal))
            {
                current = null;
                continue;
            }

            if (current != null)
            {
                var trimmed = line.Trim();
                if (trimmed == "Error Message:") { mode = 1; continue; }
                if (trimmed == "Stack Trace:") { mode = 2; continue; }
                if (trimmed == "Standard Output Messages:" || trimmed == "Standard Error Messages:") { mode = 3; continue; }

                if (mode == 1)
                {
                    if (trimmed.Length == 0 || current.MessageTruncated) continue;
                    var remaining = MaxMessageLength - current.MessageLength;
                    var text = line.TrimStart().TrimEnd();
                    if (text.Length > remaining)
                    {
                        text = text[..Math.Max(0, remaining)] + TruncatedMarker;
                        current.MessageTruncated = true;
                    }
                    current.MessageLength += text.Length;
                    current.Message.Add(text);
                    continue;
                }
                if (mode == 2)
                {
                    var f = Frame.Match(line);
                    if (f.Success && current.Frames.Count < MaxFrames)
                    {
                        var path = f.Groups["path"].Value.Replace('\\', '/');
                        var rel = Relative(path, root);
                        if (rel != null)
                            current.Frames.Add($"at {f.Groups["frame"].Value} in {rel}:line {f.Groups["n"].Value}");
                    }
                    continue;
                }
                if (mode == 3) continue;
            }

            if (TryBuildError(line, root, out var error) && seenErrors.Add(error))
                errors.Add(error);
        }

        if (errors.Count == 0 && tests.Count == 0)
            return null;

        var items = new List<string>();
        var kinds = new List<bool>(); // true = build error
        foreach (var e in errors) { items.Add("- " + e); kinds.Add(true); }
        foreach (var t in tests) { items.Add(RenderTest(t)); kinds.Add(false); }

        var full = Render(items, kinds, items.Count, errors.Count, tests.Count, summaries);
        if (full.Length <= maxLength)
            return full;

        var kept = 0;
        for (var n = 1; n <= items.Count; n++)
        {
            if (Render(items, kinds, n, errors.Count, tests.Count, summaries).Length > maxLength) break;
            kept = n;
        }

        // Not even one item fits: the first item is cut instead.
        var result = Render(items, kinds, Math.Max(kept, 1), errors.Count, tests.Count, summaries);
        if (result.Length > maxLength)
        {
            var keep = Math.Max(0, maxLength - TruncatedMarker.Length);
            result = result[..Math.Min(keep, result.Length)] + TruncatedMarker;
            if (result.Length > maxLength) result = result[..Math.Max(0, maxLength)];
        }
        return result;
    }

    private static string RenderTest(TestItem t)
    {
        var sb = new StringBuilder();
        sb.Append("- ").Append(t.Name);
        foreach (var m in t.Message) sb.Append("\n  ").Append(m);
        foreach (var f in t.Frames) sb.Append("\n  ").Append(f);
        return sb.ToString();
    }

    private static string Render(List<string> items, List<bool> kinds, int count, int totalErrors, int totalTests, List<string> summaries)
    {
        var keptErrors = 0;
        var keptTests = 0;
        for (var i = 0; i < count; i++)
            if (kinds[i]) keptErrors++; else keptTests++;

        var sections = new List<string>();
        if (keptErrors > 0)
        {
            var sb = new StringBuilder($"Build errors ({totalErrors}):");
            for (var i = 0; i < count; i++)
                if (kinds[i]) sb.Append('\n').Append(items[i]);
            sections.Add(sb.ToString());
        }
        if (keptTests > 0)
        {
            var sb = new StringBuilder($"Failed tests ({totalTests}):");
            for (var i = 0; i < count; i++)
                if (!kinds[i]) sb.Append('\n').Append(items[i]);
            sections.Add(sb.ToString());
        }
        if (summaries.Count > 0)
            sections.Add("Test summary:\n" + string.Join("\n", summaries));
        if (keptErrors < totalErrors || keptTests < totalTests)
            sections.Add($"… {totalErrors - keptErrors} more build error(s) and {totalTests - keptTests} more failing test(s) not shown.");
        return string.Join("\n\n", sections);
    }

    private static bool TryBuildError(string line, string root, out string error)
    {
        error = "";
        var m = BuildErrorWithLine.Match(line);
        if (m.Success)
        {
            var file = RelativeOrSame(m.Groups["file"].Value.Trim(), root);
            var pos = m.Groups["line"].Value + (m.Groups["col"].Success ? "," + m.Groups["col"].Value : "");
            error = $"{file}({pos}): error {m.Groups["code"].Value}: {m.Groups["msg"].Value}";
            return true;
        }
        m = BuildErrorNoFile.Match(line);
        if (m.Success)
        {
            var file = RelativeOrSame(m.Groups["file"].Value.Trim(), root);
            error = $"{file}: error {m.Groups["code"].Value}: {m.Groups["msg"].Value}";
            return true;
        }
        return false;
    }

    private static string RelativeOrSame(string path, string root)
        => Relative(path.Replace('\\', '/'), root) ?? path;

    // path uses forward slashes; returns null when not under root.
    private static string? Relative(string path, string root)
    {
        if (root.Length == 0) return null;
        if (path.Length > root.Length
            && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && path[root.Length] == '/')
            return path[(root.Length + 1)..];
        return null;
    }
}
