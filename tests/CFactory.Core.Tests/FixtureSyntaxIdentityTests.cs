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
