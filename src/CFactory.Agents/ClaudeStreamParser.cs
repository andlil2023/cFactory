using System.Text.Json;
using CFactory.Core;

namespace CFactory.Agents;

public abstract record ClaudeEvent;
public sealed record ClaudeOutput(AgentOutput Output) : ClaudeEvent;
public sealed record ClaudeResult(bool IsError, string? ErrorText, int InputTokens, int OutputTokens, string? ResultText = null,
    int? CacheCreationTokens = null, int? CacheReadTokens = null, decimal? CostUsd = null, int? Turns = null,
    long? ApiDurationMs = null) : ClaudeEvent;

/// <summary>A rate_limit_event line: its status and resetsAt (Unix seconds, null when missing).</summary>
public sealed record ClaudeRateLimit(string Status, long? ResetsAt) : ClaudeEvent;

/// <summary>
/// Parses one line of `claude -p --output-format stream-json --verbose` output.
/// Shapes are documented in docs/claude-cli-notes.md. Unknown or malformed lines yield no events.
/// </summary>
public static class ClaudeStreamParser
{
    public static IReadOnlyList<ClaudeEvent> ParseLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return [];
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];
            return GetString(root, "type") switch
            {
                "system" => ParseSystem(root),
                "assistant" => ParseAssistant(root),
                "user" => ParseUser(root),
                "result" => [ParseResult(root)],
                "rate_limit_event" => ParseRateLimit(root),
                _ => [],
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return [];
        }
    }

    private static IReadOnlyList<ClaudeEvent> ParseRateLimit(JsonElement root)
    {
        if (!root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object) return [];
        var status = GetString(info, "status");
        if (string.IsNullOrWhiteSpace(status)) return [];
        long? resetsAt = info.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out var n) ? n : null;
        return [new ClaudeRateLimit(status, resetsAt)];
    }

    private static readonly string[] LimitTexts = ["usage limit", "rate limit", "limit reached"];

    /// <summary>
    /// Decides whether a result stopped the agent by a usage limit: the result is an error and either the last
    /// rate_limit_event had a status other than "allowed" or the error text matches a limit pattern.
    /// The reset time is the last event's resetsAt when greater than 0.
    /// </summary>
    public static (bool Limited, DateTimeOffset? ResetsAt) EvaluateLimit(ClaudeResult result, ClaudeRateLimit? lastEvent)
    {
        if (!result.IsError) return (false, null);
        var limited = (lastEvent is not null && !string.Equals(lastEvent.Status, "allowed", StringComparison.OrdinalIgnoreCase))
            || (result.ErrorText is { } text && LimitTexts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase)));
        if (!limited) return (false, null);
        DateTimeOffset? resets = lastEvent?.ResetsAt is > 0 and <= 253402300799 and var s ?DateTimeOffset.FromUnixTimeSeconds(s) : null;
        return (true, resets);
    }

    private static IReadOnlyList<ClaudeEvent> ParseSystem(JsonElement root)
    {
        if (GetString(root, "subtype") != "init") return [];
        var model = GetString(root, "model");
        return [new ClaudeOutput(new AgentOutput("system", model is null ? "Session started" : $"Session started (model {model})"))];
    }

    private static IReadOnlyList<ClaudeEvent> ParseAssistant(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return [];
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return [];

        // An assistant line carrying an "error" field (e.g. model_not_found) is the CLI's own error message.
        var textKind = GetString(root, "error") is null ? "text" : "error";
        var events = new List<ClaudeEvent>();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            switch (GetString(block, "type"))
            {
                case "text":
                    var text = GetString(block, "text");
                    if (!string.IsNullOrEmpty(text)) events.Add(new ClaudeOutput(new AgentOutput(textKind, text)));
                    break;
                case "tool_use":
                    var name = GetString(block, "name") ?? "tool";
                    var input = block.TryGetProperty("input", out var i) ? i.GetRawText() : "";
                    events.Add(new ClaudeOutput(new AgentOutput("tool", Cap($"{name} {input}".TrimEnd()))));
                    break;
            }
        }
        return events;
    }

    /// <summary>
    /// A user line carries tool results. Successful results are not shown (the tool call already is); a failed one
    /// (is_error, e.g. a permission denial) becomes an error line.
    /// </summary>
    private static IReadOnlyList<ClaudeEvent> ParseUser(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) return [];
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return [];

        var events = new List<ClaudeEvent>();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object || GetString(block, "type") != "tool_result") continue;
            if (!block.TryGetProperty("is_error", out var isError) || isError.ValueKind != JsonValueKind.True) continue;
            events.Add(new ClaudeOutput(new AgentOutput("error", Cap("Tool error: " + ToolResultText(block)))));
        }
        return events;
    }

    /// <summary>A tool result's content is a string or an array of blocks; the text blocks are joined.</summary>
    private static string ToolResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content)) return "";
        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString() ?? "",
            JsonValueKind.Array => string.Join('\n', content.EnumerateArray()
                .Where(b => b.ValueKind == JsonValueKind.Object && GetString(b, "type") == "text")
                .Select(b => GetString(b, "text"))
                .OfType<string>()),
            _ => "",
        };
    }

    private const string TruncatedMarker = "… [truncated]";

    private static string Cap(string text) =>
        text.Length <= ClaudeArgs.MaxToolText ? text : text[..ClaudeArgs.MaxToolText] + TruncatedMarker;

    private static ClaudeResult ParseResult(JsonElement root)
    {
        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        string? errorText = null, resultText = null;
        if (!isError) resultText = GetString(root, "result");
        else
        {
            errorText = GetString(root, "result");
            if (string.IsNullOrWhiteSpace(errorText))
                errorText = GetString(root, "terminal_reason") ?? GetString(root, "subtype") ?? "unknown error";
        }

        int input = 0, output = 0;
        int? cacheCreation = null, cacheRead = null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            input = GetInt(usage, "input_tokens") + GetInt(usage, "cache_creation_input_tokens") + GetInt(usage, "cache_read_input_tokens");
            output = GetInt(usage, "output_tokens");
            cacheCreation = GetNullableInt(usage, "cache_creation_input_tokens");
            cacheRead = GetNullableInt(usage, "cache_read_input_tokens");
        }
        decimal? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDecimal(out var d) ? d : null;
        long? apiMs = root.TryGetProperty("duration_api_ms", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt64(out var ms) ? ms : null;
        return new ClaudeResult(isError, errorText, input, output, resultText, cacheCreation, cacheRead, cost,
            GetNullableInt(root, "num_turns"), apiMs);
    }

    private static int? GetNullableInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int GetInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
}
