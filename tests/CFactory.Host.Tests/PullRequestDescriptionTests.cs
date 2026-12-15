using CFactory.Contracts;

namespace CFactory.Host.Tests;

public class PullRequestDescriptionTests
{
    private const string Url = "http://localhost:5000/runs/7";

    private static RunDetailDto Detail(IReadOnlyList<EvidenceCriterionDto> criteria, string source = "pbi:42")
    {
        var run = new RunDto(7, source, "My title", "Succeeded", null, "x", DateTimeOffset.UnixEpoch, null, null, null, 0, 0);
        var tasks = new[] { new TaskDto(1, 1, "Do it", "d", [], [], "Done", 1, "abcdef1234567", []) };
        var ev = new EvidenceDto(criteria, [new VerifyResultDto("build", true, 0, 2500), new VerifyResultDto("test", false, 1, 100)]);
        return new RunDetailDto(run, "", [], [], Tasks: tasks, Evidence: ev);
    }

    private static EvidenceCriterionDto Crit(int i, string reason = "ok", string note = "n") =>
        new($"AC{i}", $"Text {i}", "test", "met", reason, [new EvidenceEntryDto("a.cs", 3, note), new EvidenceEntryDto("b.cs", null, "x")]);

    [Fact]
    public void Layout_has_all_sections()
    {
        var text = PullRequestDescription.Build(Detail([Crit(1)]), Url);
        Assert.StartsWith("cFactory run #7 for PBI 42: My title", text);
        Assert.Contains("| AC1 | Text 1 | test | met | ok | a.cs:3 - n<br>b.cs - x |", text);
        Assert.Contains("- build: passed (2.5 s)", text);
        Assert.Contains("- test: failed (0.1 s)", text);
        Assert.Contains("1. Do it (done, abcdef1)", text);
    }

    [Fact]
    public void Flaky_warning_stays_bounded_and_cannot_inject_markdown()
    {
        var labels = new[] { "Suite.Test`\n## forged", new string('x', 5000), "T.Three", "T.Four" };
        var detail = Detail([Crit(1, new string('a', 4500))]) with
        {
            FinalVerificationRetries = [new("commit", 1, 2, "Succeeded", labels, [], labels)]
        };
        var text = PullRequestDescription.Build(detail, Url);
        Assert.Contains("suspected flaky tests", text);
        Assert.Contains("(+1 more)", text);
        Assert.DoesNotContain("\n## forged", text);
        Assert.True(text.Length <= PullRequestDescription.MaxLength);
    }

    [Fact]
    public void Text_run_has_no_pbi()
    {
        var text = PullRequestDescription.Build(Detail([Crit(1)], "text"), Url);
        Assert.StartsWith("cFactory run #7: My title", text);
    }

    [Fact]
    public void Pipes_and_newlines_are_escaped()
    {
        var text = PullRequestDescription.Build(Detail([Crit(1, "a|b\nc")]), Url);
        Assert.Contains("| a\\|b c |", text);
    }

    [Fact]
    public void Short_run_is_untouched()
    {
        var text = PullRequestDescription.Build(Detail([Crit(1, new string('r', 150))]), Url);
        Assert.Contains(new string('r', 150), text);
        Assert.DoesNotContain("not shown", text);
    }

    [Fact]
    public void Long_reasons_are_shortened_and_rows_kept()
    {
        var crits = Enumerable.Range(1, 12).Select(i => Crit(i, new string('r', 400), new string('n', 400))).ToList();
        var text = PullRequestDescription.Build(Detail(crits), Url);
        Assert.True(text.Length <= 4000);
        Assert.Contains("…", text);
        Assert.DoesNotContain("not shown", text);
        for (var i = 1; i <= 12; i++) Assert.Contains($"| AC{i} |", text);
    }

    [Fact]
    public void Huge_run_cuts_rows_with_final_line()
    {
        var crits = Enumerable.Range(1, 200).Select(i => Crit(i, new string('r', 400), new string('n', 400))).ToList();
        var text = PullRequestDescription.Build(Detail(crits), Url);
        Assert.True(text.Length <= 4000);
        var shown = Enumerable.Range(1, 200).Count(i => text.Contains($"| AC{i} |"));
        Assert.True(shown > 0 && shown < 200);
        var last = text.Split('\n')[^1];
        Assert.StartsWith($"{200 - shown} more criteria not shown", last);
        Assert.Contains(Url, last);
    }
}
