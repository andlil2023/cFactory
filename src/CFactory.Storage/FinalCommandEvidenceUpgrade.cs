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
            var lines = privateLines?.RootElement ?? EmbeddedLines(report);
            if (lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() > FinalCommandEvidence.MaxLines) return null;
            var diagnostic = new List<string>();
            foreach (var item in lines.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } s || !ValidDiagnosticLine(s)) return null;
                diagnostic.Add(s);
            }
            // Classifications came from a separate execution-level report. Corrupt names do not
            // invalidate independently keyed and validated command lines.
            return JsonSerializer.Serialize(new FinalCommandEvidence(diagnostic, true, ClassificationNames(report) ?? []));
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; } // Invalid escaped UTF-16 in an old JSON string.
    }

    private static JsonElement EmbeddedLines(JsonDocument? report)
    {
        var fields = report?.RootElement.EnumerateObject().Where(p => p.NameEquals("commandDiagnostic")).ToArray();
        return fields is { Length: 1 } ? fields[0].Value : default;
    }

    private static string[]? ClassificationNames(JsonDocument? report)
    {
        if (report is null) return null;
        try
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var p in report.RootElement.EnumerateObject())
            {
                if (p.Name is not ("selected" or "trimmed" or "unselected")) continue;
                if (p.Value.ValueKind != JsonValueKind.Array) return null;
                foreach (var item in p.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return null;
                    names.Add(item.GetString()!);
                }
            }
            return [.. names];
        }
        catch (InvalidOperationException) { return null; } // Includes unpaired escaped surrogates.
        catch (JsonException) { return null; }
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
        // The dashboard sends event text verbatim. If we cannot parse and scrub it, never
        // leave its original bytes in public history. A valid ordinary report remains untouched.
        // JSON null preserves the event but is skipped by readers choosing the last readable report.
        const string unavailable = "null";
        if (doc is null || ClassificationNames(doc) is null) return unavailable;
        try
        {
            if (!doc.RootElement.TryGetProperty("commandDiagnostic", out _)) return null;
            using var bytes = new MemoryStream();
            using (var json = new Utf8JsonWriter(bytes))
            {
                json.WriteStartObject();
                foreach (var p in doc.RootElement.EnumerateObject()) if (!p.NameEquals("commandDiagnostic")) p.WriteTo(json);
                json.WriteEndObject();
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }
        catch (InvalidOperationException) { return unavailable; }
        catch (JsonException) { return unavailable; }
    }
}
