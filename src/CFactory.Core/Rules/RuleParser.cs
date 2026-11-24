namespace CFactory.Core;

public sealed class RuleFormatException(string reason) : Exception(reason);

/// <summary>Reads a rule file: a small front matter (kind, severity, repos, paths) followed by the rule text.</summary>
public static class RuleParser
{
    public static Rule Parse(string id, string content)
    {
        var lines = content.TrimStart('﻿').Replace("\r\n", "\n").Split('\n');
        if (lines[0] != "---") throw new RuleFormatException("no front matter");
        var end = Array.IndexOf(lines, "---", 1);
        if (end < 0) throw new RuleFormatException("front matter is not closed");

        var values = new Dictionary<string, string>();
        foreach (var line in lines[1..end])
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var colon = line.IndexOf(':');
            if (colon < 0) throw new RuleFormatException($"line '{line}' is not 'key: value'");
            var key = line[..colon].Trim();
            if (key is not ("kind" or "severity" or "repos" or "paths"))
                throw new RuleFormatException($"unknown key '{key}'");
            if (!values.TryAdd(key, line[(colon + 1)..].Trim()))
                throw new RuleFormatException($"duplicate key '{key}'");
        }

        if (!values.TryGetValue("kind", out var kindValue)) throw new RuleFormatException("kind is required");
        var kind = Unquote(kindValue) switch
        {
            "coding" => RuleKind.Coding,
            "review" => RuleKind.Review,
            var other => throw new RuleFormatException($"unknown kind '{other}'"),
        };
        var severity = RuleSeverity.Must;
        if (values.TryGetValue("severity", out var severityValue))
            severity = Unquote(severityValue) switch
            {
                "must" => RuleSeverity.Must,
                "should" => RuleSeverity.Should,
                var other => throw new RuleFormatException($"unknown severity '{other}'"),
            };

        var repos = values.TryGetValue("repos", out var r) ? ParseList("repos", r) : [];
        var paths = values.TryGetValue("paths", out var p) ? ParseList("paths", p) : [];
        foreach (var glob in paths)
            if (glob.Contains('\\')) throw new RuleFormatException($"path '{glob}' must use forward slashes");

        var text = string.Join("\n", lines[(end + 1)..]).Trim();
        if (text.Length == 0) throw new RuleFormatException("the rule text is empty");
        return new Rule(id, kind, severity, repos, paths, text);
    }

    private static List<string> ParseList(string key, string value)
    {
        var items = value.StartsWith('[') && value.EndsWith(']')
            ? value[1..^1].Split(',').Select(Unquote).Where(i => i.Length > 0).ToList()
            : [Unquote(value)];
        if (items.Count == 0 || items.Any(i => i.Length == 0))
            throw new RuleFormatException($"{key} must not be an empty list");
        return items;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        return value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1] : value;
    }
}
