using CFactory.Core;

namespace CFactory.Core.Tests;

public class InvestigationResultTests
{
    private const string Full = """
        {
          "summary": "One paragraph on what the PBI asks for and where it lands.",
          "criteria": [
            {
              "id": "AC1",
              "text": "Orders older than 90 days are not returned by ListOrders.",
              "source": "Old orders should not show up.",
              "check": "test",
              "how": "Unit test on OrderQuery with orders on both sides of the limit."
            }
          ],
          "gaps": [
            {
              "severity": "note",
              "criterion": "AC1",
              "problem": "The PBI does not say how old 'old' is.",
              "assumption": "90 days, the retention period already used in OrderArchive."
            }
          ],
          "areas": [
            { "path": "src/Orders/OrderQuery.cs", "why": "Holds the ListOrders filter." }
          ]
        }
        """;

    private static InvestigationResult Parse(string text, bool hasVerifyCommands = true) =>
        InvestigationResult.Parse(text, hasVerifyCommands, maxTasks: 8, runTitle: "T") ?? throw new Xunit.Sdk.XunitException($"No result from: {text}");

    private static string Doc(string criteria, string gaps = "[]") =>
        $"{{\"criteria\":{criteria},\"gaps\":{gaps}}}";

    private static string Crit(string idMember, string check = "review") =>
        $"{{{idMember}\"text\":\"t\",\"check\":\"{check}\"}}";

    [Fact]
    public void The_example_of_the_spec_parses()
    {
        var result = Parse(Full);

        Assert.Equal("One paragraph on what the PBI asks for and where it lands.", result.Summary);
        var criterion = Assert.Single(result.Criteria);
        Assert.Equal("AC1", criterion.Id);
        Assert.Equal(CriterionCheck.Test, criterion.Check);
        Assert.Equal("Old orders should not show up.", criterion.Source);
        var gap = Assert.Single(result.Gaps);
        Assert.Equal(GapSeverity.Note, gap.Severity);
        Assert.Equal("AC1", gap.Criterion);
        Assert.Equal("90 days, the retention period already used in OrderArchive.", gap.Assumption);
        Assert.Equal(new ExpectedArea("src/Orders/OrderQuery.cs", "Holds the ListOrders filter."), Assert.Single(result.Areas));
        Assert.False(result.NeedsClarification);
    }

    [Fact]
    public void A_lead_in_that_quotes_a_json_object_and_a_code_fence_are_tolerated()
    {
        var result = Parse("The PBI said {\"criteria\":[]} somewhere.\n```json\n" + Full + "\n```");

        Assert.Equal(Parse(Full).Criteria, result.Criteria);
        Assert.Equal(Parse(Full).Gaps, result.Gaps);
        Assert.Equal(Parse(Full).Summary, result.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json here")]
    [InlineData("{\"criteria\":[]}\nThanks")]
    [InlineData("{\"gaps\":[]}")]
    [InlineData("{\"criteria\":{},\"gaps\":[]}")]
    [InlineData("{\"criteria\":[],\"gaps\":{}}")]
    [InlineData("{\"criteria\":[],\"summary\":\"s\"}")]
    [InlineData("{\"criteria\":[{\"id\":\"AC1\",\"check\":\"review\"}],\"gaps\":[]}")]
    [InlineData("{\"criteria\":[{\"id\":\"AC1\",\"text\":\"  \",\"check\":\"review\"}],\"gaps\":[]}")]
    [InlineData("{\"criteria\":[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"automatic\"}],\"gaps\":[]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"blocking\"}]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"must\",\"problem\":\"p\",\"assumption\":\"a\"}]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"note\",\"problem\":\"p\"}]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"note\",\"problem\":\"p\",\"assumption\":\"  \"}]}")]
    public void Unreadable_forms_give_null(string text)
    {
        Assert.Null(InvestigationResult.Parse(text, true, maxTasks: 8, runTitle: "T"));
    }

    [Fact]
    public void Missing_optional_members_are_tolerated()
    {
        var result = Parse(
            "{\"criteria\":[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"TEST\",\"extra\":1}]," +
            "\"gaps\":[{\"severity\":\"Blocking\",\"problem\":\"p\",\"other\":true}],\"unknown\":{}}");

        Assert.Equal("", result.Summary);
        var criterion = Assert.Single(result.Criteria);
        Assert.Null(criterion.Source);
        Assert.Null(criterion.How);
        Assert.Equal(CriterionCheck.Test, criterion.Check);
        Assert.Empty(result.Areas);
        Assert.Equal(GapSeverity.Blocking, Assert.Single(result.Gaps).Severity);

        var area = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]").Replace("]}", "],\"areas\":[{\"path\":\"a.cs\"}]}"));
        Assert.Equal(new ExpectedArea("a.cs", null), Assert.Single(area.Areas));
    }

    [Fact]
    public void A_criterion_without_source_is_a_derived_criterion()
    {
        var nullSource = Parse(Doc("[{\"id\":\"AC1\",\"text\":\"t\",\"source\":null,\"check\":\"review\"}]"));
        var noSource = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]"));

        Assert.Null(Assert.Single(nullSource.Criteria).Source);
        Assert.Null(Assert.Single(noSource.Criteria).Source);
    }

    [Fact]
    public void A_blocking_gap_needs_no_assumption()
    {
        var result = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]", "[{\"severity\":\"blocking\",\"problem\":\"p\"}]"));

        Assert.True(result.NeedsClarification);
        Assert.Equal(1, result.BlockingCount);
    }

    [Fact]
    public void An_empty_criteria_list_gets_a_blocking_gap_from_the_factory()
    {
        var result = Parse(Doc("[]"));

        var gap = Assert.Single(result.Gaps);
        Assert.Equal(GapSeverity.Blocking, gap.Severity);
        Assert.Null(gap.Criterion);
        Assert.Equal("No acceptance criteria could be found or derived.", gap.Problem);
        Assert.True(result.NeedsClarification);
    }

    [Fact]
    public void A_test_criterion_without_verify_commands_requires_clarification()
    {
        var result = Parse(Full, hasVerifyCommands: false);

        Assert.Equal(CriterionCheck.Test, Assert.Single(result.Criteria).Check);
        Assert.Equal(2, result.Gaps.Count);
        var extra = result.Gaps[1];
        Assert.Equal(GapSeverity.Blocking, extra.Severity);
        Assert.Equal("AC1", extra.Criterion);
        Assert.Contains("no verify commands", extra.Problem);
        Assert.Contains("has not passed", extra.Problem);
        Assert.Null(extra.Assumption);
        Assert.True(result.NeedsClarification);
    }

    [Fact]
    public void Unique_ids_are_kept_as_written()
    {
        var result = Parse(Doc("[" + Crit("\"id\":\"A\",") + "," + Crit("\"id\":\"B\",") + "]",
            "[{\"severity\":\"note\",\"criterion\":\"a\",\"problem\":\"p\",\"assumption\":\"x\"}]"));

        Assert.Equal(["A", "B"], result.Criteria.Select(c => c.Id));
        Assert.Equal("a", Assert.Single(result.Gaps).Criterion);
    }

    [Fact]
    public void Repeated_or_missing_ids_are_renumbered_and_matching_gap_references_follow()
    {
        var first = Parse(Doc("[" + Crit("\"id\":\"X\",") + "," + Crit("\"id\":\"X\",") + "," + Crit("") + "]"));
        Assert.Equal(["AC1", "AC2", "AC3"], first.Criteria.Select(c => c.Id));

        string Note(string criterion) =>
            $"{{\"severity\":\"note\",\"criterion\":\"{criterion}\",\"problem\":\"p\",\"assumption\":\"x\"}}";
        var second = Parse(Doc(
            "[" + Crit("\"id\":\"P\",") + "," + Crit("\"id\":\"Q\",") + "," + Crit("\"id\":\"P\",") + "]",
            "[" + Note("Q") + "," + Note("P") + "," + Note("Z") + "]"));

        Assert.Equal(["AC1", "AC2", "AC3"], second.Criteria.Select(c => c.Id));
        Assert.Equal(["AC2", "P", "Z"], second.Gaps.Select(g => g.Criterion));
    }

    [Fact]
    public void An_over_limit_partition_uses_final_ids_once_in_order_and_warns_operator()
    {
        var ids = new[] { "Z", "B", "Y", "D", "X", "F", "W" };
        var criteria = "[" + string.Join(",", ids.Select(id => Crit($"\"id\":\"{id}\","))) + "]";
        var result = InvestigationResult.Parse(Doc(criteria), true, 8, "T", 3) ?? throw new Xunit.Sdk.XunitException("unreadable");
        var gap = Assert.Single(result.Gaps);
        Assert.Contains("7 acceptance criteria", gap.Problem);
        Assert.Contains("limit of 3", gap.Problem);
        Assert.Contains("Count-based starting point", gap.Problem);
        Assert.Contains("review this partition for cohesion and dependencies", gap.Problem);
        Assert.Contains("not a validated plan", gap.Problem);
        Assert.Contains("Part 1: [\"Z\",\"B\",\"Y\"]", gap.Problem);
        Assert.Contains("Part 2: [\"D\",\"X\",\"F\"]", gap.Problem);
        Assert.Contains("Part 3: [\"W\"]", gap.Problem);
        Assert.Equal("Part 1: [\"Z\",\"B\",\"Y\"]; Part 2: [\"D\",\"X\",\"F\"]; Part 3: [\"W\"]",
            gap.Problem[(gap.Problem.IndexOf("Count-based starting point: ", StringComparison.Ordinal) + "Count-based starting point: ".Length)..gap.Problem.IndexOf(". The operator", StringComparison.Ordinal)]);

        var renumbered = InvestigationResult.Parse(Doc("[" + Crit("\"id\":\"X\",") + "," +
            Crit("\"id\":\"X\",") + "," + string.Join(",", ids.Take(5).Select(id => Crit($"\"id\":\"{id}\","))) + "]"), true, 8, "T", 3)!;
        Assert.Equal(7, renumbered.Criteria.Count);
        Assert.Equal(Enumerable.Range(1, 7).Select(i => $"AC{i}"), renumbered.Criteria.Select(c => c.Id));
        var renumberedCountGap = Assert.Single(renumbered.Gaps);
        Assert.Equal(GapSeverity.Blocking, renumberedCountGap.Severity);
        Assert.Contains("7 acceptance criteria", renumberedCountGap.Problem);
        Assert.Contains("limit of 3", renumberedCountGap.Problem);
        Assert.Contains("Count-based starting point", renumberedCountGap.Problem);
        Assert.Contains("review this partition for cohesion and dependencies", renumberedCountGap.Problem);
        Assert.Contains("not a validated plan", renumberedCountGap.Problem);
        Assert.Equal("Part 1: [\"AC1\",\"AC2\",\"AC3\"]; Part 2: [\"AC4\",\"AC5\",\"AC6\"]; Part 3: [\"AC7\"]",
            renumberedCountGap.Problem[(renumberedCountGap.Problem.IndexOf("Count-based starting point: ", StringComparison.Ordinal) + "Count-based starting point: ".Length)..renumberedCountGap.Problem.IndexOf(". The operator", StringComparison.Ordinal)]);
    }

    [Fact]
    public void Over_limit_partition_escapes_delimiters_inside_an_id()
    {
        var ids = new[] { "A; Part 2: B\\\"\\\\", "C" };
        var criteria = System.Text.Json.JsonSerializer.Serialize(ids.Select(id => new { id, text = "t", check = "review" }));
        var result = InvestigationResult.Parse(Doc(criteria), true, 8, "T", 1)!;

        Assert.Equal(ids, result.Criteria.Select(c => c.Id));
        var gap = Assert.Single(result.Gaps);
        Assert.Equal(GapSeverity.Blocking, gap.Severity);
        Assert.Contains("2 acceptance criteria", gap.Problem);
        Assert.Contains("limit of 1", gap.Problem);
        var partition = gap.Problem[(gap.Problem.IndexOf("Count-based starting point: ", StringComparison.Ordinal) +
            "Count-based starting point: ".Length)..gap.Problem.IndexOf(". The operator", StringComparison.Ordinal)];
        Assert.Equal($"Part 1: [{System.Text.Json.JsonSerializer.Serialize(ids[0])}]; Part 2: [\"C\"]", partition);
    }

    [Fact]
    public void The_specification_carries_the_outcome()
    {
        var clear = Parse(Full).ToSpecification(7);
        Assert.Equal(7, clear.ExecutionId);
        Assert.Equal(SpecificationOutcome.Clear, clear.Outcome);

        var blocked = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]", "[{\"severity\":\"blocking\",\"problem\":\"p\"}]"))
            .ToSpecification(7);
        Assert.Equal(SpecificationOutcome.NeedsClarification, blocked.Outcome);
    }

    [Fact]
    public void Synthetic_transport_and_legacy_plan_preserves_owned_proof()
    {
        const string reply = """
            {"criteria":[
              {"id":"AC1","text":"Deliver execution-keyed feedback","check":"test"},
              {"id":"AC2","text":"Handle ambiguous legacy reconstruction","check":"test"}],
             "gaps":[],"tasks":[
              {"title":"Transport","description":"Test persisted feedback lookup reaching dispatch for the right execution, not just a helper.","criteria":["AC1"],
               "evidence":{"criterion":"AC1","condition":"Feedback exists for two executions","expected":"Dispatch receives the selected execution checklist"}},
              {"title":"Legacy reconstruction","description":"Test ambiguous legacy records independently.","criteria":["AC2"],
               "evidence":{"criterion":"AC2","condition":"Legacy records are ambiguous","expected":"The ambiguity is handled without inventing a match"}}]}
            """;
        var result = Parse(reply);
        Assert.Equal(new[] { "Transport", "Legacy reconstruction" }, result.Tasks.Select(t => t.Title));
        Assert.Equal(new[] { "AC1" }, result.Tasks[0].Criteria);
        Assert.Equal(new[] { "AC2" }, result.Tasks[1].Criteria);
        Assert.Contains("persisted feedback lookup reaching dispatch", result.Tasks[0].Description);
        Assert.Contains("ambiguous legacy", result.Tasks[1].Description);
        Assert.Equal(new TaskEvidence("AC1", "Feedback exists for two executions", "Dispatch receives the selected execution checklist"), result.Tasks[0].Evidence);
        Assert.Equal(new TaskEvidence("AC2", "Legacy records are ambiguous", "The ambiguity is handled without inventing a match"), result.Tasks[1].Evidence);
        Assert.All(result.Tasks, task => Assert.Null(task.BlockedOn));
    }

    [Fact]
    public void Synthetic_coherent_change_stays_one_explicit_task_without_evidence()
    {
        const string reply = """
            {"criteria":[{"id":"AC1","text":"Display the setting","check":"test"}],"gaps":[],
             "tasks":[{"title":"Display setting","description":"Wire the setting to the view and test it.","criteria":["AC1"]}]}
            """;
        var task = Assert.Single(Parse(reply).Tasks);
        Assert.Equal("Display setting", task.Title);
        Assert.Equal("Wire the setting to the view and test it.", task.Description);
        Assert.Equal(new[] { "AC1" }, task.Criteria);
        Assert.Null(task.Evidence);
    }

    [Fact]
    public void Code_task_and_future_manual_observation_are_retained_separately()
    {
        const string reply = """
            {"criteria":[
              {"id":"AC1","text":"Record request latency","check":"test","how":"Test recording latency in the request handler."},
              {"id":"AC2","text":"Measure latency after deployment","check":"manual","how":"After deployment, inspect the latency distribution."}],
             "gaps":[],"tasks":[{"title":"Record latency","description":"Wire latency recording and test the handler.","criteria":["AC1"]}]}
            """;
        var result = Parse(reply);
        Assert.False(result.NeedsClarification);
        Assert.Equal(2, result.Criteria.Count);
        Assert.Equal("AC1", result.Criteria[0].Id);
        Assert.Equal("Record request latency", result.Criteria[0].Text);
        Assert.Equal(CriterionCheck.Test, result.Criteria[0].Check);
        Assert.Equal("Test recording latency in the request handler.", result.Criteria[0].How);
        Assert.Equal("AC2", result.Criteria[1].Id);
        Assert.Equal("Measure latency after deployment", result.Criteria[1].Text);
        Assert.Equal(CriterionCheck.Manual, result.Criteria[1].Check);
        Assert.Equal("After deployment, inspect the latency distribution.", result.Criteria[1].How);
        var task = Assert.Single(result.Tasks);
        Assert.Equal("Record latency", task.Title);
        Assert.Equal("Wire latency recording and test the handler.", task.Description);
        Assert.Equal(new[] { "AC1" }, task.Criteria);
    }

    [Fact]
    public void Synthetic_plan_preserves_declared_external_dependency_and_evidence()
    {
        const string reply = """
            {"criteria":[{"id":"AC1","text":"Use published API","check":"review"}],"gaps":[],
             "tasks":[{"title":"Use API","criteria":["ac1"],"blockedOn":"serverapi","blockedReason":"Await publication",
               "evidence":{"criterion":"ac1","condition":"API is published","expected":"The caller uses it"}}]}
            """;
        var result = InvestigationResult.Parse(reply, true, 8, "T", ["serverAPI"], out var rejection);
        Assert.Null(rejection);
        var task = Assert.Single(Assert.IsType<InvestigationResult>(result).Tasks);
        Assert.Equal(new[] { "AC1" }, task.Criteria);
        Assert.Equal("serverAPI", task.BlockedOn);
        Assert.Equal("Await publication", task.BlockedReason);
        Assert.Equal(new TaskEvidence("AC1", "API is published", "The caller uses it"), task.Evidence);
    }

    private const string TwoCriteria = "[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"review\"},{\"id\":\"AC2\",\"text\":\"u\",\"check\":\"review\"}]";

    private const string BlockingGap = "[{\"severity\":\"blocking\",\"problem\":\"p\"}]";

    private static string WithTasks(string tasks, string criteria = TwoCriteria, string gaps = "[]") =>
        $"{{\"criteria\":{criteria},\"gaps\":{gaps},\"tasks\":{tasks}}}";

    private static string TaskItem(string title, params string[] criteria) =>
        $"{{\"title\":\"{title}\",\"criteria\":[{string.Join(",", criteria.Select(c => $"\"{c}\""))}]}}";

    private static InvestigationResult ParseWith(string text, int maxTasks, bool hasVerifyCommands = true) =>
        InvestigationResult.Parse(text, hasVerifyCommands, maxTasks, runTitle: "T")
        ?? throw new Xunit.Sdk.XunitException($"No result from: {text}");

    private static void AssertTheOneTask(InvestigationResult result)
    {
        var task = Assert.Single(result.Tasks);
        Assert.Equal("T", task.Title);
        Assert.Equal("", task.Description);
        Assert.Equal(result.Criteria.Select(c => c.Id), task.Criteria);
        Assert.Empty(task.Areas);
    }

    [Fact]
    public void No_tasks_field_gives_the_one_task()
    {
        var result = Parse(Doc(TwoCriteria));

        AssertTheOneTask(result);
        Assert.Equal(["AC1", "AC2"], Assert.Single(result.Tasks).Criteria);
    }

    [Fact]
    public void An_empty_tasks_array_gives_the_one_task()
    {
        var result = Parse(WithTasks("[]"));

        AssertTheOneTask(result);
        Assert.Equal(["AC1", "AC2"], Assert.Single(result.Tasks).Criteria);
    }

    [Fact]
    public void Valid_tasks_are_kept_in_order()
    {
        var result = Parse(WithTasks("[" + TaskItem("Second first", "AC2") + "," + TaskItem("Then the first", "AC1") + "," + TaskItem("Tidy") + "]"));

        Assert.Equal(["Second first", "Then the first", "Tidy"], result.Tasks.Select(t => t.Title));
        Assert.Equal(["AC2"], result.Tasks[0].Criteria);
        Assert.Equal(["AC1"], result.Tasks[1].Criteria);
        Assert.Empty(result.Tasks[2].Criteria);
        Assert.Empty(result.Gaps);
    }

    public static TheoryData<string, int> InvalidTasks => new()
    {
        // An item without a title.
        { "[{\"criteria\":[\"AC1\",\"AC2\"]}]", 8 },
        // An unknown criterion id.
        { "[" + TaskItem("One", "AC1", "AC2", "AC9") + "]", 8 },
        // More tasks than maxTasks.
        { "[" + TaskItem("One", "AC1") + "," + TaskItem("Two", "AC2") + "]", 1 },
        // A criterion that no task covers.
        { "[" + TaskItem("One", "AC1") + "]", 8 },
    };

    [Theory]
    [MemberData(nameof(InvalidTasks))]
    public void Invalid_tasks_make_a_clear_result_unreadable(string tasks, int maxTasks)
    {
        Assert.Null(InvestigationResult.Parse(WithTasks(tasks), true, maxTasks, "T"));
    }

    [Theory]
    [MemberData(nameof(InvalidTasks))]
    public void Invalid_tasks_fall_back_to_the_one_task_when_the_result_needs_clarification(string tasks, int maxTasks)
    {
        var result = ParseWith(WithTasks(tasks, gaps: BlockingGap), maxTasks);

        Assert.True(result.NeedsClarification);
        AssertTheOneTask(result);
        Assert.Equal(["AC1", "AC2"], Assert.Single(result.Tasks).Criteria);
    }

    [Theory]
    [MemberData(nameof(InvalidTasks))]
    public void An_over_limit_result_clarifies_even_with_an_invalid_task_plan(string tasks, int maxTasks)
    {
        var result = InvestigationResult.Parse(WithTasks(tasks), true, maxTasks, "T", maxAcceptanceCriteria: 1)
            ?? throw new Xunit.Sdk.XunitException("An over-limit result must not be unreadable because of its task plan.");

        Assert.True(result.NeedsClarification);
        Assert.Contains("exceeding the effective limit of 1", Assert.Single(result.Gaps).Problem);
        Assert.Equal(["AC1", "AC2"], result.Criteria.Select(c => c.Id));
        AssertTheOneTask(result);
    }

    [Fact]
    public void Task_ids_follow_the_renumbering_of_the_criteria()
    {
        var criteria = "[" + Crit("\"id\":\"P\",") + "," + Crit("\"id\":\"Q\",") + "," + Crit("\"id\":\"P\",") + "]";

        var result = Parse(WithTasks("[" + TaskItem("One", "q") + "," + TaskItem("Two", "AC1", "AC3") + "]", criteria));

        Assert.Equal(["AC1", "AC2", "AC3"], result.Criteria.Select(c => c.Id));
        Assert.Equal(["AC2"], result.Tasks[0].Criteria);
        Assert.Equal(["AC1", "AC3"], result.Tasks[1].Criteria);

        // P names two criteria: the plan cannot say which one it means.
        Assert.Null(InvestigationResult.Parse(WithTasks("[" + TaskItem("One", "P", "Q") + "," + TaskItem("Two", "AC1", "AC3") + "]", criteria),
            true, 8, "T"));
    }

    [Fact]
    public void A_plan_at_the_limit_gets_the_factory_note()
    {
        var result = ParseWith(WithTasks("[" + TaskItem("One", "AC1") + "," + TaskItem("Two", "AC2") + "]"), maxTasks: 2);

        Assert.Equal(2, result.Tasks.Count);
        var note = Assert.Single(result.Gaps);
        Assert.Equal(GapSeverity.Note, note.Severity);
        Assert.Null(note.Criterion);
        Assert.Equal("Large PBI: the plan uses all 2 tasks allowed by maxTasks.", note.Problem);
        Assert.StartsWith(InvestigationResult.LargePbiProblemStart, note.Problem);
        Assert.Equal("The tasks may be larger than one commit.", note.Assumption);
        Assert.False(result.NeedsClarification);
    }

    [Fact]
    public void One_task_at_a_limit_of_one_gets_no_note()
    {
        var result = ParseWith(WithTasks("[" + TaskItem("One", "AC1", "AC2") + "]"), maxTasks: 1);

        Assert.Single(result.Tasks);
        Assert.Empty(result.Gaps);
    }

    private static string Mixed(string secondCheck) =>
        "[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"test\"},{\"id\":\"AC2\",\"text\":\"u\",\"check\":\"" + secondCheck + "\"}]";

    [Fact]
    public void An_uncovered_manual_criterion_is_accepted()
    {
        var text = WithTasks("[" + TaskItem("One", "AC1") + "]", Mixed("manual"));

        var result = InvestigationResult.Parse(text, true, 8, "T", out var rejection);

        Assert.NotNull(result);
        Assert.Null(rejection);
        Assert.Equal("One", Assert.Single(result.Tasks).Title);
        Assert.Equal(["AC1"], result.Tasks[0].Criteria);
    }

    [Fact]
    public void A_manual_criterion_named_by_a_task_is_kept()
    {
        var result = ParseWith(WithTasks("[" + TaskItem("One", "AC1", "AC2") + "]", Mixed("manual")), maxTasks: 8);

        Assert.Equal(["AC1", "AC2"], Assert.Single(result.Tasks).Criteria);
    }

    [Theory]
    [InlineData("test", true)]
    [InlineData("review", true)]
    public void An_uncovered_test_or_review_criterion_is_rejected_with_a_reason(string check, bool hasVerifyCommands)
    {
        var text = WithTasks("[" + TaskItem("One", "AC1") + "]", Mixed(check));

        var result = InvestigationResult.Parse(text, hasVerifyCommands, 8, "T", out var rejection);

        Assert.Null(result);
        Assert.Equal("criterion AC2 is not covered by any task", rejection);
    }

    [Theory]
    [InlineData("[{\"criteria\":[\"AC1\",\"AC2\"]}]", 8, "task 1 has no title")]
    [InlineData("[{\"title\":\"One\",\"criteria\":[\"AC1\",\"AC2\",\"AC9\"]}]", 8, "task 1 names unknown criterion AC9")]
    [InlineData("[{\"title\":\"One\",\"criteria\":[\"AC1\"]},{\"title\":\"Two\",\"criteria\":[\"AC2\"]}]", 1,
        "plan has 2 tasks, more than maxTasks 1")]
    [InlineData("[{\"title\":\"One\",\"criteria\":[\"AC1\"]}]", 8, "criterion AC2 is not covered by any task")]
    public void The_rejection_reason_names_the_cause(string tasks, int maxTasks, string expected)
    {
        Assert.Null(InvestigationResult.Parse(WithTasks(tasks), true, maxTasks, "T", out var rejection));
        Assert.Equal(expected, rejection);
    }

    [Fact]
    public void Results_unreadable_for_other_reasons_have_no_plan_rejection()
    {
        Assert.Null(InvestigationResult.Parse("no json", true, 8, "T", out var rejection));
        Assert.Null(rejection);
    }

    [Fact]
    public void A_test_criterion_without_verify_commands_still_maps_task_ids()
    {
        var criteria = "[" + Crit("\"id\":\"X\",", "test") + "," + Crit("\"id\":\"X\",", "test") + "]";

        var result = ParseWith(WithTasks("[" + TaskItem("One", "AC1") + "," + TaskItem("Two", "ac2") + "]", criteria), maxTasks: 8,
            hasVerifyCommands: false);

        Assert.All(result.Criteria, c => Assert.Equal(CriterionCheck.Test, c.Check));
        Assert.Equal(["AC1", "AC2"], result.Gaps.Select(g => g.Criterion));
        Assert.Equal(["AC1"], result.Tasks[0].Criteria);
        Assert.Equal(["AC2"], result.Tasks[1].Criteria);
    }
}
