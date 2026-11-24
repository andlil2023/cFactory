namespace CFactory.Storage;

internal static class Schema
{
    public const string Create = """
        CREATE TABLE IF NOT EXISTS runs (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            source          TEXT NOT NULL,
            title           TEXT NOT NULL,
            snapshot_text   TEXT NOT NULL,
            snapshot_sha256 TEXT NOT NULL,
            state           TEXT NOT NULL,
            failure_reason  TEXT NULL,
            created_at      TEXT NOT NULL,
            started_at      TEXT NULL,
            finished_at     TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS executions (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id        INTEGER NOT NULL REFERENCES runs(id),
            stage         TEXT NOT NULL,
            role          TEXT NOT NULL,
            model         TEXT NOT NULL,
            state         TEXT NOT NULL,
            started_at    TEXT NOT NULL,
            finished_at   TEXT NULL,
            input_tokens  INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            error         TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_executions_run ON executions(run_id);

        CREATE TABLE IF NOT EXISTS output_events (
            execution_id INTEGER NOT NULL REFERENCES executions(id),
            seq          INTEGER NOT NULL,
            at           TEXT NOT NULL,
            kind         TEXT NOT NULL,
            text         TEXT NOT NULL,
            PRIMARY KEY (execution_id, seq)
        );
        """;
}
