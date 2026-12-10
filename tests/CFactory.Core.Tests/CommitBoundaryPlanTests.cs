using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class CommitBoundaryPlanTests
{
    public sealed record Example(string Name, int Limit, string[] Required, string[] Known,
        JsonElement[] Tasks, string[] ExpectedTitles, string[][] ExpectedCriteria, string[] Evidence, TaskEvidence?[] ExpectedEvidence);

    public static IEnumerable<object[]> Cases => Load().Select(x => new object[] { x });

    [Theory]
    [MemberData(nameof(Cases))]
    public void Published_worked_plan_is_accepted_with_expected_coverage_and_ownership(Example example)
    {
        var mustCover = example.Required.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parsed = TaskPlan.Read(JsonDocument.Parse(JsonSerializer.Serialize(example.Tasks)).RootElement, example.Known, mustCover, example.Limit,
            id => example.Evidence.Contains(id, StringComparer.OrdinalIgnoreCase) ? id : null);

        Assert.NotNull(parsed);
        Assert.NotEmpty(parsed);
        Assert.Equal(example.ExpectedTitles, parsed.Select(t => t.Title));
        Assert.Equal(example.ExpectedCriteria.Select(x => x.AsEnumerable()), parsed.Select(t => t.Criteria.AsEnumerable()));
        Assert.Equal(example.Evidence.OrderBy(x => x), parsed.SelectMany(t => t.Criteria).Distinct().OrderBy(x => x));
        Assert.Equal(example.ExpectedEvidence, parsed.Select(t => t.Evidence));
    }

    private static IReadOnlyList<Example> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "planning", "commit-boundary-cases.json");
        using var document = JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(path)));
        return document.RootElement.GetProperty("examples").EnumerateArray().Select(e => new Example(
            e.GetProperty("name").GetString()!, e.GetProperty("limit").GetInt32(),
            e.GetProperty("required").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            e.GetProperty("known").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            e.GetProperty("tasks").EnumerateArray().Select(task => task.Clone()).ToArray(),
            e.GetProperty("expectedTitles").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            e.GetProperty("expectedCriteria").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetString()!).ToArray()).ToArray(),
            e.GetProperty("evidence").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            e.GetProperty("expectedEvidence").EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? null : new TaskEvidence(
                x.GetProperty("criterion").GetString()!, x.GetProperty("condition").GetString()!, x.GetProperty("expected").GetString()!)).ToArray())).ToArray();
    }
}
