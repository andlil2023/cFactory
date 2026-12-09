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
            if (key is not ("kind" or "severity" or "repos" or "paths" or "roles"))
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
        IReadOnlyList<RuleRole>? roles = values.TryGetValue("roles", out var targets)
            ? ParseList("roles", targets).Select(ParseRole).ToArray() : null;
        return new Rule(id, kind, severity, repos, paths, text) { Roles = roles };
    }

    /// <summary>
    /// A list <c>[a, "b", 'c']</c> or a single item. A typo is refused rather than read as a literal item, so a rule
    /// never silently stops applying.
    /// </summary>
    internal static RuleRole ParseRole(string value) => value switch
    {
        "investigate" => RuleRole.Investigate,
        "replan" => RuleRole.Replan,
        "implement" => RuleRole.Implement,
        "review" => RuleRole.Review,
        _ => throw new RuleFormatException($"unknown role '{value}'"),
    };

    private static List<string> ParseList(string key, string value)
    {
        var opens = value.StartsWith('[');
        if (opens != value.EndsWith(']')) throw new RuleFormatException($"{key} has an unclosed list");

        List<string> items;
        if (opens)
        {
            var inner = value[1..^1];
            items = inner.Trim().Length == 0 ? [] : [.. SplitOutsideQuotes(inner).Select(i => ParseItem(key, i))];
        }
        else
        {
            if (value.Length > 0 && value[0] is not ('"' or '\'') && value.Contains(','))
                throw new RuleFormatException($"{key} lists several items without [ ]");
            items = value.Length == 0 ? [] : [ParseItem(key, value)];
        }
        if (items.Count == 0) throw new RuleFormatException($"{key} must not be an empty list");
        return items;
    }

    /// <summary>The items between the commas that are not inside quotes.</summary>
    private static List<string> SplitOutsideQuotes(string value)
    {
        var parts = new List<string>();
        var start = 0;
        var quote = '\0';
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == ',')
            {
                parts.Add(value[start..i]);
                start = i + 1;
            }
        }
        parts.Add(value[start..]);
        return parts;
    }

    private static string ParseItem(string key, string raw)
    {
        var item = raw.Trim();
        if (item.Length > 0 && item[0] is '"' or '\'')
        {
            if (item.IndexOf(item[0], 1) != item.Length - 1)
                throw new RuleFormatException($"{key} has a badly quoted item");
            item = item[1..^1];
        }
        if (item.Length == 0) throw new RuleFormatException($"{key} has an empty item");
        if (item.IndexOfAny(['[', ']', '"', '\'']) >= 0)
            throw new RuleFormatException($"{key} item '{item}' contains a character that is not allowed");
        return item;
    }

    private static string Unquote(string value)
    {
        value = value.Trim();
        return value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1] : value;
    }
}
