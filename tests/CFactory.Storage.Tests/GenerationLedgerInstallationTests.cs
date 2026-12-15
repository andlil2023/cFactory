using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class GenerationLedgerInstallationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfactory-ledger-install-" + Guid.NewGuid().ToString("N"));
    private string PathName => Path.Combine(_dir, "factory.db");
    private SqliteRunStore Store() => new(PathName, TimeProvider.System);

    private async Task<object> Sql(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={PathName}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task Populated_preledger_database_survives_repeated_installation_and_reopen()
    {
        string revision;
        await using (var setup = Store())
        {
            await setup.InitializeAsync();
            await Sql("""
                INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at)
                VALUES(17,'text','old run','body','hash','Running','2026-01-01');
                INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task)
                VALUES(23,17,'implement','implement','model','Running','2026-01-02',2,3);
                """);
            var snapshot = ArtifactPolicySnapshot.Capture(null);
            revision = snapshot.Revision;
            await setup.CaptureArtifactPolicyAsync(17, snapshot);
        }
        await Sql("DROP TABLE generation_reservations;");
        await using (var store = Store())
        {
            await store.InitializeAsync();
            await store.InitializeAsync();
        }
        await using (var reopened = Store())
        {
            await reopened.InitializeAsync();
            var capture = await reopened.GetArtifactPolicyAsync(17);
            Assert.NotNull(capture);
            Assert.Equal(revision, capture.Policy.Revision);
            Assert.False(capture.Policy.Settings.Enabled);
        }
        Assert.Equal("17|old run|body|hash|Running", await Sql("SELECT id||'|'||title||'|'||snapshot_text||'|'||snapshot_sha256||'|'||state FROM runs WHERE id=17"));
        Assert.Equal("23|17|implement|implement|model|Running|2026-01-02|2|3", await Sql("SELECT id||'|'||run_id||'|'||stage||'|'||role||'|'||model||'|'||state||'|'||started_at||'|'||attempt||'|'||task FROM executions WHERE id=23"));
        Assert.Equal(0L, await Sql("SELECT COUNT(*) FROM generation_reservations"));
        Assert.Equal(1L, await Sql("SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='ix_generation_reservations_owner'"));
    }

    [Fact]
    public async Task Later_installation_failure_rolls_back_ledger_and_retry_installs_it()
    {
        await using (var setup = Store()) await setup.InitializeAsync();
        await Sql("""
            DROP TABLE generation_reservations;
            CREATE TRIGGER reject_artifact_install BEFORE INSERT ON artifact_policy_installation
            BEGIN SELECT RAISE(ABORT, 'installation failed'); END;
            """);
        await using (var store = Store())
            await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());
        Assert.Equal(0L, await Sql("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('generation_reservations','ix_generation_reservations_owner')"));
        await Sql("DROP TRIGGER reject_artifact_install;");
        await using (var retry = Store()) await retry.InitializeAsync();
        Assert.Equal(0L, await Sql("SELECT COUNT(*) FROM generation_reservations"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
