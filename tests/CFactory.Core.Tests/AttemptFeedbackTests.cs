using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public class AttemptFeedbackTests
{
    [Fact]
    public void Json_uses_the_documented_field_names()
    {
        var json = AttemptFeedback.Create(1, "implement", "no-changes", "s", "d", ["a.cs"]).ToJson();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(
            ["attempt", "changedFiles", "details", "reason", "source", "summary"],
            root.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(1, root.GetProperty("attempt").GetInt32());
        Assert.Equal("implement", root.GetProperty("source").GetString());
        Assert.Equal("no-changes", root.GetProperty("reason").GetString());
        Assert.Equal("s", root.GetProperty("summary").GetString());
        Assert.Equal("d", root.GetProperty("details").GetString());
        Assert.Equal(["a.cs"], root.GetProperty("changedFiles").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public void Json_round_trips()
    {
        var original = AttemptFeedback.Create(2, "implement", "r", "s", "d", ["a.cs", "b.cs"]);
        var back = AttemptFeedback.FromJson(original.ToJson());
        Assert.Equal(original.Attempt, back.Attempt);
        Assert.Equal(original.Source, back.Source);
        Assert.Equal(original.Reason, back.Reason);
        Assert.Equal(original.Summary, back.Summary);
        Assert.Equal(original.Details, back.Details);
        Assert.Equal(original.ChangedFiles, back.ChangedFiles);
    }

    [Fact]
    public void Details_longer_than_the_cap_keep_the_end()
    {
        var feedback = AttemptFeedback.Create(1, "s", "r", "s", new string('a', 9000) + "END", []);
        Assert.Equal(AttemptFeedback.MaxDetails, feedback.Details.Length);
        Assert.EndsWith("END", feedback.Details);
    }

    [Fact]
    public void Null_details_become_empty()
    {
        Assert.Equal("", AttemptFeedback.Create(1, "s", "r", "s", null, []).Details);
    }

    [Fact]
    public void Json_array_holds_every_record_in_order()
    {
        var items = new[]
        {
            AttemptFeedback.Create(1, "s", "r1", "s", "d", []),
            AttemptFeedback.Create(2, "s", "r2", "s", "d", ["x"]),
        };
        using var doc = JsonDocument.Parse(AttemptFeedback.ToJsonArray(items));
        Assert.Equal(["r1", "r2"], doc.RootElement.EnumerateArray().Select(e => e.GetProperty("reason").GetString()!).ToArray());
    }
}
