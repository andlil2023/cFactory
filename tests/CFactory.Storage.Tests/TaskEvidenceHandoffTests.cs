using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class TaskEvidenceHandoffTests
{
    private sealed record Assignment(string Title, string Description, string[] Criteria, string[] Areas, TaskEvidence? Evidence);

    [Fact]
    public async Task Parsed_cases_survive_replacement_and_reopen_into_both_role_prompts()
    {
        var original = new[]
        {
            new Assignment("Dates", "Exclude candidates before the original date.", ["AC1"], ["src/shared.cs", "tests/dates.cs"], new("AC1", "candidate merged before original", "excluded")),
            new Assignment("Sibling", "Handle formatting in the shared file.", ["AC2"], ["src/shared.cs", "tests/format.cs"], new("AC2", "sibling condition", "sibling result")),
            new Assignment("Legacy", "When input is empty, test that it returns a default.", ["AC2"], ["src/legacy.cs"], null),
        };
        var replacement = new[]
        {
            new Assignment("Replacement", "Include candidates at the thirty-day boundary.", ["AC1"], ["src/shared.cs", "tests/boundary.cs"], new("AC1", "candidate merged exactly 30 days later", "included")),
            new Assignment("Replacement sibling", "Handle the new formatting rule.", ["AC2"], ["src/shared.cs", "tests/new-format.cs"], new("AC2", "replacement format condition", "replacement format result")),
        };
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            var investigation = InvestigationResult.Parse("""
                {"summary":"docs","criteria":[{"id":"AC1","text":"Document candidate dates","check":"review"},{"id":"AC2","text":"Other","check":"review"}],"gaps":[],"tasks":[
                {"title":"Dates","description":"Exclude candidates before the original date.","criteria":["AC1"],"areas":["src/shared.cs","tests/dates.cs"],"evidence":{"criterion":"AC1","condition":"candidate merged before original","expected":"excluded"}},
                {"title":"Sibling","description":"Handle formatting in the shared file.","criteria":["AC2"],"areas":["src/shared.cs","tests/format.cs"],"evidence":{"criterion":"AC2","condition":"sibling condition","expected":"sibling result"}},
                {"title":"Legacy","description":"When input is empty, test that it returns a default.","criteria":["AC2"],"areas":["src/legacy.cs"]}]}
                """, false, 5, "docs")!;
            var replan = ReplanResult.Parse("""
                {"solvable":true,"reason":"replace","met":[],"tasks":[
                {"title":"Replacement","description":"Include candidates at the thirty-day boundary.","criteria":["AC1"],"areas":["src/shared.cs","tests/boundary.cs"],"evidence":{"criterion":"AC1","condition":"candidate merged exactly 30 days later","expected":"included"}},
                {"title":"Replacement sibling","description":"Handle the new formatting rule.","criteria":["AC2"],"areas":["src/shared.cs","tests/new-format.cs"],"evidence":{"criterion":"AC2","condition":"replacement format condition","expected":"replacement format result"}}]}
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
                Check(run, tasks, original);
                await store.ReplaceTasksAsync(id, 2, [1, 2, 3], replan.Tasks);
            }
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = (await store.GetRunAsync(id))!;
                var tasks = await store.ListTasksAsync(id);
                Assert.Equal(3, tasks.Count(t => t.Plan == 1));
                Assert.Contains(tasks, t => t.Plan == 1 && t.Description == original[0].Description && t.Evidence == original[0].Evidence);
                Check(run, tasks, replacement, original);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static void Check(Run run, IReadOnlyList<PlanTask> rows, Assignment[] expected, Assignment[]? superseded = null)
    {
        var plan = TaskPlan.Current(rows);
        Assert.Equal(expected.Length, plan.Count);
        for (var current = 0; current < plan.Count; current++)
        {
            var scope = new TaskScope(plan[current], current + 1, plan.Count, plan, null);
            var context = new RunContext(run, ".") { Scope = scope };
            var implement = new ImplementStep([]).BuildPrompt(context, []);
            var review = ReviewPrompt.Build(run, [], [], [], "", [], scope: scope);
            foreach (var prompt in new[] { implement, review })
            {
                var entries = Block(prompt, "plan").EnumerateArray().ToArray();
                Assert.Equal(expected.Length, entries.Length);
                for (var i = 0; i < entries.Length; i++)
                {
                    AssertAssignment(entries[i], expected[i]);
                    Assert.Equal(plan[i].Number, entries[i].GetProperty("number").GetInt32());
                    Assert.Equal(i == current ? "current" : "pending", entries[i].GetProperty("state").GetString());
                    Assert.False(entries[i].TryGetProperty("evidence", out _));
                    if (i != current && expected[i].Evidence is { } sibling)
                        Assert.DoesNotContain(sibling.Condition, prompt);
                }
                var task = Block(prompt, "task");
                AssertAssignment(task, expected[current]);
                Assert.Equal(plan[current].Number, task.GetProperty("number").GetInt32());
                Assert.Equal(current + 1, task.GetProperty("position").GetInt32());
                Assert.Equal(plan.Count, task.GetProperty("of").GetInt32());
                var found = task.TryGetProperty("evidence", out var evidence);
                Assert.Equal(expected[current].Evidence is not null, found);
                if (expected[current].Evidence is { } proof)
                {
                    Assert.Equal(proof.Criterion, evidence.GetProperty("criterion").GetString());
                    Assert.Equal(proof.Condition, evidence.GetProperty("condition").GetString());
                    Assert.Equal(proof.Expected, evidence.GetProperty("expected").GetString());
                }
                else
                    Assert.DoesNotContain("planned evidence observation", prompt, StringComparison.OrdinalIgnoreCase);
                if (superseded is not null)
                    foreach (var old in superseded)
                    {
                        Assert.DoesNotContain(old.Description, prompt);
                        if (old.Evidence is { } oldProof) Assert.DoesNotContain(oldProof.Condition, prompt);
                    }
            }
        }
    }

    private static void AssertAssignment(JsonElement element, Assignment expected)
    {
        Assert.Equal(expected.Title, element.GetProperty("title").GetString());
        Assert.Equal(expected.Description, element.GetProperty("description").GetString());
        Assert.Equal(expected.Criteria, element.GetProperty("criteria").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.Equal(expected.Areas, element.GetProperty("areas").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    private static JsonElement Block(string prompt, string name)
    {
        var open = $"<{name}>";
        var start = prompt.IndexOf(open, StringComparison.Ordinal) + open.Length;
        var end = prompt.IndexOf($"</{name}>", start, StringComparison.Ordinal);
        return JsonDocument.Parse(prompt[start..end]).RootElement;
    }
}
