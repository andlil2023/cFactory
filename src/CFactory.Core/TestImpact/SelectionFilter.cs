using System.Security;
using System.Text;

namespace CFactory.Core.TestImpact;

/// <summary>VSTest test-case filter and .runsettings text for a selection.</summary>
public static class SelectionFilter
{
    /// <summary>A fixture whose tests are all selected becomes one contains clause; otherwise one exact clause per test.
    /// Fixture clauses come first, then method clauses, each ordinal.</summary>
    public static string Expression(IReadOnlyList<TestCase> selected, IReadOnlyList<TestCase> allInAssembly)
    {
        // VSTest reads an empty TestCaseFilter as "run everything": an empty selection must never reach a runner.
        if (selected.Count == 0) throw new ArgumentException("A test selection cannot be empty.", nameof(selected));
        var total = allInAssembly.GroupBy(t => t.FixtureType, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(t => t.Method).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var fixtures = new SortedSet<string>(StringComparer.Ordinal);
        var methods = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var group in selected.GroupBy(t => t.FixtureType, StringComparer.Ordinal))
        {
            var picked = group.Select(t => t.Method).ToHashSet(StringComparer.Ordinal);
            if (total.TryGetValue(group.Key, out var all) && all.IsSubsetOf(picked))
                fixtures.Add("FullyQualifiedName~" + Escape(group.Key) + ".");
            else
                foreach (var m in picked) methods.Add("FullyQualifiedName=" + Escape(group.Key + "." + m));
        }
        return string.Join('|', fixtures.Concat(methods));
    }

    public static string RunSettings(string expression) => string.IsNullOrWhiteSpace(expression)
        ? throw new ArgumentException("A test case filter cannot be empty.", nameof(expression))
        : "<RunSettings><RunConfiguration><TestCaseFilter>" + SecurityElement.Escape(expression) +
        "</TestCaseFilter></RunConfiguration></RunSettings>";

    static string Escape(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
