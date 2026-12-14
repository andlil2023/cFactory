using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Choose whole, verbatim records from one failed command. Never use text to decide its outcome.</summary>
internal static partial class FinalConsoleExcerpt
{
    internal const int MaxCharacters = 30_000;

    // Evidence bands, not an exhaustive error parser. Unknown output retains the most recent context.
    private enum Band { Diagnostic, ErrorWithDetail, BareError, Context, Progress, Repeat }
    private readonly record struct Block(int Start, int Length, int Characters, Band Band);

    internal static string Select(IReadOnlyList<string> lines)
    {
        if (lines.Count <= FinalCommandEvidence.MaxLines && lines.Sum(s => (long)s.Length + 1) <= MaxCharacters + 1L)
            return string.Join('\n', lines);

        var blocks = new List<Block>();
        var seenErrors = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Count;)
        {
            var start = i++;
            var line = lines[start].Trim();
            Band band;
            if (IsTestHeader(line) || IsMessageLabel(line) || IsComparison(line))
            {
                // Keep the failure, its assertion, and any split expected/actual values together. Stack
                // frames and general test output are context, not part of the assertion record.
                if (IsTestHeader(line) && i < lines.Count && IsMessageLabel(lines[i].Trim())) i++;
                if (IsMessageLabel(lines[i - 1].Trim()) && i < lines.Count && !IsComparison(lines[i].Trim()) &&
                    !IsTestHeader(lines[i].Trim()) && !lines[i].Trim().Equals("Stack Trace:", StringComparison.OrdinalIgnoreCase)) i++;
                // A comparison record contains at most one expected and one actual field. Adjacent
                // comparisons must not turn into one unsendable block under either hard limit.
                if (i == start + 1 && IsComparison(line)) ConsumeValue(lines, line, ref i);
                else if (i < lines.Count && IsExpected(lines[i].Trim())) ConsumeField(lines, ref i);
                if (!IsActual(line) && i < lines.Count && IsActual(lines[i].Trim())) ConsumeField(lines, ref i);
                band = Band.Diagnostic;
            }
            else if (CompilerError().IsMatch(line) || line.Equals("Build FAILED.", StringComparison.OrdinalIgnoreCase))
                band = Band.Diagnostic;
            else if (PassingCase().IsMatch(line))
                band = Band.Progress;
            else if (ErrorPrefix().IsMatch(line))
                band = line.Contains(':') ? Band.ErrorWithDetail : Band.BareError;
            else
                band = Band.Context;

            // Duplicate standalone diagnostics can fill leftover space, but not displace distinct causes.
            // Never collapse numeric payloads or deduplicate labels inside an assertion block.
            if (band < Band.Context && i == start + 1 && !seenErrors.Add(lines[start])) band = Band.Repeat;
            var chars = 0;
            for (var j = start; j < i; j++) chars += lines[j].Length + 1;
            blocks.Add(new(start, i - start, chars, band));
        }

        int remaining = FinalCommandEvidence.MaxLines, characters = MaxCharacters + 1; // charge one LF per line, refund the last
        var chosen = new bool[lines.Count];
        // Among unstructured records of equal confidence prefer the less repetitive form.
        // Frequency affects ordering only; every distinct numeric payload still competes for its own slot.
        var forms = blocks.Where(b => b.Band is Band.BareError or Band.Context or Band.Progress)
            .ToDictionary(b => b.Start, b => Numbers().Replace(lines[b.Start], "#"));
        var frequencies = forms.Values.CountBy(form => form, StringComparer.Ordinal).ToDictionary();
        foreach (var b in blocks.OrderBy(b => b.Band)
                     .ThenBy(b => forms.TryGetValue(b.Start, out var form) ? frequencies[form] : 0)
                     .ThenByDescending(b => b.Start))
        {
            if (b.Length > remaining || b.Characters > characters) continue;
            Array.Fill(chosen, true, b.Start, b.Length);
            remaining -= b.Length;
            characters -= b.Characters;
            if (remaining == 0) break;
        }
        return string.Join('\n', lines.Where((_, i) => chosen[i]));
    }

    private static bool IsTestHeader(string s) => s.StartsWith("Failed ", StringComparison.OrdinalIgnoreCase) && s.EndsWith(']');
    private static bool IsMessageLabel(string s) => s.Equals("Error Message:", StringComparison.OrdinalIgnoreCase);
    private static bool IsExpected(string s) => s.StartsWith("Expected:", StringComparison.OrdinalIgnoreCase);
    private static bool IsActual(string s) => s.StartsWith("Actual:", StringComparison.OrdinalIgnoreCase);
    private static bool IsComparison(string s) => IsExpected(s) || IsActual(s);
    private static void ConsumeField(IReadOnlyList<string> lines, ref int i)
    {
        var label = lines[i++].Trim();
        ConsumeValue(lines, label, ref i);
    }
    private static void ConsumeValue(IReadOnlyList<string> lines, string label, ref int i)
    {
        if (label.Length != label.IndexOf(':') + 1 || i >= lines.Count) return;
        var next = lines[i].Trim();
        if (!IsComparison(next) && !IsTestHeader(next) && !IsMessageLabel(next)) i++;
    }

    [GeneratedRegex(@"[0-9]+")]
    private static partial Regex Numbers();
    [GeneratedRegex(@"(?:^|:\s*)(?:fatal\s+)?error\s+[a-z]+\d+\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompilerError();
    [GeneratedRegex(@"^(?:fatal|error)(?:\s|:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ErrorPrefix();
    // Affirmative numbered test/case progress, not an error reporting e.g. that no tests passed.
    [GeneratedRegex(@"^[^:]*\b(?:test|case)\s+\d+\s+passed(?:\s*\([\d.]+\s*(?:ms|s)\))?\.?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PassingCase();
}
