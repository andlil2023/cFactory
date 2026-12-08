using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public class TaskEvidenceTests
{
    [Fact]
    public void Investigation_maps_evidence_with_its_task_criterion()
    {
        const string json = """
            {"criteria":[{"id":"P","text":"first","check":"review"},{"id":"Q","text":"second","check":"review"},
                         {"id":"P","text":"third","check":"review"}],"gaps":[],
             "tasks":[{"title":"A","description":"unchanged","criteria":["q"],
                        "evidence":{"criterion":" Q ","condition":"boundary","expected":"included"}},
                      {"title":"B","criteria":["AC1","AC3"]}]}
            """;
        var result = InvestigationResult.Parse(json, true, 8, "T")!;
        Assert.Equal(new TaskEvidence("AC2", "boundary", "included"), result.Tasks[0].Evidence);
        Assert.Equal("unchanged", result.Tasks[0].Description);
        Assert.Equal(new[] { "AC2" }, result.Tasks[0].Criteria);
        Assert.Null(result.Tasks[1].Evidence);
        var invalid = json.Replace("\"criterion\":\" Q \"", "\"criterion\":\"AC1\"");
        Assert.Null(InvestigationResult.Parse(invalid, true, 8, "T", out var rejection));
        Assert.Contains("not assigned", rejection);
    }

    [Fact]
    public void Required_fixture_execution_needs_an_owner_even_if_the_tests_already_exist()
    {
        const string json = """
            {"criteria":[{"id":"AC1","text":"Replacement tests pass","check":"test","verification":{
              "risk":"loss of coverage","existingEvidence":"tests/ReplacementTests.cs","gaps":"none","level":"integration","ownership":"none"}}],
             "gaps":[],"tasks":[{"title":"Prune","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"old rows removed",
               "expected":"replacement cases pass","fixtureFiles":["tests/ReplacementTests.cs"]}}]}
            """;
        Assert.Null(InvestigationResult.Parse(json, true, 8, "T", out var reason));
        Assert.Contains("task requesting fixture execution", reason);
        Assert.NotNull(InvestigationResult.Parse(json.Replace("\"ownership\":\"none\"", "\"ownership\":\"Prune\""), true, 8, "T"));
    }

    [Fact]
    public void Replan_parses_case_and_rejects_a_siblings_criterion()
    {
        const string valid = """
            {"solvable":true,"reason":"r","tasks":[
             {"title":"A","criteria":["AC1"],"evidence":{"criterion":" ac1 ","condition":"before","expected":"excluded"}},
             {"title":"B","criteria":["AC2"]}]}
            """;
        var ids = new[] { "AC1", "AC2" };
        var result = ReplanResult.Parse(valid, ids, new HashSet<string>(), 3)!;
        Assert.Equal(new TaskEvidence("AC1", "before", "excluded"), result.Tasks[0].Evidence);
        Assert.Null(result.Tasks[1].Evidence);
        var invalid = valid.Replace("\"criterion\":\" ac1 \"", "\"criterion\":\"AC2\"");
        Assert.Null(ReplanResult.Parse(invalid, ids, ids, new HashSet<string>(), 3, null, null, out var reason));
        Assert.Contains("not assigned", reason);
    }

    [Theory]
    [InlineData("{\"criterion\":\"AC1\",\"condition\":\"a\",\"expected\":\"b\",\"fixtureFiles\":[\"../OtherTests.cs\"]}")]
    [InlineData("{\"criterion\":\"AC1\",\"condition\":\"a\",\"expected\":\"b\",\"fixtureFiles\":\"SomeTests.cs\"}")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"criterion\":\"AC1\",\"condition\":\" \",\"expected\":\"x\"}")]
    [InlineData("{\"criterion\":\"AC1\",\"condition\":1,\"expected\":\"x\"}")]
    public void Supplied_malformed_case_is_invalid(string evidence)
    {
        using var json = JsonDocument.Parse("[{\"title\":\"T\",\"criteria\":[\"AC1\"],\"evidence\":" + evidence + "}]");
        Assert.Null(TaskPlan.Read(json.RootElement, ["AC1"], new HashSet<string> { "AC1" }, 3, id => id, out var reason));
        Assert.Contains("evidence", reason);
    }

    [Theory]
    [InlineData("criterion")]
    [InlineData("condition")]
    [InlineData("expected")]
    public void Both_planners_reject_unpaired_surrogate_in_evidence(string field)
    {
        var evidence = "{\"criterion\":\"AC1\",\"condition\":\"before\",\"expected\":\"excluded\"}"
            .Replace(field switch { "criterion" => "AC1", "condition" => "before", _ => "excluded" }, @"\uD800");
        var task = "{\"title\":\"A\",\"criteria\":[\"AC1\"],\"evidence\":" + evidence + "}";
        var investigation = "{\"criteria\":[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"review\"}],\"gaps\":[],\"tasks\":[" + task + "]}";
        Assert.Null(InvestigationResult.Parse(investigation, true, 8, "T", out var investigationReason));
        Assert.Contains("malformed evidence", investigationReason);
        var replan = "{\"solvable\":true,\"reason\":\"r\",\"tasks\":[" + task + "]}";
        Assert.Null(ReplanResult.Parse(replan, ["AC1"], ["AC1"], new HashSet<string>(), 3, null, null, out var replanReason));
        Assert.Contains("malformed evidence", replanReason);
    }

    [Fact]
    public void Legacy_description_is_preserved_without_inferred_evidence()
    {
        const string description = "When the candidate is earlier, exclude it.";
        using var json = JsonDocument.Parse("[{\"title\":\"A\",\"description\":\"" + description + "\",\"criteria\":[\"AC1\"]}]");
        var task = Assert.Single(TaskPlan.Read(json.RootElement, ["AC1"], new HashSet<string> { "AC1" }, 3)!);
        Assert.Equal(description, task.Description);
        Assert.Null(task.Evidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_planners_skip_undecodable_unknown_task_member(bool withEvidence)
    {
        const string description = "When earlier, exclude the candidate.";
        var evidence = withEvidence ? ",\"evidence\":{\"criterion\":\"AC1\",\"condition\":\"earlier\",\"expected\":\"excluded\"}" : "";
        var task = "{\"title\":\"A\",\"description\":\"" + description + "\",\"criteria\":[\"AC1\"]" + evidence + ",\"evidenc\\uD800\":1}";
        var investigation = "{\"criteria\":[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"review\"}],\"gaps\":[],\"tasks\":[" + task + "]}";
        var replan = "{\"solvable\":true,\"reason\":\"r\",\"tasks\":[" + task + "]}";
        var first = Assert.Single(InvestigationResult.Parse(investigation, true, 8, "T")!.Tasks);
        var second = Assert.Single(ReplanResult.Parse(replan, ["AC1"], new HashSet<string>(), 3)!.Tasks);
        foreach (var parsed in new[] { first, second })
        {
            Assert.Equal(description, parsed.Description);
            Assert.Equal(new[] { "AC1" }, parsed.Criteria);
            Assert.Equal(withEvidence ? new TaskEvidence("AC1", "earlier", "excluded") : null, parsed.Evidence);
        }
    }

    [Fact]
    public void Evidence_cannot_add_coverage_and_null_is_legacy()
    {
        using var json = JsonDocument.Parse("""[{"title":"A","criteria":["AC1"],"evidence":null}]""");
        var tasks = TaskPlan.Read(json.RootElement, ["AC1", "AC2"], new HashSet<string> { "AC1" }, 3)!;
        Assert.Null(tasks[0].Evidence);
        Assert.Equal(new[] { "AC1" }, tasks[0].Criteria);
        Assert.Null(TaskPlan.Read(json.RootElement, ["AC1", "AC2"], new HashSet<string> { "AC1", "AC2" }, 3));
        using var withCase = JsonDocument.Parse("""[{"title":"A","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"earlier","expected":"excluded"}}]""");
        Assert.Null(TaskPlan.Read(withCase.RootElement, ["AC1", "AC2"], new HashSet<string> { "AC1", "AC2" }, 3, id => id, out var reason));
        Assert.Contains("AC2", reason);
    }
}
