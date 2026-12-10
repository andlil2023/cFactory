using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

public sealed class TestSelectorTests
{
    const string Attributes = """
        namespace Xunit { public class FactAttribute : System.Attribute {} }

        """;

    static ReferenceMap Map(string production, string tests)
    {
        var prod = FixtureCompiler.Compile("Prod", production, isTest: false);
        var test = FixtureCompiler.Compile("Prod.Tests", Attributes + tests, isTest: true, prod);
        using (prod.Image)
        using (test.Image)
            return ReferenceMapReader.Read([prod, test]);
    }

    static SelectionRequest Request(
        IReadOnlyList<ChangedMember>? members = null,
        IReadOnlyList<string>? otherFiles = null,
        IReadOnlyList<string>? projects = null,
        IReadOnlyList<string>? fixtureFiles = null,
        Func<string, string?>? read = null,
        IReadOnlyList<string>? required = null) =>
        new(new ChangeSet(members ?? [], otherFiles ?? []), projects ?? [], fixtureFiles ?? [], read ?? (_ => null), required ?? []);

    static string[] Names(IEnumerable<TestCase> tests) => [.. tests.Select(t => t.FullyQualifiedName)];

    static ChangedMember Changed(string type, string member) => new(type, member);

    [Fact]
    public void Test_calling_changed_member_is_direct()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.P", "Foo")]));

        Assert.Equal(["N.T.A"], Names(result.Direct));
        Assert.Empty(result.OneHop);
    }

    [Fact]
    public void Test_reaching_change_through_test_helper_is_direct()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public static class TestHelper { public static P Make() { var p = new P(); p.Foo(); return p; } } public class T { [Xunit.Fact] public void A() => TestHelper.Make(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.P", "Foo")]));

        Assert.Equal(["N.T.A"], Names(result.Direct));
    }

    [Fact]
    public void Test_reaching_change_through_one_production_member_is_one_hop()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} public void Outer() => Foo(); } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Outer(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.P", "Foo")]));

        Assert.Empty(result.Direct);
        Assert.Equal(["N.T.A"], Names(result.OneHop));
    }

    [Fact]
    public void Two_production_hops_are_not_selected()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} public void Mid() => Foo(); public void Outer() => Mid(); } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Outer(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.P", "Foo")]));

        Assert.Empty(result.Direct);
        Assert.Empty(result.OneHop);
        Assert.Empty(result.Unmappable);
    }

    [Fact]
    public void Changed_implementation_selects_test_calling_the_interface()
    {
        var map = Map(
            "namespace N { public interface IShape { double Area(); } public class Square : IShape { public double Area() => 1; } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => ((IShape)null).Area(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.Square", "Area")]));

        Assert.Equal(["N.T.A"], Names(result.Direct));
    }

    [Fact]
    public void Unrelated_member_of_same_type_is_not_selected()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} public void Bar() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.P", "Bar")]));

        Assert.Empty(result.Direct);
        Assert.Empty(result.OneHop);
    }

    [Fact]
    public void Changed_test_method_selects_itself()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() {} [Xunit.Fact] public void B() {} } }");

        var result = TestSelector.Select(map, Request([Changed("N.T", "A")]));

        Assert.Equal(["N.T.A"], Names(result.Direct));
    }

    [Fact]
    public void Removed_member_marks_whole_type()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} public void Bar() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); [Xunit.Fact] public void B() => new P().Bar(); [Xunit.Fact] public void C() {} } }");

        var result = TestSelector.Select(map, Request([Changed("N.P", "Gone")]));

        Assert.Equal(["N.T.A", "N.T.B"], Names(result.Direct));
    }

    [Fact]
    public void Missing_type_adds_nothing()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); } }");

        var result = TestSelector.Select(map, Request([Changed("N.Nope", "*"), Changed("N.Nope", "X")]));

        Assert.Empty(result.Direct);
        Assert.Empty(result.OneHop);
        Assert.Empty(result.Unmappable);
    }

    [Fact]
    public void Fixture_files_and_required_tests_are_added_to_direct()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() {} } public class U { [Xunit.Fact] public void B() {} } public class V { [Xunit.Fact] public void C() {} } }");

        var result = TestSelector.Select(map, Request(
            fixtureFiles: ["tests/T.cs", "tests/missing.cs"],
            read: path => path == "tests/T.cs" ? "namespace N { public class T { } }" : null,
            required: ["N.V.C", "N.Unknown.Z"]));

        Assert.Equal(["N.T.A", "N.V.C"], Names(result.Direct));
        Assert.Equal(["N.Unknown.Z"], result.UnmatchedRequiredTests);
    }

    /// <summary>The change set of a one-line edit at the given 1-based line of src/P.cs, whose current text is source.</summary>
    static ChangeSet LineEdit(string source, int line, string before)
    {
        source = source.Replace("\r\n", "\n");
        var after = source.Split('\n')[line - 1];
        var diff = $"diff --git a/src/P.cs b/src/P.cs\n--- a/src/P.cs\n+++ b/src/P.cs\n@@ -{line},1 +{line},1 @@\n-{before}\n+{after}\n";
        return ChangedMembers.From(diff, path => path == "src/P.cs" ? source : null);
    }

    static TestSelection SelectEdit(string production, string tests, int line, string before) =>
        TestSelector.Select(Map(production, tests), new SelectionRequest(LineEdit(production, line, before), [], [], _ => null, []));

    [Fact]
    public void Get_only_property_change_selects_only_tests_reaching_the_getter()
    {
        const string production = """
            namespace N;
            public class P
            {
                public int X => 1;
                public void Foo() {}
            }
            """;

        var result = SelectEdit(production,
            "namespace N { public class T { [Xunit.Fact] public void A() { _ = new P().X; } [Xunit.Fact] public void B() => new P().Foo(); } }",
            4, "    public int X => 0;");

        Assert.Equal(["N.T.A"], Names(result.Direct));
        Assert.Empty(result.OneHop);
    }

    [Fact]
    public void Field_change_without_static_constructor_selects_tests_reaching_the_constructor_only()
    {
        const string production = """
            namespace N;
            public class P
            {
                int count = 1;
                public int Count() => count;
                public static void S() {}
            }
            """;

        var result = SelectEdit(production,
            "namespace N { public class T { [Xunit.Fact] public void A() => new P(); [Xunit.Fact] public void B() => P.S(); } }",
            4, "    int count = 0;");

        Assert.Equal(["N.T.A"], Names(result.Direct));
        Assert.Empty(result.OneHop);
    }

    [Fact]
    public void Const_change_selects_the_whole_type()
    {
        const string production = """
            namespace N;
            public class P
            {
                public const int Limit = 2;
                public static void S() {}
            }
            """;

        var result = SelectEdit(production,
            "namespace N { public class T { [Xunit.Fact] public void A() => P.S(); [Xunit.Fact] public void B() {} } }",
            4, "    public const int Limit = 1;");

        Assert.Equal(["N.T.A"], Names(result.Direct));
    }

    [Fact]
    public void Dispatch_edge_followed_by_one_production_hop_is_one_hop()
    {
        var map = Map(
            "namespace N { public interface IShape { double Area(); } public class Square : IShape { public double Area() => 1; } public static class Calc { public static double Total(IShape s) => s.Area(); } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => Calc.Total(new Square()); } }");

        var result = TestSelector.Select(map, Request([Changed("N.Square", "Area")]));

        Assert.Empty(result.Direct);
        Assert.Equal(["N.T.A"], Names(result.OneHop));
    }

    [Fact]
    public void Project_file_change_selects_owning_and_referencing_test_assemblies_smallest_first()
    {
        var prod = FixtureCompiler.Compile("Prod", "namespace N { public class P { public void Foo() {} } }", isTest: false);
        var small = FixtureCompiler.Compile("Small.Tests", Attributes + "namespace S { public class T { [Xunit.Fact] public void A() => new N.P().Foo(); } }", isTest: true, prod);
        var big = FixtureCompiler.Compile("Big.Tests", Attributes + "namespace B { public class T { [Xunit.Fact] public void A() {} [Xunit.Fact] public void B() => new N.P().Foo(); [Xunit.Fact] public void C() {} } }", isTest: true, prod);
        var other = FixtureCompiler.Compile("Other.Tests", Attributes + "namespace O { public class T { [Xunit.Fact] public void A() {} } }", isTest: true);
        ReferenceMap map;
        using (prod.Image)
        using (small.Image)
        using (big.Image)
        using (other.Image)
            map = ReferenceMapReader.Read([prod, small, big, other]);

        var result = TestSelector.Select(map, Request(
            members: [Changed("N.P", "Foo")],
            otherFiles: ["src/Prod/Prod.csproj"],
            projects: ["src/Prod/Prod.csproj", "tests/Small.Tests/Small.Tests.csproj"]));

        Assert.Equal(["S.T.A", "B.T.B"], Names(result.Direct.OrderByDescending(t => t.Assembly)));
        Assert.Equal([["B.T.A", "B.T.C"]], result.Unmappable.Select(Names).ToArray());
        Assert.Empty(result.LeftToFinalRun);

        var both = TestSelector.Select(map, Request(
            otherFiles: ["src/Prod/Prod.csproj", "src/Prod/Util/readme.txt"],
            projects: ["src/Prod/Prod.csproj"]));

        Assert.Equal([["S.T.A"], ["B.T.A", "B.T.B", "B.T.C"]], both.Unmappable.Select(Names).ToArray());
        Assert.Empty(both.LeftToFinalRun);
    }

    [Fact]
    public void Project_file_assembly_name_decides_which_tests_a_non_code_change_selects()
    {
        var map = Map("namespace N { public class P {} }", "namespace N { public class T { [Xunit.Fact] public void A() => new P(); } }");

        var result = TestSelector.Select(map, Request(
            otherFiles: ["src/Library/data.json"],
            projects: ["src/Library/Library.csproj"],
            read: p => p == "src/Library/Library.csproj" ? "<Project><PropertyGroup><AssemblyName>Prod</AssemblyName></PropertyGroup></Project>" : null));

        Assert.Equal([["N.T.A"]], result.Unmappable.Select(Names).ToArray());
        Assert.Empty(result.LeftToFinalRun);
    }

    [Fact]
    public void File_without_owning_project_is_left_to_final_run()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); } }");

        var result = TestSelector.Select(map, Request(
            otherFiles: ["tools/data.json", "Directory.Build.props", "src/Unknown/Unknown.csproj"],
            projects: ["src/Prod/Prod.csproj", "src/Unknown/Unknown.csproj"]));

        Assert.Equal(["Directory.Build.props", "src/Unknown/Unknown.csproj", "tools/data.json"], result.LeftToFinalRun);
        Assert.Empty(result.Unmappable);
        Assert.Empty(result.Direct);
    }

    [Fact]
    public void No_changes_gives_empty_selection()
    {
        var map = Map(
            "namespace N { public class P { public void Foo() {} } }",
            "namespace N { public class T { [Xunit.Fact] public void A() => new P().Foo(); } }");

        var result = TestSelector.Select(map, Request());

        Assert.Empty(result.Direct);
        Assert.Empty(result.OneHop);
        Assert.Empty(result.Unmappable);
        Assert.Empty(result.LeftToFinalRun);
    }
}
