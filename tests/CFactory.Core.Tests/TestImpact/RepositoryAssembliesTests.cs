using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests.TestImpact;

public sealed class RepositoryAssembliesTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "cf-ra-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    string Touch(string relative, string text = "", int ageMinutes = 0)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-ageMinutes));
        return Path.GetFullPath(path);
    }

    [Fact]
    public void Star_matches_within_one_segment()
    {
        Touch("tests/A/A.Tests.csproj");
        Touch("tests/B/B.Tests.csproj");
        Touch("tests/A/bin/Debug/A.Tests.dll");
        Touch("tests/B/bin/Debug/B.Tests.dll");
        Touch("tests/B/bin/Debug/deep/C.Tests.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Equal(
            [Path.Combine(root, "tests", "A", "bin", "Debug", "A.Tests.dll"), Path.Combine(root, "tests", "B", "bin", "Debug", "B.Tests.dll")],
            r.TestAssemblies);
        Assert.Empty(r.UnmatchedPatterns);
    }

    [Fact]
    public void Production_assemblies_are_those_named_like_a_project()
    {
        Touch("src/Lib/Lib.csproj");
        Touch("tests/A.Tests/A.Tests.csproj");
        Touch("tests/A.Tests/bin/Debug/A.Tests.dll");
        Touch("tests/A.Tests/bin/Debug/Lib.dll");
        Touch("tests/A.Tests/bin/Debug/Newtonsoft.Json.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Equal([Path.Combine(root, "tests", "A.Tests", "bin", "Debug", "Lib.dll")], r.ProductionAssemblies);
        Assert.Equal(["src/Lib/Lib.csproj", "tests/A.Tests/A.Tests.csproj"], r.ProjectFiles);
    }

    [Fact]
    public void Unmatched_pattern_is_reported()
    {
        Touch("tests/A/bin/A.Tests.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/A.Tests.dll", "nothing/*.dll"]);
        Assert.Equal(["nothing/*.dll"], r.UnmatchedPatterns);
    }

    [Fact]
    public void Bin_obj_and_node_modules_are_not_scanned_for_projects()
    {
        Touch("src/Lib/Lib.csproj");
        Touch("src/Lib/bin/X/X.csproj");
        Touch("src/Lib/obj/Y.csproj");
        Touch("web/node_modules/p/Z.csproj");
        Touch(".hidden/H.csproj");
        Assert.Equal(["src/Lib/Lib.csproj"], RepositoryAssemblies.Resolve(root, []).ProjectFiles);
    }

    [Fact]
    public void Upper_case_bin_is_not_scanned_for_projects_on_windows()
    {
        if (!OperatingSystem.IsWindows()) return;
        Touch("src/Lib/Lib.csproj");
        Touch("src/Lib/BIN/X/X.csproj");
        Touch("src/Lib/Obj/Y.csproj");
        Assert.Equal(["src/Lib/Lib.csproj"], RepositoryAssemblies.Resolve(root, []).ProjectFiles);
    }

    [Fact]
    public void Only_files_ending_in_dll_are_production_assemblies()
    {
        Touch("src/Lib/Lib.csproj");
        Touch("tests/A.Tests/A.Tests.csproj");
        Touch("tests/A.Tests/bin/Debug/A.Tests.dll");
        Touch("tests/A.Tests/bin/Debug/Lib.dllx");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Empty(r.ProductionAssemblies);
    }

    [Fact]
    public void Owner_copy_of_a_test_assembly_wins_over_a_stale_copy_in_another_test_bin()
    {
        Touch("tests/A.Tests/A.Tests.csproj");
        Touch("tests/Z.Tests/Z.Tests.csproj");
        var a = Touch("tests/A.Tests/bin/Debug/A.Tests.dll");
        var stale = Touch("tests/A.Tests/bin/Debug/Z.Tests.dll", ageMinutes: 30);
        var owner = Touch("tests/Z.Tests/bin/Debug/Z.Tests.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Equal([a, owner], r.TestAssemblies);
        Assert.Equal([(stale, owner)], r.Duplicates);
    }

    [Fact]
    public void Owner_copy_wins_even_when_another_copy_is_newer()
    {
        Touch("tests/A.Tests/A.Tests.csproj");
        Touch("tests/Z.Tests/Z.Tests.csproj");
        Touch("tests/A.Tests/bin/Debug/A.Tests.dll");
        Touch("tests/A.Tests/bin/Debug/Z.Tests.dll");
        var owner = Touch("tests/Z.Tests/bin/Debug/Z.Tests.dll", ageMinutes: 30);
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Contains(owner, r.TestAssemblies);
    }

    [Fact]
    public void Newest_production_copy_wins_and_ties_go_to_the_first_path()
    {
        Touch("src/Lib/Lib.csproj");
        Touch("src/Util/Util.csproj");
        Touch("tests/A.Tests/A.Tests.csproj");
        Touch("tests/B.Tests/B.Tests.csproj");
        Touch("tests/A.Tests/bin/Debug/A.Tests.dll");
        Touch("tests/B.Tests/bin/Debug/B.Tests.dll");
        Touch("tests/A.Tests/bin/Debug/Lib.dll", ageMinutes: 30);
        var newest = Touch("tests/B.Tests/bin/Debug/Lib.dll");
        var first = Touch("tests/A.Tests/bin/Debug/Util.dll");
        Touch("tests/B.Tests/bin/Debug/Util.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Equal(new[] { newest, first }.Order(StringComparer.Ordinal), r.ProductionAssemblies);
    }

    [Fact]
    public void Test_assembly_without_a_project_is_skipped_and_reported()
    {
        Touch("tests/A.Tests/A.Tests.csproj");
        var a = Touch("tests/A.Tests/bin/Debug/A.Tests.dll");
        var orphan = Touch("tests/Gone.Tests/bin/Debug/Gone.Tests.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Equal([a], r.TestAssemblies);
        Assert.Equal([orphan], r.SkippedTestAssemblies);
        Assert.Empty(r.UnmatchedPatterns);
    }

    [Fact]
    public void Assembly_name_from_the_project_file_decides_production_and_test_ownership()
    {
        Touch("src/Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><AssemblyName Condition="'$(Configuration)' == 'Odd'">Odd.Lib</AssemblyName></PropertyGroup>
              <PropertyGroup><AssemblyName>Acme.Lib</AssemblyName></PropertyGroup>
            </Project>
            """);
        Touch("tests/A.Tests/A.Tests.csproj", "<Project><PropertyGroup><AssemblyName>Acme.A.Tests</AssemblyName></PropertyGroup></Project>");
        var tests = Touch("tests/A.Tests/bin/Debug/Acme.A.Tests.dll");
        var lib = Touch("tests/A.Tests/bin/Debug/Acme.Lib.dll");
        Touch("tests/A.Tests/bin/Debug/Lib.dll");
        var r = RepositoryAssemblies.Resolve(root, ["tests/*/bin/Debug/*.Tests.dll"]);
        Assert.Equal([tests], r.TestAssemblies);
        Assert.Empty(r.SkippedTestAssemblies);
        Assert.Equal([lib], r.ProductionAssemblies);
        Assert.Equal("Acme.Lib", r.ProjectAssemblyNames["src/Lib/Lib.csproj"]);
    }

    [Theory]
    [InlineData(null, "Lib")]
    [InlineData("", "Lib")]
    [InlineData("not xml", "Lib")]
    [InlineData("<Project />", "Lib")]
    [InlineData("<Project><PropertyGroup><AssemblyName>$(Prefix).Lib</AssemblyName></PropertyGroup></Project>", "Lib")]
    [InlineData("<Project><PropertyGroup><AssemblyName> Acme </AssemblyName></PropertyGroup></Project>", "Acme")]
    public void Assembly_name_falls_back_to_the_file_name(string? text, string expected) =>
        Assert.Equal(expected, RepositoryAssemblies.AssemblyName("src/Lib/Lib.csproj", text));
}
