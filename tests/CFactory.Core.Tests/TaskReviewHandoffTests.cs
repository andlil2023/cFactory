using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public class TaskReviewHandoffTests
{
    private static string Json(params object[] entries) => JsonSerializer.Serialize(new { dispositions = entries });
    private static readonly string[] Ids = ["R7-B1", "R7-B2", "R7-B3"];

    [Fact]
    public void Repair_prompt_compacts_stale_diagnostics_without_altering_evidence()
    {
        var review = AttemptFeedback.Create(1, ReviewFeedback.Source, ReviewFeedback.Reason, "review", "prior finding", []);
        var check = AttemptFeedback.Create(2, "test", "exit-code", "failed", new string('x', 8000), ["a.cs"])
            with { FactoryVerification = [new("test", false, 1, TimeSpan.Zero)] };
        AttemptFeedback[] history = [review, check, review with { Details = "current finding" }, check with { Details = "latest failure" }];
        var compact = ImplementStep.RepairHistory(history, true).ToArray();
        Assert.DoesNotContain("prior finding", AttemptFeedback.ToJsonArray(compact));
        Assert.True(compact[1].Details.Length < 100);
        Assert.StartsWith("[superseded historical feedback]", compact[0].Summary);
        Assert.StartsWith("[superseded historical feedback]", compact[1].Summary);
        Assert.Equal("review", history[0].Summary);
        Assert.Equal(history[1].FactoryVerification, compact[1].FactoryVerification);
        Assert.Equal(8000, history[1].Details.Length);
        Assert.Equal(history[2..], compact[2..]);
        Assert.Equal(review, ImplementStep.RepairHistory(history, false).First());
    }

    [Fact]
    public void Strategy_change_targets_only_current_unresolved_must_ids()
    {
        var first = new ReviewFinding(RuleSeverity.Must, null, null, null, "new", null);
        var recurring = first with { Origin = "unresolved", Problem = "still fails" };
        var review = new Review(2, 7, false, "reject", [], [first, recurring, recurring with { Severity = RuleSeverity.Should }]);
        var guidance = TaskReviewHandoff.RecurrenceGuidance(review);
        Assert.Contains("R7-B2. Change strategy", guidance);
        Assert.DoesNotContain("R7-B1", guidance);
        Assert.DoesNotContain("R7-B3", guidance);
        Assert.Contains(guidance, TaskReviewHandoff.Prompt(review));
        Assert.Empty(TaskReviewHandoff.RecurrenceGuidance(review with { Findings = [first] }));
    }

    [Fact]
    public void All_states_are_accounted_for_but_blocked_is_not_reviewable()
    {
        var result = TaskReviewDispositions.Parse(Json(
            new { id = Ids[0], status = "addressed", change = "Added test", reference = "Tests.cs:42" },
            new { id = Ids[1], status = "disputed", justification = "The API already rejects null." },
            new { id = Ids[2], status = "blocked", impediment = "Missing credentials" }), Ids);
        Assert.True(result.Complete);
        Assert.False(result.Reviewable);
        Assert.Equal("Tests.cs:42", result.Dispositions[0].Reference);
        Assert.Equal("Missing credentials", result.Dispositions[2].Impediment);
    }

    [Fact]
    public void Dispute_alone_is_reviewable_and_blocked_alone_is_not()
    {
        var dispute = TaskReviewDispositions.Parse(Json(new { id = Ids[0], status = "disputed", justification = "Already covered by API" }), [Ids[0]]);
        Assert.True(dispute.Complete);
        Assert.True(dispute.Reviewable);
        Assert.Equal("Already covered by API", dispute.Dispositions.Single().Justification);
        var blocked = TaskReviewDispositions.Parse(Json(new { id = Ids[0], status = "blocked", impediment = "Credentials unavailable" }), [Ids[0]]);
        Assert.True(blocked.Complete);
        Assert.False(blocked.Reviewable);
    }

    [Theory]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"addressed\",\"reference\":\"test:42\"}]}")]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"addressed\",\"reference\":\"test:42\",\"change\":\"  \"}]}")]
    public void Addressed_requires_change_even_with_reference(string json)
    {
        var result = TaskReviewDispositions.Parse(json, [Ids[0]]);
        Assert.False(result.Reviewable);
        Assert.Contains(result.Corrections, e => e.Contains(Ids[0]) && e.Contains("change"));
    }

    [Theory]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"addressed\",\"change\":\"test\"}]}", "reference")]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"disputed\",\"justification\":\"  \"}]}", "justification")]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"blocked\",\"impediment\":\"\"}]}", "impediment")]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"done\"}]}", "status")]
    [InlineData("{\"dispositions\":[{\"id\":\"R6-B1\",\"status\":\"disputed\",\"justification\":\"reason\"}]}", "foreign")]
    [InlineData("{\"dispositions\":{}}", "array")]
    [InlineData("commentary {}", "JSON")]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"id\":\"R7-B1\"}]}", "Malformed")]
    public void Invalid_responses_report_actionable_errors(string json, string correction)
    {
        var result = TaskReviewDispositions.Parse(json, [Ids[0]]);
        Assert.False(result.Complete);
        Assert.Contains(result.Corrections, e => e.Contains(correction, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"disputed\",\"justification\":\"\\uD800\"}]}")]
    [InlineData("{\"dispositions\":[{\"id\":\"\\uD800\",\"status\":\"disputed\",\"justification\":\"reason\"}]}")]
    [InlineData("{\"dispositions\":[{\"id\":\"R7-B1\",\"\\uD800\":\"value\"}]}")]
    public void Invalid_surrogates_return_corrections_without_throwing(string json)
    {
        var result = TaskReviewDispositions.Parse(json, [Ids[0]]);
        Assert.False(result.Reviewable);
        Assert.NotEmpty(result.Corrections);
        Assert.Empty(result.Dispositions);
    }

    [Fact]
    public void Literal_unpaired_surrogate_is_rejected_without_throwing()
    {
        var json = "{\"dispositions\":[{\"id\":\"R7-B1\",\"status\":\"disputed\",\"justification\":\"" + (char)0xD800 + "\"}]}";
        var result = TaskReviewDispositions.Parse(json, [Ids[0]]);
        Assert.False(result.Complete);
        Assert.False(result.Reviewable);
        Assert.NotEmpty(result.Corrections);
        Assert.Empty(result.Dispositions);
        Assert.Throws<ArgumentException>(() => TaskReviewDispositions.Parse(json, [Ids[0], Ids[0]]));
    }

    [Fact]
    public void Unknown_field_correction_is_attributed_to_current_id()
    {
        var result = TaskReviewDispositions.Parse(Json(new { id = Ids[0], status = "addressed", change = "test", evidence = "test:42" }), [Ids[0]]);
        Assert.False(result.Complete);
        Assert.Contains(result.Corrections, e => e.Contains(Ids[0]) && e.Contains("unexpected field") && e.Contains("reference"));
        Assert.DoesNotContain(result.Corrections, e => e.Contains(Ids[0]) && e.Contains("provide exactly one disposition"));
    }

    [Fact]
    public void Diagnostics_do_not_quote_untrusted_text_or_repeat_unbounded_field_names()
    {
        const string privateText = "sensitive-model-output";
        var fields = Enumerable.Range(0, 100).ToDictionary(i => privateText + i, _ => "value");
        fields["id"] = Ids[0];
        var badShape = TaskReviewDispositions.Parse(Json(fields), [Ids[0]]);
        Assert.Single(badShape.Corrections);
        string[] replies = [Json(fields), Json(new { id = privateText }), privateText + "\n" + Json(fields)];
        foreach (var reply in replies)
        {
            var result = TaskReviewDispositions.Parse(reply, [Ids[0]]);
            Assert.False(result.Reviewable);
            Assert.DoesNotContain(privateText, string.Join("\n", result.Corrections));
        }
    }

    [Fact]
    public void Missing_final_response_and_trailing_content_are_not_claims()
    {
        var missing = TaskReviewDispositions.Parse(null, [Ids[0]]);
        Assert.False(missing.Complete);
        Assert.Contains(missing.Corrections, e => e.Contains(Ids[0]));
        var final = Json(new { id = Ids[0], status = "disputed", justification = "reason" });
        Assert.False(TaskReviewDispositions.Parse(final + " commentary", [Ids[0]]).Complete);
    }

    [Fact]
    public void Duplicate_and_missing_ids_are_reported()
    {
        var entry = new { id = Ids[0], status = "disputed", justification = "reason" };
        var result = TaskReviewDispositions.Parse(Json(entry, entry), Ids);
        Assert.Contains(result.Corrections, e => e.Contains(Ids[0]) && e.Contains("duplicate"));
        Assert.Contains(result.Corrections, e => e.Contains(Ids[1]));
        Assert.Contains(result.Corrections, e => e.Contains(Ids[2]));
        Assert.False(result.Reviewable);
    }

    [Fact]
    public void Count_field_and_encoded_limits_are_enforced_without_clipping()
    {
        string Claim(string reference) => Json(new { id = Ids[0], status = "addressed", change = "change", reference });
        var maximum = new string('x', TaskReviewDispositions.MaxFieldLength);
        var good = TaskReviewDispositions.Parse(Claim(maximum), [Ids[0]]);
        Assert.True(good.Reviewable);
        Assert.Equal(maximum, good.Dispositions.Single().Reference);
        Assert.False(TaskReviewDispositions.Parse(Claim(maximum + "x"), [Ids[0]]).Complete);
        var entry = new { id = Ids[0], status = "disputed", justification = "reason" };
        var excess = TaskReviewDispositions.Parse(Json(entry, entry), [Ids[0]]);
        Assert.Contains(excess.Corrections, e => e.Contains("Too many dispositions"));
        Assert.Empty(excess.Dispositions);
        var max = checked((int)TaskReviewDispositions.MaxEncodedLength([Ids[0]]));
        var json = Claim("test");
        Assert.True(TaskReviewDispositions.Parse(json + new string(' ', max - json.Length), [Ids[0]]).Complete);
        Assert.False(TaskReviewDispositions.Parse(json + new string(' ', max + 1 - json.Length), [Ids[0]]).Complete);
        Assert.True(TaskReviewDispositions.Parse(Claim(new string('\n', TaskReviewDispositions.MaxFieldLength - 1) + "x"), [Ids[0]]).Complete);
    }
}
