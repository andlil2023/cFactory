using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Explicit successful scripts for panel edit requests, not a fallback for malformed responses.</summary>
public static class PanelReply
{
    public const string Marker = "\nPanel disposition response contract:\n";

    public static string[] Ids(AgentRequest request)
    {
        var contract = request.Prompt.LastIndexOf(Marker, StringComparison.Ordinal);
        Assert.True(contract >= 0, "Expected a panel handoff contract");
        var start = request.Prompt.IndexOf('[', contract);
        var end = request.Prompt.IndexOf(']', start);
        return JsonSerializer.Deserialize<string[]>(request.Prompt[start..(end + 1)])!;
    }

    public static string? Success(AgentRequest request, bool dispute = false)
    {
        if (request.Role != "implement" || !request.Prompt.Contains(Marker, StringComparison.Ordinal)) return null;
        return JsonSerializer.Serialize(new { dispositions = Ids(request).Select(id => dispute
            ? (object)new { id, status = "disputed", justification = "The guard at a.cs:7 already excludes this case." }
            : new { id, status = "addressed", change = "Added guard", reference = "a.cs:7" }) });
    }
}
