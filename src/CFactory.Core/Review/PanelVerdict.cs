using System.Text.Json;

namespace CFactory.Core;

/// <summary>The verdict of a panel reviewer other than acceptance. The factory decides: it passes iff no finding is Must.</summary>
public sealed record PanelVerdict(string Summary, IReadOnlyList<ReviewFinding> Findings)
{
    public bool Passed => Findings.All(f => f.Severity != RuleSeverity.Must);

    // A reviewer can withhold approval for missing factory proof, never confer it through a routing hint.
    internal static bool? MissingExecution(JsonElement item)
    {
        bool? value = null;
        foreach (var field in item.EnumerateObject().Where(p => p.NameEquals("missingExecutionEvidence")))
        {
            if (value is not null || field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            value = field.Value.GetBoolean();
        }
        return value ?? false;
    }

    internal static ReviewFinding? ReadPanelFinding(JsonElement item, IReadOnlyList<Rule> given)
    {
        if (ReviewVerdict.ReadFinding(item, given) is not { } finding || MissingExecution(item) is not { } missing ||
            (missing && finding.Severity != RuleSeverity.Must)) return null;
        var target = ReviewVerdict.Text(item, "repairTest");
        return finding with
        {
            MissingExecutionEvidence = missing,
            RepairTest = !missing && target is { Length: > 0 and <= 512 } && target.Contains('.') &&
                target.Split('.').All(part => part.Length > 0 && !char.IsDigit(part[0]) &&
                    part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) &&
                item.EnumerateObject().Count(p => p.NameEquals("repairTest")) == 1 ? target : null
        };
    }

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
            if (ReadPanelFinding(item, given) is not { } finding) return null;
            findings.Add(finding);
        }
        return new PanelVerdict(ReviewVerdict.Text(root, "summary") ?? "", findings);
    }
}
