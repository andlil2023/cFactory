using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class FixtureSyntaxIdentityTests
{
    [Theory]
    [InlineData("namespace App.Tests; public class OwnedTests { }", "App.Tests.OwnedTests")]
    [InlineData("namespace App { namespace Tests { public class OwnedTests { } } }", "App.Tests.OwnedTests")]
    [InlineData("namespace Ignored { } namespace App.Tests { public class OwnedTests { } }", "App.Tests.OwnedTests")]
    [InlineData("namespace App; public class OwnedTests { string x = \"\"\"class PretendTests {}\"\"\"; }", "App.OwnedTests")]
    [InlineData("public class OwnedTests { }", null)]
    public void Identity_uses_namespace_ancestors_not_literal_contents(string source, string? expected)
    {
        var root = Directory.CreateTempSubdirectory("cf-syntax-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "OwnedTests.cs"), source);
            var fixture = FixtureFileIdentification.Identify(root.FullName, "OwnedTests.cs");
            Assert.Equal(FixtureIdentificationKind.Matching, fixture.Kind);
            Assert.Equal(expected, fixture.QualifiedName);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("namespace App; public class OuterTests { private sealed class Helper(int value) { } }", "App.OuterTests")]
    [InlineData("namespace App { public class OuterTests { private record Helper(int Value); } }", "App.OuterTests")]
    [InlineData("public class OuterTests { private struct Helper { } }", null)]
    [InlineData("namespace App { public class OuterTests { interface IHelper { } } }", "App.OuterTests")]
    [InlineData("namespace App; public class OuterTests { private partial class Helper { } private struct State { } }", "App.OuterTests")]
    public void Nested_declarations_do_not_contribute_to_fixture_identity(string source, string? qualifiedName)
    {
        var fixture = IdentifyOuterTestsFile(source);
        Assert.Equal(FixtureIdentificationKind.Matching, fixture.Kind);
        Assert.Equal("OuterTests", Assert.Single(fixture.Names));
        Assert.False(fixture.IsPartial);
        Assert.Equal(qualifiedName is not null, fixture.Namespaced);
        Assert.Equal(qualifiedName, fixture.QualifiedName);
    }

    [Fact]
    public void Nested_name_matching_filename_does_not_override_outer_mismatch()
    {
        var fixture = IdentifyOuterTestsFile("namespace App; public class OtherTests { public class OuterTests { } }");
        Assert.Equal(FixtureIdentificationKind.Different, fixture.Kind);
        Assert.Equal("OtherTests", Assert.Single(fixture.Names));
        Assert.Equal("App.OtherTests", fixture.QualifiedName);
    }

    [Theory]
    [InlineData("namespace App { public class OuterTests { } interface IHelper { } }")]
    [InlineData("namespace App; public class OuterTests { private class Helper { int value = ; } }")]
    [InlineData("namespace App; public class OuterTests { private class Helper {\n#region helper\n#endregion\n} }")]
    public void Unsupported_top_level_type_or_nested_parse_error_or_directive_still_vetoes_identity(string source)
    {
        var fixture = IdentifyOuterTestsFile(source);
        Assert.Equal(FixtureIdentificationKind.Unknown, fixture.Kind);
        Assert.Empty(fixture.Names);
    }

    [Theory]
    [InlineData("private class Helper { }", false)]
    [InlineData("private class Helper { [Obsolete] void Method() { } }", true)]
    [InlineData("private class Helper : System.Collections.Generic.List<int> { }", true)]
    public void Nested_attributes_and_class_base_lists_contribute_to_the_hint_not_identity(string helper, bool hasAttributes)
    {
        var fixture = IdentifyOuterTestsFile($"namespace App; public class OuterTests {{ {helper} }}");
        Assert.Equal(FixtureIdentificationKind.Matching, fixture.Kind);
        Assert.Equal(hasAttributes, fixture.HasAttributes);
    }

    private static FixtureIdentification IdentifyOuterTestsFile(string source)
    {
        const string filename = "OuterTests.cs";
        var root = Directory.CreateTempSubdirectory("cf-syntax-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, filename), source);
            return FixtureFileIdentification.Identify(root.FullName, filename);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Long_qualified_namespace_is_validated_without_recursive_prefix_rendering()
    {
        var root = Directory.CreateTempSubdirectory("cf-syntax-");
        try
        {
            var ns = string.Join('.', Enumerable.Repeat("N", 20_000));
            File.WriteAllText(Path.Combine(root.FullName, "OwnedTests.cs"), "namespace " + ns + "; public class OwnedTests { }");
            var fixture = FixtureFileIdentification.Identify(root.FullName, "OwnedTests.cs");
            Assert.Equal(FixtureIdentificationKind.Matching, fixture.Kind);
            Assert.Equal(ns + ".OwnedTests", fixture.QualifiedName);
        }
        finally { root.Delete(true); }
    }
}
