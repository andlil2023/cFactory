using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class ArtifactPolicyInstallationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfactory-artifact-install-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "factory.db");

    private SqliteRunStore Store() => new(DbPath, TimeProvider.System);
    private async Task Execute(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> Scalar(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private const string AddRun = "INSERT INTO runs (source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES ('text','old','body','hash','Succeeded','2026-01-01');";
    private const string RemoveInstallation = "DROP TABLE artifact_policies; DROP TABLE artifact_policy_installation;";
    private const string Boundary = "SELECT last_legacy_run_id FROM artifact_policy_installation WHERE singleton=1";
    private const string Count = "SELECT COUNT(*) FROM artifact_policies";

    [Fact]
    public async Task Fresh_installation_is_empty_and_boundary_stays_zero_after_reopen()
    {
        await using (var store = Store()) await store.InitializeAsync();
        Assert.Equal(0, await Scalar(Boundary));
        Assert.Equal(0, await Scalar(Count));
        await Execute(AddRun);
        await using (var reopened = Store()) await reopened.InitializeAsync();
        Assert.Equal(0, await Scalar(Boundary));
        Assert.Equal(0, await Scalar(Count));
    }

    [Fact]
    public async Task Legacy_boundary_is_fixed_across_competing_initializers_and_reopen()
    {
        await using (var setup = Store()) await setup.InitializeAsync();
        await Execute(RemoveInstallation + AddRun + AddRun);
        await using (var first = Store())
        await using (var second = Store())
            await Task.WhenAll(Task.Run(() => first.InitializeAsync()), Task.Run(() => second.InitializeAsync()));
        Assert.Equal(2, await Scalar(Boundary));
        Assert.Equal(0, await Scalar(Count));
        await Execute(AddRun);
        await using (var reopened = Store()) await reopened.InitializeAsync();
        Assert.Equal(2, await Scalar(Boundary));
        Assert.Equal(0, await Scalar(Count));
        Assert.Equal(3, await Scalar("SELECT COUNT(*) FROM runs"));
    }

    [Fact]
    public async Task Boundary_failure_rolls_back_artifact_table_creation()
    {
        await using (var setup = Store()) await setup.InitializeAsync();
        await Execute(RemoveInstallation + """
            CREATE TABLE artifact_policy_installation (singleton INTEGER PRIMARY KEY, last_legacy_run_id INTEGER NOT NULL);
            CREATE TRIGGER reject_artifact_boundary BEFORE INSERT ON artifact_policy_installation
            BEGIN SELECT RAISE(ABORT, 'installation failed'); END;
            """);
        await using (var store = Store())
            await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='artifact_policies'"));
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM artifact_policy_installation"));
        await Execute("DROP TRIGGER reject_artifact_boundary;");
        await using (var retry = Store()) await retry.InitializeAsync();
        Assert.Equal(0, await Scalar(Boundary));
        Assert.Equal(0, await Scalar(Count));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }
}
