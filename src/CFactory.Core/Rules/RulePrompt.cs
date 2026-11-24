namespace CFactory.Core;

/// <summary>How rules appear in an agent's prompt and in its execution's output.</summary>
public static class RulePrompt
{
    /// <summary>
    /// A &lt;rules&gt; block with one &lt;rule&gt; element per rule, in the order given; "" when there are none.
    /// The rule text cannot close its element or the block early.
    /// </summary>
    public static string Block(IReadOnlyList<Rule> rules)
    {
        if (rules.Count == 0) return "";

        var nl = Environment.NewLine;
        var elements = rules.Select(rule =>
            $"<rule id=\"{rule.Id}\" kind=\"{Lower(rule.Kind)}\" severity=\"{Lower(rule.Severity)}\" paths=\"{Paths(rule)}\">" +
            nl + Escape(rule.Text) + nl + "</rule>");
        return "<rules>" + nl + string.Join(nl, elements) + nl + "</rules>";
    }

    /// <summary>"rules: a, b" naming the rules given, or "rules: none".</summary>
    public static string Note(IReadOnlyList<Rule> rules) =>
        "rules: " + (rules.Count == 0 ? "none" : string.Join(", ", rules.Select(r => r.Id)));

    internal static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static string Paths(Rule rule) => rule.Paths.Count == 0 ? "all" : string.Join(", ", rule.Paths);

    // The same escaping as the snapshot's </pbi>: the stored rule text is never changed.
    private static string Escape(string text) => text
        .Replace("</rules>", @"<\/rules>", StringComparison.Ordinal)
        .Replace("</rule>", @"<\/rule>", StringComparison.Ordinal);
}
