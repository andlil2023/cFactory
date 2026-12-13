using System.Text;
using System.Text.Json;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    // These functions exist only to translate the two older pilot formats in the migration transaction.
    private static async Task UpgradeFinalEvidenceAsync(SqliteConnection conn)
    {
        conn.CreateFunction<string, string?>("cf_embedded_evidence", text => LegacyEvidence(null, text), isDeterministic: true);
        conn.CreateFunction<string, string?, string?>("cf_private_evidence", LegacyEvidence, isDeterministic: true);
        conn.CreateFunction<string, string?>("cf_public_miss", WithoutPrivateField, isDeterministic: true);
        await ExecAsync(conn, Schema.UpgradeToV31);
        await using var old = Cmd(conn, "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='final_verification_failure_excerpts'");
        if (await old.ExecuteScalarAsync() is not null) await ExecAsync(conn, Schema.ImportLegacyPrivateExcerpts);
        // Scrub even an ambiguous excerpt. Do not rewrite ordinary classifications.
        await ExecAsync(conn, "UPDATE output_events SET text=cf_public_miss(text) WHERE kind='test-impact-misses' AND cf_public_miss(text) IS NOT NULL");
    }

    private static string? LegacyEvidence(string? linesJson, string? eventJson)
    {
        try
        {
            using var report = ObjectOrNull(eventJson);
            using var privateLines = linesJson is null ? null : JsonDocument.Parse(linesJson);
            var embedded = report?.RootElement.EnumerateObject().Where(p => p.NameEquals("commandDiagnostic")).ToArray();
            var lines = privateLines?.RootElement ?? (embedded is { Length: 1 } ? embedded[0].Value : default);
            if (lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() > FinalCommandEvidence.MaxLines) return null;
            var diagnostic = new List<string>();
            foreach (var item in lines.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } s || !ValidDiagnosticLine(s)) return null;
                diagnostic.Add(s);
            }
            var tests = new SortedSet<string>(StringComparer.Ordinal);
            if (report is not null)
                foreach (var p in report.RootElement.EnumerateObject())
                    if (p.Name is "selected" or "trimmed" or "unselected" && p.Value.ValueKind == JsonValueKind.Array)
                        foreach (var t in p.Value.EnumerateArray())
                            if (t.ValueKind == JsonValueKind.String) tests.Add(t.GetString()!);
            return JsonSerializer.Serialize(new FinalCommandEvidence(diagnostic, true, [.. tests]));
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; } // Invalid escaped UTF-16 in an old JSON string.
    }

    private static JsonDocument? ObjectOrNull(string? text)
    {
        if (text is null) return null;
        try
        {
            var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    private static string? WithoutPrivateField(string text)
    {
        using var doc = ObjectOrNull(text);
        if (doc is null || !doc.RootElement.TryGetProperty("commandDiagnostic", out _)) return null;
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            foreach (var p in doc.RootElement.EnumerateObject()) if (!p.NameEquals("commandDiagnostic")) p.WriteTo(json);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
