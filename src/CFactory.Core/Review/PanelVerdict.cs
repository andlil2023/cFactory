using System.Text.Json;

namespace CFactory.Core;

/// <summary>The verdict of a panel reviewer other than acceptance. The factory decides: it passes iff no finding is Must.</summary>
public sealed record PanelVerdict(string Summary, IReadOnlyList<ReviewFinding> Findings)
{
    public bool Passed => Findings.All(f => f.Severity != RuleSeverity.Must);

    /// <summary>Null when the text is unreadable. The agent's own "approved" is ignored.</summary>
    public static PanelVerdict? Parse(string? finalText, IReadOnlyList<Rule> given)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;
        if (!root.TryGetProperty("findings", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReviewVerdict.ReadFinding(item, given) is not { } finding) return null;
            findings.Add(finding);
        }
        return new PanelVerdict(ReviewVerdict.Text(root, "summary") ?? "", findings);
    }
}
