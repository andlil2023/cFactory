using System.Globalization;
using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// The verdict read from a review agent's final message. The factory, not the reviewer, decides the outcome: the
/// attempt is approved when no finding is <see cref="RuleSeverity.Must"/>.
/// </summary>
public sealed record ReviewVerdict(string Summary, IReadOnlyList<ReviewFinding> Findings)
{
    private const string Fence = "```";

    public bool Approved => Findings.All(f => f.Severity != RuleSeverity.Must);

    /// <summary>
    /// Null when the text is unreadable. The verdict is one JSON object at the end of the text: text before it is
    /// allowed, after it only white space and one closing code fence. A finding naming a rule in
    /// <paramref name="given"/> (ignoring case) takes that rule's severity and its id as written in the rule file.
    /// </summary>
    public static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given)
    {
        var text = WithoutClosingFence((finalText ?? "").Trim());
        if (!text.EndsWith('}')) return null;

        using var document = FirstObjectToTheEnd(text);
        if (document is null) return null;
        var root = document.RootElement;

        if (!root.TryGetProperty("findings", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReadFinding(item, given) is not { } finding) return null;
            findings.Add(finding);
        }
        return new ReviewVerdict(Text(root, "summary") ?? "", findings);
    }

    /// <summary>The text without one trailing line that is a code fence, trimmed again.</summary>
    private static string WithoutClosingFence(string text)
    {
        if (!text.EndsWith(Fence, StringComparison.Ordinal)) return text;
        var lineStart = text.LastIndexOf('\n') + 1;
        return text[lineStart..].Trim() == Fence ? text[..lineStart].Trim() : text;
    }

    /// <summary>The leftmost '{' from which the rest of the text is exactly one JSON object; null when there is none.</summary>
    private static JsonDocument? FirstObjectToTheEnd(string text)
    {
        for (var start = text.IndexOf('{'); start >= 0; start = text.IndexOf('{', start + 1))
        {
            try
            {
                var document = JsonDocument.Parse(text.AsMemory(start));
                if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
                document.Dispose();
            }
            catch (JsonException)
            {
                // Not a JSON object from here to the end (quoted JSON, a brace in prose): try the next '{'.
            }
        }
        return null;
    }

    private static ReviewFinding? ReadFinding(JsonElement item, IReadOnlyList<Rule> given)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var problem = Text(item, "problem");
        if (string.IsNullOrWhiteSpace(problem)) return null;
        RuleSeverity severity;
        switch (Text(item, "severity")?.ToLowerInvariant())
        {
            case "must": severity = RuleSeverity.Must; break;
            case "should": severity = RuleSeverity.Should; break;
            default: return null;
        }

        var rule = Text(item, "rule");
        if (rule is not null && given.FirstOrDefault(r => string.Equals(r.Id, rule, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            // A rule the reviewer was given decides the severity, whatever the reviewer wrote.
            severity = known.Severity;
            rule = known.Id;
        }
        return new ReviewFinding(severity, rule, Text(item, "file"), Line(item), problem, Text(item, "fix"));
    }

    /// <summary>The member when it is a JSON string; null when it is missing or of another type.</summary>
    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A JSON number or a string holding a whole number; anything else is no line.</summary>
    private static int? Line(JsonElement element)
    {
        if (!element.TryGetProperty("line", out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
    }
}
