using System.Text.Json;

namespace CFactory.Core;

/// <summary>Finds the JSON object an agent ends its final message with.</summary>
internal static class FinalJson
{
    private const string Fence = "```";

    /// <summary>
    /// The last JSON object of the text, or null when there is none. The object is at the end of the text: text before
    /// it is allowed, after it only white space and one closing code fence. The caller disposes the document.
    /// </summary>
    public static JsonDocument? LastObject(string? finalText)
    {
        var text = WithoutClosingFence((finalText ?? "").Trim());
        return text.EndsWith('}') ? FirstObjectToTheEnd(text) : null;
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
}
