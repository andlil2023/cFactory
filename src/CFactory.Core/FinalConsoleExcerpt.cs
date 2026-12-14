using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Choose whole, verbatim records from one failed command. Never use text to decide its outcome.</summary>
internal static partial class FinalConsoleExcerpt
{
    internal const int MaxCharacters = 30_000;

    // Evidence bands, not an exhaustive error parser. Unknown output retains the most recent context.
    private enum Band { Diagnostic, ErrorWithDetail, BareError, Context, Progress, Repeat }
    private readonly record struct Block(int Start, int Length, int Characters, Band Band);

    private sealed class VerbatimBlockComparer(IReadOnlyList<string> lines) : IEqualityComparer<Block>
    {
        public bool Equals(Block a, Block b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!StringComparer.Ordinal.Equals(lines[a.Start + i], lines[b.Start + i])) return false;
            return true;
        }

        public int GetHashCode(Block b)
        {
            var hash = new HashCode();
            for (int i = 0; i < b.Length; i++) hash.Add(lines[b.Start + i], StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    internal static string Select(IReadOnlyList<string> lines, IReadOnlyList<string>? failedNames = null)
    {
        // Automatic callers verified the retained lines contain every failed name. A fitting
        // transcript already carries all of them and needs no additional worker labels.
        if (lines.Count <= FinalCommandEvidence.MaxLines && lines.Sum(s => (long)s.Length + 1) <= MaxCharacters + 1L)
            return string.Join('\n', lines);

        var blocks = new List<Block>();
        var seenDiagnostics = new HashSet<Block>(new VerbatimBlockComparer(lines));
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

            var chars = 0;
            for (var j = start; j < i; j++) chars += lines[j].Length + 1;
            var block = new Block(start, i - start, chars, band);
            // Demote only an exact repeat of the whole record, never a shared label or numeric shape.
            if (band < Band.Context && !seenDiagnostics.Add(block)) block = block with { Band = Band.Repeat };
            blocks.Add(block);
        }

        // Reserve a standalone worker label for every identity not yet represented by a header.
        // When an entire block is selected it replaces those labels; each name is refunded once.
        var pending = failedNames is { Count: > 0 } ? failedNames.ToHashSet(StringComparer.Ordinal) : null;
        int remaining = FinalCommandEvidence.MaxLines - (pending?.Count ?? 0);
        int characters = MaxCharacters + 1 - (pending?.Sum(n => n.Length + 1) ?? 0); // one LF per record, refund last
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
            string[]? covered = pending is { Count: > 0 } ? lines.Skip(b.Start).Take(b.Length)
                .Select(FinalRunMisses.FailedTest).OfType<string>().Where(pending.Contains).Distinct(StringComparer.Ordinal).ToArray() : null;
            int cost = b.Length - (covered?.Length ?? 0), chars = b.Characters - (covered?.Sum(n => n.Length + 1) ?? 0);
            if (cost > remaining || chars > characters) continue;
            Array.Fill(chosen, true, b.Start, b.Length);
            if (covered is not null) pending!.ExceptWith(covered);
            remaining -= cost;
            characters -= chars;
            if (remaining == 0 && pending is not { Count: > 0 }) break;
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
