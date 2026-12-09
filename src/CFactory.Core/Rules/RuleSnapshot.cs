using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// A capture of validated effective definitions, not a selection for a particular prompt.
/// V1 is compact JSON in UTF-8 without a BOM. Object fields are written in the order shown
/// by the encoder; definitions are ordered by ordinal ID, then by ordinal encoded definition
/// for tied IDs. List items and effective text are preserved verbatim. Strings emit printable
/// ASCII literally except for quotes and backslashes; all other UTF-16 code units use uppercase
/// four-digit JSON Unicode escapes. Escapes represent individual code units, including unpaired
/// surrogates. The revision is uppercase hex SHA-256 over these bytes, including the version,
/// but excluding run identity, provenance and rules-folder location.
/// </summary>
public sealed class RuleSnapshot
{
    public const int FormatVersion = 1;

    public int Version { get; private init; }
    public string Payload { get; }
    public string Revision { get; }
    public RuleSet Definitions { get; }

    /// <summary>All captured occurrences, in the same canonical order as Definitions.Rules.</summary>
    public IReadOnlyList<RuleDefinitionReference> Inventory => _identities.Value.Inventory;

    private readonly Lazy<(IReadOnlyList<RuleDefinitionReference> Inventory, Dictionary<Rule, int> Positions)> _identities;

    private RuleSnapshot(string payload, RuleSet definitions)
    {
        Payload = payload;
        Revision = Hash(payload);
        Definitions = definitions;
        _identities = new(BuildIdentities);
    }

    private (IReadOnlyList<RuleDefinitionReference>, Dictionary<Rule, int>) BuildIdentities()
    {
        var rules = Definitions.Rules;
        var inventory = new RuleDefinitionReference[rules.Count];
        var positions = new Dictionary<Rule, int>(rules.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            // Hash the canonical singleton capture, not a slice of the enclosing snapshot.
            var revision = Hash(EncodeSnapshot(rule.Roles is null ? 1 : 2, [EncodeRule(rule)]));
            inventory[i] = new RuleDefinitionReference(i, rule.Id, revision);
            positions.Add(rule, i);
        }
        return (Array.AsReadOnly(inventory), positions);
    }

    /// <summary>
    /// Maps the exact captured instances used for a request without changing order or multiplicity.
    /// A rule from outside this snapshot cannot identify an occurrence, even if its content matches.
    /// </summary>
    public IReadOnlyList<RuleDefinitionReference> ReferenceSelection(IReadOnlyList<Rule> selected)
    {
        if (selected.Count == 0) return [];

        var (inventory, positions) = _identities.Value;
        var references = new RuleDefinitionReference[selected.Count];
        for (var i = 0; i < selected.Count; i++)
        {
            if (!positions.TryGetValue(selected[i], out var position))
                throw new ArgumentException("Selection contains a rule instance outside the captured snapshot.", nameof(selected));
            references[i] = inventory[position];
        }
        return Array.AsReadOnly(references);
    }

    private static string Hash(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));

    public static RuleSnapshot Capture(RuleSet definitions)
    {
        if (definitions.Problems.Count != 0)
            throw new ArgumentException("Cannot capture a rule set with load problems.", nameof(definitions));

        var ordered = definitions.Rules.Select(rule => rule with
            {
                Repos = Array.AsReadOnly(rule.Repos.ToArray()),
                Paths = Array.AsReadOnly(rule.Paths.ToArray()),
                Roles = rule.Roles is null ? null : Array.AsReadOnly(rule.Roles.ToArray()),
            })
            .Select(rule => (Rule: rule, Encoded: EncodeRule(rule)))
            .OrderBy(entry => entry.Rule.Id, StringComparer.Ordinal)
            .ThenBy(entry => entry.Encoded, StringComparer.Ordinal)
            .ToArray();
        var version = ordered.Any(entry => entry.Rule.Roles is not null) ? 2 : 1;
        var payload = EncodeSnapshot(version, ordered.Select(entry => entry.Encoded));
        return new RuleSnapshot(payload, new RuleSet(Array.AsReadOnly(ordered.Select(entry => entry.Rule).ToArray()), [])) { Version = version };
    }

    private static string EncodeSnapshot(int version, IEnumerable<string> encodedRules) =>
        "{\"version\":" + version.ToString(CultureInfo.InvariantCulture) +
        ",\"rules\":[" + string.Join(",", encodedRules) + "]}";

    /// <summary>Restores definitions without reading Markdown or resolving paths. Invalid data fails closed.</summary>
    public static RuleSnapshot Restore(string payload, string revision)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.GetProperty("version").GetInt32() is not (1 or 2))
                throw new InvalidDataException("Unsupported rule snapshot version.");

            var rules = root.GetProperty("rules").EnumerateArray().Select(DecodeRule).ToArray();
            var snapshot = Capture(new RuleSet(rules, []));
            if (snapshot.Payload != payload || snapshot.Revision != revision)
                throw new InvalidDataException("Rule snapshot payload or revision does not match the canonical capture.");

            return snapshot;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("Invalid rule snapshot payload.", e);
        }
    }

    private static string EncodeRule(Rule rule)
    {
        var result = new StringBuilder("{\"id\":");
        AppendString(result, rule.Id);
        result.Append(",\"kind\":");
        AppendString(result, rule.Kind switch
        {
            RuleKind.Coding => "coding",
            RuleKind.Review => "review",
            _ => throw new ArgumentOutOfRangeException(nameof(rule), "Unknown rule kind."),
        });
        result.Append(",\"severity\":");
        AppendString(result, rule.Severity switch
        {
            RuleSeverity.Must => "must",
            RuleSeverity.Should => "should",
            _ => throw new ArgumentOutOfRangeException(nameof(rule), "Unknown rule severity."),
        });
        result.Append(",\"repos\":");
        AppendList(result, rule.Repos);
        result.Append(",\"paths\":");
        AppendList(result, rule.Paths);
        if (rule.Roles is not null)
        {
            result.Append(",\"roles\":");
            AppendList(result, rule.Roles.Select(role => role switch
            {
                RuleRole.Investigate => "investigate", RuleRole.Replan => "replan",
                RuleRole.Implement => "implement", RuleRole.Review => "review",
                _ => throw new ArgumentOutOfRangeException(nameof(rule), "Unknown rule role."),
            }).ToArray());
        }
        result.Append(",\"text\":");
        AppendString(result, rule.Text);
        return result.Append('}').ToString();
    }

    private static void AppendList(StringBuilder result, IReadOnlyList<string> values)
    {
        result.Append('[');
        for (var i = 0; i < values.Count; i++)
        {
            if (i != 0) result.Append(',');
            AppendString(result, values[i]);
        }
        result.Append(']');
    }

    private static void AppendString(StringBuilder result, string value)
    {
        result.Append('"');
        foreach (var ch in value)
        {
            if (ch is >= ' ' and <= '~' and not ('"' or '\\')) result.Append(ch);
            else result.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
        }
        result.Append('"');
    }

    private static Rule DecodeRule(JsonElement element) => new(
        RequiredString(element.GetProperty("id")),
        RequiredString(element.GetProperty("kind")) switch
        {
            "coding" => RuleKind.Coding,
            "review" => RuleKind.Review,
            _ => throw new InvalidDataException("Unknown snapshot rule kind."),
        },
        RequiredString(element.GetProperty("severity")) switch
        {
            "must" => RuleSeverity.Must,
            "should" => RuleSeverity.Should,
            _ => throw new InvalidDataException("Unknown snapshot rule severity."),
        },
        element.GetProperty("repos").EnumerateArray().Select(RequiredString).ToArray(),
        element.GetProperty("paths").EnumerateArray().Select(RequiredString).ToArray(),
        RequiredString(element.GetProperty("text")))
    {
        Roles = element.TryGetProperty("roles", out var roles)
            ? roles.EnumerateArray().Select(value => RequiredString(value) switch
            {
                "investigate" => RuleRole.Investigate, "replan" => RuleRole.Replan,
                "implement" => RuleRole.Implement, "review" => RuleRole.Review,
                _ => throw new InvalidDataException("Unknown snapshot rule role."),
            }).ToArray() : null,
    };

    private static string RequiredString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Expected a snapshot rule string.");

        // Read the validated JSON token without GetString, which rejects unpaired surrogates.
        var token = element.GetRawText().AsSpan()[1..^1];
        if (token.IndexOf('\\') < 0) return token.ToString();

        var result = new StringBuilder(token.Length);
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] != '\\')
            {
                result.Append(token[i]);
                continue;
            }

            // JSON parsing has already checked the escape syntax and length.
            if (token[++i] != 'u')
                throw new InvalidDataException("Expected a v1 Unicode escape in a snapshot rule string.");
            result.Append((char)ushort.Parse(token.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture));
            i += 4;
        }
        return result.ToString();
    }
}
