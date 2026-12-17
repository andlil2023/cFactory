using System.Text.Json;

namespace CFactory.Core.Tests;

public class PanelRepairRequestEvidenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Criterion_reference_preserves_trailing_space(bool includeShortId)
    {
        var criteria = new List<CriterionResult> { new("AC2 ", false, "selected", [new("proof.cs", null, "full proof")]) };
        if (includeShortId) criteria.Add(new("AC2", true, "different", []));
        var review = new Review(1, 1, false, "summary", [], [], Criteria: criteria)
            { Id = 42, Reviewer = "acceptance", Round = 2 };
        var prompt = PanelRepairRequestEvidence.Render(new([], ["42:criterion:AC2 "]), [review], 2);
        using var json = JsonDocument.Parse(prompt[prompt.IndexOf('{')..]);
        var criterion = Assert.Single(json.RootElement.GetProperty("CriterionContext").EnumerateArray()).GetProperty("Criterion");
        Assert.Equal("AC2 ", criterion.GetProperty("Id").GetString());
        Assert.False(criterion.GetProperty("Met").GetBoolean());
        Assert.Equal("full proof", criterion.GetProperty("Evidence")[0].GetProperty("Note").GetString());
    }

    [Fact]
    public void Projection_uses_original_indices_and_separates_criterion_context()
    {
        var review = new Review(1, 1, false, "summary", [],
            [new(RuleSeverity.Should, null, "advice.cs", 1, "advice", null),
             new(RuleSeverity.Must, null, "source.cs", 7, "problem", "fix\nproof tail")],
            Criteria: [new("AC1", false, "reason", [new("test.cs", null, "note")])])
            { Id = 42, Reviewer = "quality", Round = 2 };
        var prompt = PanelRepairRequestEvidence.Render(new(["42:1"], ["42:criterion:AC1"]), [review], 2);
        using var json = JsonDocument.Parse(prompt[(prompt.IndexOf('{'))..]);
        var root = json.RootElement;
        var finding = Assert.Single(root.GetProperty("AssignedFindings").EnumerateArray());
        Assert.Equal("42:1", finding.GetProperty("Reference").GetString());
        Assert.Equal("quality", finding.GetProperty("Reviewer").GetString());
        Assert.Equal("fix\nproof tail", finding.GetProperty("Finding").GetProperty("Fix").GetString());
        var criterion = Assert.Single(root.GetProperty("CriterionContext").EnumerateArray());
        Assert.Equal("42:criterion:AC1", criterion.GetProperty("Reference").GetString());
        Assert.Equal("note", criterion.GetProperty("Criterion").GetProperty("Evidence")[0].GetProperty("Note").GetString());
        Assert.DoesNotContain("advice.cs", prompt);
    }

    [Fact]
    public async Task Resolver_derives_panel_and_task_ids_from_authoritative_records_and_preserves_criterion_context()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("body"));
        var panelFinding = new ReviewFinding(RuleSeverity.Must, null, "panel.cs", 3, "panel issue", "repair");
        var panelId = await store.AddReviewAsync(run.Id, new Review(1, 100, false, "panel", [],
            [new(RuleSeverity.Should, null, "advice.cs", 1, "advice", null), panelFinding],
            Criteria: [new("AC1", false, "context", [])]) { Reviewer = "quality", Round = 2 });
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1,
            [new TaskDraft("Fix", "fix", [], []) { PanelAssignment = new PanelRepairAssignment([$"{panelId}:1"], [$"{panelId}:criterion:AC1"]) }]));
        var taskFinding = new ReviewFinding(RuleSeverity.Must, null, "task.cs", 4, "task issue", "repair");
        var supersededFinding = new ReviewFinding(RuleSeverity.Must, null, "old.cs", 2, "old issue", "old repair");
        await store.AddReviewAsync(run.Id, new Review(1, 6, false, "older rejection", [], [supersededFinding], Task: task.Number));
        var olderFeedback = ReviewFeedback.Create(1, new ReviewVerdict("reject", [supersededFinding]), [], 6);
        await store.AddFeedbackAsync(run.Id, "implement", olderFeedback, task.Number);
        await store.AddReviewAsync(run.Id, new Review(1, 7, false, "rejected", [], [taskFinding], Task: task.Number));
        var latestFeedback = ReviewFeedback.Create(1,
            new ReviewVerdict("reject", [taskFinding]), [], 7);
        await store.AddFeedbackAsync(run.Id, "implement", latestFeedback, task.Number);

        var history = (await store.ListFeedbackAsync(run.Id, task: task.Number)).Select(x => x.Feedback).ToArray();
        var (handoff, failure) = await PanelRepairRequestEvidence.ResolveHandoffAsync(store, run.Id,
            task.Number, 2, 1, history);

        Assert.Null(failure);
        Assert.NotNull(handoff);
        Assert.Equal([$"{panelId}:1", "R7-B1"], handoff.ExpectedIds);
        Assert.Contains($"{panelId}:criterion:AC1", handoff.Evidence);
        var exact = handoff.Classify($"{{\"dispositions\":[{{\"id\":\"{panelId}:1\",\"status\":\"addressed\",\"change\":\"fixed\",\"reference\":\"x.cs\"}},{{\"id\":\"R7-B1\",\"status\":\"disputed\",\"justification\":\"independent reason\"}}]}}");
        Assert.True(exact.Complete);
        Assert.False(handoff.Classify($"{{\"dispositions\":[{{\"id\":\"{panelId}:1\",\"status\":\"addressed\",\"change\":\"fixed\",\"reference\":\"x.cs\"}},{{\"id\":\"{panelId}:criterion:AC1\",\"status\":\"disputed\",\"justification\":\"context\"}}]}}").Complete);
    }

    [Fact]
    public async Task Resolver_accepts_criterion_only_assignment_without_rejection_and_empty_dispositions()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("body"));
        var panelId = await store.AddReviewAsync(run.Id, new Review(1, 100, false, "panel", [], [],
            Criteria: [new("AC1", false, "context", [])]) { Reviewer = "quality", Round = 2 });
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1,
            [new TaskDraft("Fix", "fix", [], []) { PanelAssignment = new([], [$"{panelId}:criterion:AC1"]) }]));

        var (handoff, failure) = await PanelRepairRequestEvidence.ResolveHandoffAsync(store, run.Id,
            task.Number, 2, 1, []);

        Assert.Null(failure);
        Assert.NotNull(handoff);
        Assert.Empty(handoff.ExpectedIds);
        Assert.Contains($"{panelId}:criterion:AC1", handoff.Evidence);
        Assert.True(handoff.Classify("{\"dispositions\":[]}").Complete);
    }

    [Fact]
    public async Task Resolver_adds_only_linked_task_blockers_to_criterion_only_context()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("body"));
        var panelId = await store.AddReviewAsync(run.Id, new Review(1, 100, false, "panel", [], [],
            Criteria: [new("AC1", false, "context", [])]) { Reviewer = "quality", Round = 2 });
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1,
            [new TaskDraft("Fix", "fix", [], []) { PanelAssignment = new([], [$"{panelId}:criterion:AC1"]) }]));
        var finding = new ReviewFinding(RuleSeverity.Must, null, "task.cs", 4, "task issue", "repair");
        await store.AddReviewAsync(run.Id, new Review(1, 7, false, "rejected", [], [finding], Task: task.Number));
        var feedback = ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 7);
        await store.AddFeedbackAsync(run.Id, "implement", feedback, task.Number);

        var (handoff, failure) = await PanelRepairRequestEvidence.ResolveHandoffAsync(store, run.Id,
            task.Number, 2, 2, [feedback]);

        Assert.Null(failure);
        Assert.NotNull(handoff);
        Assert.Equal(["R7-B1"], handoff.ExpectedIds);
        Assert.Contains($"{panelId}:criterion:AC1", handoff.Evidence);
        Assert.False(handoff.Classify("{\"dispositions\":[]}").Complete);
        var latestComplete = "{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"addressed\",\"change\":\"fixed\",\"reference\":\"x.cs\"}]}";
        Assert.True(handoff.Classify(latestComplete).Complete);
        Assert.False(handoff.Classify(latestComplete.Replace("R7-B1", "R6-B1", StringComparison.Ordinal)).Complete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolver_fails_closed_when_task_rejection_authority_is_missing_or_ambiguous(bool ambiguous)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("body"));
        var panelId = await store.AddReviewAsync(run.Id, new Review(1, 100, false, "panel", [], [],
            Criteria: [new("AC1", false, "context", [])]) { Reviewer = "quality", Round = 2 });
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1,
            [new TaskDraft("Fix", "fix", [], []) { PanelAssignment = new([], [$"{panelId}:criterion:AC1"]) }]));
        var finding = new ReviewFinding(RuleSeverity.Must, null, "task.cs", 4, "task issue", "repair");
        var feedback = ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 99);
        if (ambiguous) feedback = feedback with { ReviewExecutionId = null, Details = "Legacy rejection without an execution citation." };
        await store.AddFeedbackAsync(run.Id, "implement", feedback, task.Number);
        if (ambiguous)
        {
            await store.AddReviewAsync(run.Id, new Review(1, 1, false, "one", [], [finding], Task: task.Number));
            await store.AddReviewAsync(run.Id, new Review(1, 2, false, "two", [], [finding], Task: task.Number));
        }

        var (handoff, failure) = await PanelRepairRequestEvidence.ResolveHandoffAsync(store, run.Id,
            task.Number, 2, 2, [feedback]);

        Assert.Null(handoff);
        Assert.NotNull(failure);
        Assert.Equal(ReviewCheck.HandoffSource, failure.Source);
        Assert.Equal(ReviewCheck.SourceUnavailable, failure.Reason);
    }

    [Fact]
    public void Correction_prompt_preserves_valid_entries_and_missing_diagnostic_when_raw_response_is_capped()
    {
        var handoff = new PanelRepairRequestEvidence.ResolvedHandoff("evidence", ["42:1", "R7-B1"],
            new(["42:1"], []), [], null);
        var response = "{\"dispositions\":[{\"id\":\"42:1\",\"status\":\"addressed\",\"change\":\"specific fix\",\"reference\":\"file.cs:4\"}]}" + new string(' ', 8_100);
        var claims = handoff.Classify(response);
        var prompt = handoff.CorrectionPrompt(response, claims);
        using var prior = JsonDocument.Parse(prompt.Split("<prior_response>\n")[1].Split("\n</prior_response>")[0]);
        var entry = Assert.Single(prior.RootElement.GetProperty("validEntries").EnumerateArray());
        Assert.Equal("specific fix", entry.GetProperty("change").GetString());
        Assert.Equal("file.cs:4", entry.GetProperty("reference").GetString());
        Assert.False(entry.TryGetProperty("justification", out _));
        Assert.False(entry.TryGetProperty("impediment", out _));
        var corrected = "{\"dispositions\":[" + entry.GetRawText() + ",{\"id\":\"R7-B1\",\"status\":\"disputed\",\"justification\":\"independent reason\"}]}";
        Assert.True(handoff.Classify(corrected).Complete);
        Assert.Contains("R7-B1: provide exactly one disposition.", prior.RootElement.GetProperty("diagnostics").ToString());
        Assert.True(prior.RootElement.GetProperty("omittedForLength").GetBoolean());
        Assert.False(prior.RootElement.GetProperty("text").ValueKind == JsonValueKind.String);
    }

    [Fact]
    public void Correction_prompt_serializes_short_response_as_data()
    {
        var handoff = new PanelRepairRequestEvidence.ResolvedHandoff("evidence", ["42:1"], new(["42:1"], []), [], null);
        var response = JsonSerializer.Serialize(new { dispositions = new[] { new { id = "42:1", status = "addressed", change = "quote \" and\nnewline", reference = "x.cs" } } });
        var prompt = handoff.CorrectionPrompt(response, handoff.Classify(response));
        var start = prompt.IndexOf("<prior_response>\n", StringComparison.Ordinal) + "<prior_response>\n".Length;
        using var prior = JsonDocument.Parse(prompt[start..prompt.IndexOf("\n</prior_response>", start, StringComparison.Ordinal)]);
        Assert.Equal(response, prior.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public void Shared_contract_renders_status_requirements_and_clarification_rule_without_correction_data()
    {
        var handoff = new PanelRepairRequestEvidence.ResolvedHandoff("authoritative evidence", ["42:1"], new(["42:1"], []), [], null);
        var contract = handoff.ContractPrompt();
        Assert.Contains("authoritative evidence", contract);
        Assert.Contains("\nPanel disposition response contract:\n", contract);
        Assert.Contains("\"status\":\"addressed\"", contract);
        Assert.Contains("disputed requires nonblank justification", contract);
        Assert.Contains("blocked requires a nonblank impediment", contract);
        Assert.Contains("the question and explain why work cannot proceed until it is answered", contract);
        Assert.DoesNotContain("<prior_response>", contract);
        Assert.DoesNotContain("Correct only the handoff", contract);
    }

    [Fact]
    public void Empty_set_example_is_valid_for_criterion_only_handoff()
    {
        var handoff = new PanelRepairRequestEvidence.ResolvedHandoff("criterion context", [], new([], ["42:criterion:AC1"]), [], null);
        var prompt = handoff.CorrectionPrompt("{}", handoff.Classify("{}"));
        var example = prompt[prompt.IndexOf("{\"dispositions\":[]}", StringComparison.Ordinal)..];
        example = example[..(example.IndexOf('}') + 1)];
        Assert.True(handoff.Classify(example).Complete);
    }

    [Fact]
    public void Classifier_requires_exact_combined_ids_and_distinguishes_blocked_from_reviewable()
    {
        var handoff = new PanelRepairRequestEvidence.ResolvedHandoff("evidence", ["42:1", "R7-B1"],
            new(["42:1"], ["42:criterion:AC1"]), [], null);
        Assert.False(handoff.Classify("{\"dispositions\":[{\"id\":\"42:1\",\"status\":\"addressed\",\"change\":\"fixed\",\"reference\":\"x.cs\"}]}").Complete);
        var complete = handoff.Classify("{\"dispositions\":[{\"id\":\"42:1\",\"status\":\"addressed\",\"change\":\"fixed\",\"reference\":\"x.cs\"},{\"id\":\"R7-B1\",\"status\":\"disputed\",\"justification\":\"independent reason\"}]}");
        Assert.True(complete.Complete);
        Assert.True(complete.Reviewable);
        Assert.False(handoff.Classify("{\"dispositions\":[{\"id\":\"42:criterion:AC1\",\"status\":\"disputed\",\"justification\":\"context only\"}]}").Complete);
        Assert.False(handoff.Classify("{\"dispositions\":[{\"id\":\"R8-B1\",\"status\":\"addressed\",\"change\":\"x\",\"reference\":\"x\"}]}").Complete);
        var blocked = handoff.Classify("{\"dispositions\":[{\"id\":\"42:1\",\"status\":\"blocked\",\"impediment\":\"question and impact\"},{\"id\":\"R7-B1\",\"status\":\"addressed\",\"change\":\"fixed\",\"reference\":\"x\"}]}");
        Assert.True(blocked.Complete);
        Assert.False(blocked.Reviewable);
    }
}
