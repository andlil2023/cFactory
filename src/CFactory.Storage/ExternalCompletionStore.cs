using System.Text;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    private static readonly UTF8Encoding ExternalCompletionNoteEncoding = new(false, true);

    public async Task<ExternalCompletionHistory?> GetExternalCompletionAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT revision.id, revision.reported, revision.note_utf8, revision.created_at
            FROM runs AS run
            LEFT JOIN external_completion_revisions AS revision ON revision.run_id = run.id
            WHERE run.id = $run
            ORDER BY revision.id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;

        var revisions = new List<ExternalCompletionRevision>();
        do
        {
            if (!reader.IsDBNull(0))
                revisions.Add(new ExternalCompletionRevision(reader.GetInt64(0), reader.GetBoolean(1),
                    ReadExternalCompletionNote(reader, 2), ParseTime(reader.GetString(3))));
        } while (await reader.ReadAsync());

        return new ExternalCompletionHistory(runId, revisions.AsReadOnly());
    }

    public async Task<ExternalCompletionMarker?> GetExternalCompletionMarkerAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT latest.id, latest.reported
            FROM runs AS run
            LEFT JOIN external_completion_revisions AS latest ON latest.id = (
                SELECT id FROM external_completion_revisions WHERE run_id = run.id ORDER BY id DESC LIMIT 1
            )
            WHERE run.id = $run
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return reader.IsDBNull(0) ? new(runId, null, false) : new(runId, reader.GetInt64(0), reader.GetBoolean(1));
    }

    public async Task<IReadOnlyList<ExternalCompletionRevisionHeader>> ListExternalCompletionRevisionsAsync(
        long runId, long afterRevisionId, long throughRevisionId, int limit)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT id, reported, created_at, length(note_utf8)
            FROM external_completion_revisions
            WHERE run_id = $run AND id > $after AND id <= $through
            ORDER BY id LIMIT $limit
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$after", afterRevisionId);
        cmd.Parameters.AddWithValue("$through", throughRevisionId);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync();
        var revisions = new List<ExternalCompletionRevisionHeader>();
        while (await reader.ReadAsync())
            revisions.Add(new(reader.GetInt64(0), reader.GetBoolean(1), ParseTime(reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetInt32(3)));
        return revisions;
    }

    public async Task<byte[]?> ReadExternalCompletionNoteChunkAsync(long runId, long revisionId, int offset, int limit)
    {
        if (offset < 0) return null;
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT length(note_utf8) FROM external_completion_revisions
            WHERE run_id = $run AND id = $id AND $offset < length(note_utf8)
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$id", revisionId);
        cmd.Parameters.AddWithValue("$offset", offset);
        if (await cmd.ExecuteScalarAsync() is not long length) return null;

        // The authorized revision is immutable. Use incremental BLOB I/O to avoid materializing
        // the entire note for each chunk. The caller decodes UTF-8 only after joining the bytes.
        await using var blob = new SqliteBlob(conn, "external_completion_revisions", "note_utf8", revisionId, readOnly: true);
        blob.Position = offset;
        var bytes = new byte[(int)Math.Min(limit, length - offset)];
        await blob.ReadExactlyAsync(bytes);
        return bytes;
    }

    public Task<ExternalCompletionWriteResult> SetExternalCompletionAsync(long runId, ExternalCompletionIntent? intent) =>
        SetExternalCompletionAsync(runId, intent, connection: null);

    // An explicitly supplied connection is already open and owned by the caller.
    internal Task<ExternalCompletionWriteResult> SetExternalCompletionAsync(
        long runId, ExternalCompletionIntent? intent, SqliteConnection? connection)
    {
        if (intent is null || intent.Reported is not bool reported)
            return Task.FromResult(ExternalCompletionWriteResult.InvalidIntent);

        var note = string.IsNullOrEmpty(intent.Note) ? null : intent.Note;
        if (!reported && note is not null)
            return Task.FromResult(ExternalCompletionWriteResult.InvalidIntent);

        byte[]? noteUtf8;
        try
        {
            noteUtf8 = note is null ? null : ExternalCompletionNoteEncoding.GetBytes(note);
        }
        catch (EncoderFallbackException)
        {
            // Reject malformed UTF-16 rather than storing replacement characters.
            return Task.FromResult(ExternalCompletionWriteResult.InvalidIntent);
        }

        return connection is null ? WriteAsync(WriteRevisionAsync) : WriteRevisionAsync(connection);

        async Task<ExternalCompletionWriteResult> WriteRevisionAsync(SqliteConnection conn)
        {
            // Acquire the SQLite write lock before reading eligibility or the latest revision.
            // The instance semaphore alone cannot serialize writes from other connections.
            await using var tx = conn.BeginTransaction(deferred: false);
            await using (var eligible = Cmd(conn, """
                SELECT repo IS NOT NULL AND finished_at IS NOT NULL AND state IN ('Failed', 'Stopped')
                FROM runs WHERE id = $run
                """))
            {
                eligible.Transaction = tx;
                eligible.Parameters.AddWithValue("$run", runId);
                var result = await eligible.ExecuteScalarAsync();
                if (result is null) return ExternalCompletionWriteResult.RunNotFound;
                if ((long)result == 0) return ExternalCompletionWriteResult.Ineligible;
            }

            await using (var latest = Cmd(conn, """
                SELECT reported, note_utf8 FROM external_completion_revisions
                WHERE run_id = $run ORDER BY id DESC LIMIT 1
                """))
            {
                latest.Transaction = tx;
                latest.Parameters.AddWithValue("$run", runId);
                await using var reader = await latest.ExecuteReaderAsync();
                var exists = await reader.ReadAsync();
                var currentReported = exists && reader.GetBoolean(0);
                var currentNote = exists ? ReadExternalCompletionNote(reader, 1) : null;
                if (reported == currentReported && string.Equals(note, currentNote, StringComparison.Ordinal))
                    return ExternalCompletionWriteResult.Unchanged;
            }

            await using var insert = Cmd(conn, """
                INSERT INTO external_completion_revisions (run_id, reported, note_utf8, created_at)
                VALUES ($run, $reported, $note, $at)
                """);
            insert.Transaction = tx;
            insert.Parameters.AddWithValue("$run", runId);
            insert.Parameters.AddWithValue("$reported", reported);
            insert.Parameters.AddWithValue("$note", noteUtf8 is null ? DBNull.Value : noteUtf8);
            insert.Parameters.AddWithValue("$at", Now());
            await insert.ExecuteNonQueryAsync();
            await tx.CommitAsync();
            return ExternalCompletionWriteResult.Changed;
        }
    }

    // Read/write notes as length-delimited UTF-8 at the provider boundary, preserving embedded NULs.
    private static string? ReadExternalCompletionNote(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : ExternalCompletionNoteEncoding.GetString(reader.GetFieldValue<byte[]>(index));
}
