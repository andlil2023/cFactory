using System.Xml.Linq;
using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests.TestImpact;

public sealed class SelectionFilterTests
{
    static TestCase Case(string fixture, string method) => new("A.dll", fixture, method, 0);

    [Fact]
    public void Whole_fixture_collapses_to_one_clause()
    {
        TestCase[] all = [Case("N.T", "A"), Case("N.T", "B"), Case("N.U", "C")];
        Assert.Equal("FullyQualifiedName~N.T.", SelectionFilter.Expression([all[0], all[1]], all));
    }

    [Fact]
    public void Partial_fixture_lists_exact_methods()
    {
        TestCase[] all = [Case("N.T", "A"), Case("N.T", "B"), Case("N.T", "C")];
        Assert.Equal("FullyQualifiedName=N.T.A|FullyQualifiedName=N.T.B", SelectionFilter.Expression([all[1], all[0]], all));
    }

    [Fact]
    public void Fixture_clauses_precede_method_clauses()
    {
        TestCase[] all = [Case("N.A", "X"), Case("N.A", "Y"), Case("N.B", "Z"), Case("N.Z", "Q")];
        Assert.Equal("FullyQualifiedName~N.Z.|FullyQualifiedName=N.A.X", SelectionFilter.Expression([all[3], all[0]], all));
    }

    [Fact]
    public void Special_characters_are_escaped()
    {
        TestCase[] all = [Case("N.T(1)", "A")];
        Assert.Equal(@"FullyQualifiedName~N.T\(1\).", SelectionFilter.Expression(all, all));
        TestCase[] two = [Case("N.T", "A=b"), Case("N.T", "B")];
        Assert.Equal(@"FullyQualifiedName=N.T.A\=b", SelectionFilter.Expression([two[0]], two));
    }

    [Fact]
    public void Empty_selection_is_rejected_because_an_empty_filter_runs_everything()
    {
        TestCase[] all = [Case("N.T", "A")];
        Assert.Throws<ArgumentException>(() => SelectionFilter.Expression([], all));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Run_settings_rejects_an_empty_expression(string expression) =>
        Assert.Throws<ArgumentException>(() => SelectionFilter.RunSettings(expression));

    [Fact]
    public void Run_settings_is_well_formed_for_two_thousand_methods()
    {
        var all = Enumerable.Range(0, 2000).Select(i => Case("N.T&<" + i, "M" + i)).Concat([Case("N.T&<0", "Extra")]).ToArray();
        var expression = SelectionFilter.Expression(all.Take(2000).ToArray(), all);
        var doc = XDocument.Parse(SelectionFilter.RunSettings(expression));
        Assert.Equal(expression, doc.Root!.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value);
    }
}
