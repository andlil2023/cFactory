using System.Text.Json;
using CFactory.Core;

namespace CFactory.Agents;

public abstract record ClaudeEvent;
public sealed record ClaudeOutput(AgentOutput Output) : ClaudeEvent;
public sealed record ClaudeResult(bool IsError, string? ErrorText, int InputTokens, int OutputTokens) : ClaudeEvent;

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
                "result" => [ParseResult(root)],
                _ => [],
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return [];
        }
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
                    events.Add(new ClaudeOutput(new AgentOutput("tool", $"{name} {input}".TrimEnd())));
                    break;
            }
        }
        return events;
    }

    private static ClaudeResult ParseResult(JsonElement root)
    {
        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        string? errorText = null;
        if (isError)
        {
            errorText = GetString(root, "result");
            if (string.IsNullOrWhiteSpace(errorText))
                errorText = GetString(root, "terminal_reason") ?? GetString(root, "subtype") ?? "unknown error";
        }

        int input = 0, output = 0;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            input = GetInt(usage, "input_tokens") + GetInt(usage, "cache_creation_input_tokens") + GetInt(usage, "cache_read_input_tokens");
            output = GetInt(usage, "output_tokens");
        }
        return new ClaudeResult(isError, errorText, input, output);
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int GetInt(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
}
