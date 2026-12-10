using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests.TestImpact;

public sealed class RepositoryAssembliesTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "cf-ra-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(root, true);

    void Touch(string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
    }

    [Fact]
    public void Star_matches_within_one_segment()
    {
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
}
