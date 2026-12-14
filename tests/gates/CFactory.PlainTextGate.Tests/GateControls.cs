using System.Text.Json;
using CFactory.Core;

namespace CFactory.PlainTextGate.Tests;

public sealed class GateControls
{
    private static readonly Transcript Input = new("control", ["cause"], ["cause"]);
    private const string Header = "Failed final verification check: two (exit code 1).";
    private static List<string> Grade(string description, string condition = "") =>
        PlainTextRepairGate.Grade(JsonSerializer.SerializeToElement(new { description, evidence = new { condition } }), Input);

    [Fact]
    public void Passing_label_does_not_identify_failed_check()
    {
        var defects = Grade("Failed final verification check: one\nPassing check: two\ncause");
        Assert.Contains(defects, d => d.StartsWith("identity:"));
    }

    [Fact]
    public void Conflicting_failed_headers_are_not_an_identity()
    {
        foreach (var separator in new[] { "\n", " " })
            Assert.Contains(Grade(Header + separator + "Failed final verification check: one\ncause"), d => d.StartsWith("identity:"));
    }

    [Fact]
    public void Scope_and_budget_cover_nested_task_fields()
    {
        string condition = string.Join('\n', Enumerable.Repeat("cause", 100));
        var defects = Grade(Header + "\ncause", "other check: stale diagnostic\n" + condition);
        Assert.Contains(defects, d => d.StartsWith("attribution:"));
        Assert.Contains(defects, d => d.StartsWith("budget:"));
        // Independent of the passing marker: one line in the description, 99 or 100 in evidence.
        Assert.Empty(Grade(Header + "\ncause", string.Join('\n', Enumerable.Repeat("cause", 99))));
        Assert.Contains(Grade(Header + "\ncause", condition), d => d.StartsWith("budget:"));
    }

    [Fact]
    public void Duplicate_command_cannot_substitute_for_enrolled_second_command()
    {
        static CommandRequest Call(string name) => new("dotnet", ["test", name + ".slnx"], "tree", TimeSpan.FromSeconds(1));
        Assert.True(PlainTextRepairGate.ReranSuite([Call("First"), Call("Second")]));
        Assert.False(PlainTextRepairGate.ReranSuite([Call("First"), Call("First")]));
        Assert.False(PlainTextRepairGate.ReranSuite([Call("Second"), Call("First")]));
    }
}
