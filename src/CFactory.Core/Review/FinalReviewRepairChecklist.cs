using System.Text;

namespace CFactory.Core;

/// <summary>Builds repair material from individually selected panel items; it never expands selection.</summary>
internal static class FinalReviewRepairChecklist
{
    internal sealed record Item(string Reference, string Problem, string? FixOrReason,
        IReadOnlyList<CriterionEvidence>? Evidence = null);

    internal sealed record Group(string? DecisionRule, IReadOnlyList<Item> Members);

    internal static IReadOnlyList<Group> GroupSelected(IEnumerable<Item> selected)
    {
        var groups = new List<(string? Rule, List<Item> Members)>();
        foreach (var item in selected)
        {
            var rule = DecisionRule(item.FixOrReason);
            var index = rule is null ? -1 : groups.FindIndex(g =>
                g.Rule is not null && string.Equals(g.Rule, rule, StringComparison.OrdinalIgnoreCase));
            if (index < 0) groups.Add((rule, [item]));
            else groups[index].Members.Add(item);
        }
        return groups.Select(g => new Group(g.Rule, g.Members)).ToList();
    }

    internal static string Render(IEnumerable<Item> selected)
    {
        var text = new StringBuilder();
        foreach (var group in GroupSelected(selected))
        {
            text.AppendLine(group.DecisionRule is null ? "### Individual blocker" : $"### Decision rule: {group.DecisionRule}");
            foreach (var item in group.Members)
            {
                text.AppendLine($"- {item.Reference}: {item.Problem}");
                if (!string.IsNullOrWhiteSpace(item.FixOrReason)) text.AppendLine(item.FixOrReason);
                if (item.Evidence is not null)
                    foreach (var evidence in item.Evidence)
                        text.AppendLine($"Original review evidence: {evidence.File}{(evidence.Line is null ? "" : $":{evidence.Line}")} — {evidence.Note}");
            }
        }
        return text.ToString().TrimEnd();
    }

    private static string? DecisionRule(string? text)
    {
        if (text is null) return null;
        const string prefix = "Decision rule:";
        var rules = text.Split('\n').Select(line => line.Trim())
            .Where(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(line => line[prefix.Length..].Trim()).Where(rule => rule.Length > 0).ToList();
        return rules.Count == 1 ? rules[0] : null;
    }
}
