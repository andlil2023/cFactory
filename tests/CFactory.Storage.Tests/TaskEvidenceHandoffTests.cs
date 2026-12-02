using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class TaskEvidenceHandoffTests
{
    [Fact]
    public async Task Parsed_cases_survive_replacement_and_reopen_into_both_role_prompts()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var investigation = InvestigationResult.Parse("""
                {"summary":"docs","criteria":[{"id":"AC1","text":"Document candidate dates","check":"review"},{"id":"AC2","text":"Other","check":"review"}],"gaps":[],"tasks":[
                {"title":"Dates","description":"Compare PullRequestSync.cs","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"candidate merged before original","expected":"excluded"}},
                {"title":"Sibling","description":"Other","criteria":["AC2"],"evidence":{"criterion":"AC2","condition":"sibling condition","expected":"sibling result"}},
                {"title":"Legacy","description":"No example","criteria":["AC2"]}]}
                """, false, 5, "docs")!;
            var replan = ReplanResult.Parse("""
                {"solvable":true,"reason":"replace","met":[],"tasks":[{"title":"Replacement","description":"Compare PullRequestSync.cs","criteria":["AC1","AC2"],"evidence":{"criterion":"AC1","condition":"otherwise qualifying candidate merged exactly 30 days later","expected":"included"}}]}
                """, ["AC1", "AC2"], new HashSet<string>(), 5)!;
            long id;
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = await store.AddRunAsync("text", "docs", PbiSnapshot.Create("Document sync"));
                id = run.Id;
                await store.AddTasksAsync(id, 1, investigation.Tasks);
            }
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = (await store.GetRunAsync(id))!;
                var tasks = await store.ListTasksAsync(id);
                Check(run, tasks, tasks[0], new TaskEvidence("AC1", "candidate merged before original", "excluded"));
                Check(run, tasks, tasks[2], null);
                await store.ReplaceTasksAsync(id, 2, [1, 2, 3], replan.Tasks);
            }
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = (await store.GetRunAsync(id))!;
                var tasks = await store.ListTasksAsync(id);
                var replacement = tasks.Single(t => t.Plan == 2);
                Check(run, tasks, replacement, new TaskEvidence("AC1", "otherwise qualifying candidate merged exactly 30 days later", "included"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static void Check(Run run, IReadOnlyList<PlanTask> tasks, PlanTask task, TaskEvidence? expected)
    {
        var scope = new TaskScope(task, 1, tasks.Count, tasks, null);
        var context = new RunContext(run, ".") { Scope = scope };
        var implement = new ImplementStep([]).BuildPrompt(context, []);
        var review = ReviewPrompt.Build(run, [], [], [], "", [], scope: scope);
        foreach (var prompt in new[] { implement, review })
        {
            var start = prompt.IndexOf("<task>", StringComparison.Ordinal) + "<task>".Length;
            var end = prompt.IndexOf("</task>", start, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(prompt[start..end]);
            var found = json.RootElement.TryGetProperty("evidence", out var evidence);
            Assert.Equal(expected is not null, found);
            if (expected is not null)
            {
                Assert.Equal(expected.Criterion, evidence.GetProperty("criterion").GetString());
                Assert.Equal(expected.Condition, evidence.GetProperty("condition").GetString());
                Assert.Equal(expected.Expected, evidence.GetProperty("expected").GetString());
            }
            Assert.DoesNotContain("sibling condition", prompt);
        }
    }
}
