using System.Text.Json;
using System.Text.Json.Nodes;
using CFactory.Core;
using CFactory.Core.Tests;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class FirstRepairFindingValidationTests
{
    public static IEnumerable<object[]> SharedFindingCases()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root,
            "tests/fixtures/first-repair-finding-validation.json")));
        foreach (var row in document.RootElement.EnumerateArray())
            yield return [row.GetProperty("name").GetString()!, row.GetProperty("field").GetString()!,
                row.GetProperty("value").GetRawText(), row.GetProperty("available").GetBoolean()];
    }

    [Theory]
    [MemberData(nameof(SharedFindingCases))]
    public async Task Persisted_finding_validation_matches_the_shared_offline_expectations(
        string name, string field, string jsonValue, bool available)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "validation");
        await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
        long first = 0;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var outer = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt, 1);
            await factory.Store.FinishExecutionAsync(outer.Id, ExecutionState.Failed, 0, 0, "review rejected");
            var child = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", attempt, 1);
            await factory.Store.FinishExecutionAsync(child.Id, ExecutionState.Succeeded, 0, 0, null);
            if (attempt == 1) first = child.Id;
            var finding = new ReviewFinding(RuleSeverity.Must, null, "PRIVATE-PATH", 1, "PRIVATE-FINDING", null);
            var row = await factory.Store.AddReviewAsync(run.Id, new Review(attempt, child.Id, false, "PRIVATE-SUMMARY", [], [finding], Task: 1));
            var raw = new JsonArray(new JsonObject
            {
                ["severity"] = "must", ["problem"] = "PRIVATE-FINDING", ["line"] = 1,
                ["origin"] = "unresolved", ["recheck"] = new JsonObject
                {
                    ["priorBlockerId"] = $"R{first}-B1", ["trigger"] = "PRIVATE-TRIGGER", ["failure"] = "PRIVATE-FAILURE",
                },
            });
            if (attempt == 2) raw[0]![field] = JsonNode.Parse(jsonValue);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(factory.Directory, "factory.db"), Pooling = false }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE reviews SET created_at = $at, findings = $findings WHERE id = $id";
            command.Parameters.AddWithValue("$id", row);
            command.Parameters.AddWithValue("$at", $"2021-01-0{attempt}T00:00:00Z");
            command.Parameters.AddWithValue("$findings", attempt == 1 ? "[{\"severity\":\"must\",\"problem\":\"PRIVATE-FINDING\"}]" : raw.ToJsonString());
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var report = await ReliabilityReportTests.ReadAsync(factory, "?repo=validation");
        Assert.Equal(available ? 1 : 0, report.RepairProgress.FirstRepairEvaluableFindings);
        Assert.Equal(available ? 1 : 0, report.RepairProgress.FirstRepairUnresolvedFindings);
        Assert.Equal(available ? 0 : 1, report.RepairProgress.FirstRepairUnknownFindings);
        var observed = Assert.Single(report.FirstRepairCoverage.Cases);
        Assert.True(observed.Disposition == (available ? "unresolved" : "unavailable-repair-review"), name);
    }
}
