using System.Security.Cryptography;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class ChangedTestQuickCheckTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cf-changed-check-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCommandRunner commands = new();
    private readonly Inputs inputs = new();
    public ChangedTestQuickCheckTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    private sealed class Inputs : ITestInputResolver
    {
        public HashSet<string> Tests { get; } = [];
        public HashSet<string> Production { get; } = [];
        public int Calls;
        public string? Limitation;
        public Task<TestInputOwnership> ResolveAsync(string root, VerifyCommand command, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(["test", "Unit.csproj"], command.Args);
            return Task.FromResult(new TestInputOwnership(Tests, Production, Limitation));
        }
    }

    private QuickCheckEdit FileEdit(string path, string content, bool test = true)
    {
        File.WriteAllText(Path.Combine(root, path), content);
        (test ? inputs.Tests : inputs.Production).Add(path);
        return new(path, null, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content))));
    }
    private TrackedQuickCheck Bind(int budget = 10) => new PiQuickChecks(new Dictionary<string, PiQuickCheck>
    {
        ["changed"] = new("Unit.csproj", "changed-tests"), ["build"] = new("Unit.csproj")
    }, new FakeWorkspaceProvider(), commands, budget, inputs).BindTracked(new("repo", root, "branch", "git", "gitfile"));

    [Fact]
    public async Task Runs_only_changed_fixture_with_safe_helper_not_unchanged_sentinel_or_production_pairing()
    {
        var edited = FileEdit("OwnedTests.cs", """
            namespace App;
            public class OwnedTests
            {
                [Xunit.Fact] public void Works() => Xunit.Assert.Equal(42, new Helper(42).Value);
                private sealed class Helper(int value) { public int Value => value; }
            }
            """);
        FileEdit("SentinelTests.cs", "namespace App; public class SentinelTests { }");
        var production = FileEdit("Owned.cs", "namespace App; public class Owned { }", false);
        var reply = await Bind()("changed", null, [edited, production], default);
        Assert.Contains("passed", reply);
        Assert.Single(commands.Requests);
        Assert.Equal(["test", "./Unit.csproj", "--nologo", "--disable-build-servers", "--filter", "FullyQualifiedName~App.OwnedTests."], commands.Requests[0].Args);
        Assert.True(commands.Requests[0].RequireDirectExecutable);
    }

    [Fact]
    public async Task Missing_empty_reverted_and_stale_provenance_never_launch_tests()
    {
        var edited = FileEdit("OwnedTests.cs", "namespace App; public class OwnedTests { }");
        var check = Bind();
        Assert.Contains("provenance", await check("changed", null, null, default));
        Assert.Contains("no files", await check("changed", null, [], default));
        Assert.Contains("no net edits", await check("changed", null, [edited with { Original = edited.Current }], default));
        File.AppendAllText(Path.Combine(root, edited.Path), " // external edit");
        Assert.Contains("snapshot", await check("changed", null, [edited], default));
        Assert.Empty(commands.Requests);
        Assert.Equal(0, inputs.Calls);
    }

    [Theory]
    [InlineData("public class OwnedTests { }")]
    [InlineData("namespace App; public class OtherTests { }")]
    public async Task Unsafe_identification_refuses_instead_of_full_suite(string content)
    {
        var edited = FileEdit("OwnedTests.cs", content);
        Assert.Contains("unsafe fixture", await Bind()("changed", null, [edited], default));
        Assert.Empty(commands.Requests);
    }

    [Theory]
    [InlineData("namespace App; public class OwnedTests { public class Nested { [Xunit.Fact] public void Test() { } } }")]
    [InlineData("namespace App; public class OwnedTests { private class Helper { } }")]
    [InlineData("namespace App; public class OwnedTests { public sealed class Helper { } }")]
    [InlineData("namespace App; public class OwnedTests { private enum State { Ready } }")]
    [InlineData("namespace App; public class OwnedTests { private sealed class Helper { [System.Obsolete] public void Work() { } } }")]
    [InlineData("namespace App; public class OwnedTests { private sealed class Helper : object { } }")]
    [InlineData("namespace App; public class OwnedTests { private sealed class Safe { } private sealed class Helper { private delegate void Callback(); } }")]
    [InlineData("namespace App; public class OwnedTests { private sealed partial class Helper { } }")]
    [InlineData("namespace App; partial public class OwnedTests { [Xunit.Fact] public void Test() { } }")]
    public async Task Nested_or_partial_fixture_refuses_quick_check_even_with_a_safe_edit(string content)
    {
        var safe = FileEdit("SafeTests.cs", "namespace App; public class SafeTests { }");
        var edited = FileEdit("OwnedTests.cs", content);
        var reply = await Bind()("changed", null, [safe, edited], default);
        Assert.StartsWith("changed: not run: unsafe class filter", reply);
        Assert.Contains(edited.Path, reply);
        Assert.Empty(commands.Requests);
    }

    [Theory]
    [InlineData("$\"text\"")]
    [InlineData("@\"text\"")]
    [InlineData("\"\"\"class PretendTests {}\"\"\"")]
    public async Task Supported_string_literals_select_the_changed_fixture(string literal)
    {
        var edited = FileEdit("OwnedTests.cs", "namespace App; public class OwnedTests { string x = " + literal + "; }");
        Assert.Contains("passed", await Bind()("changed", null, [edited], default));
        Assert.Equal("FullyQualifiedName~App.OwnedTests.", Assert.Single(commands.Requests).Args.Last());
    }

    [Fact]
    public async Task Mixed_unknown_source_and_configuration_changes_refuse()
    {
        var edited = FileEdit("OwnedTests.cs", "namespace App; public class OwnedTests { }");
        var unknown = FileEdit("Unknown.cs", "class Unknown { }");
        inputs.Tests.Remove(unknown.Path);
        Assert.Contains("not owned", await Bind()("changed", null, [edited, unknown], default));
        var config = FileEdit("Unit.csproj", "<Project />", false);
        Assert.Contains("non-source", await Bind()("changed", null, [edited, config], default));
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Selection_refusals_share_budget_with_normal_checks_and_reject_overrides()
    {
        var check = Bind(1);
        Assert.StartsWith("Denied: filters", await check("changed", "FullyQualifiedName~OwnedTests", [], default));
        Assert.Contains("no files", await check("changed", null, [], default));
        Assert.StartsWith("Denied: no more", await check("build", null, null, default));
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Same_simple_name_uses_namespace_identity_and_ownership_failure_is_bounded()
    {
        var edited = FileEdit("OwnedTests.cs", "namespace App; public class OwnedTests { }");
        FileEdit("Other.cs", "namespace Other; public class OwnedTests { }");
        Assert.Contains("filter=\"FullyQualifiedName~App.OwnedTests.\"", await Bind()("changed", null, [edited], default));
        inputs.Limitation = new string('x', 10000);
        Assert.True((await Bind()("changed", null, [edited], default)).Length < 400);
        Assert.Single(commands.Requests);
    }

    [Fact]
    public async Task Multiple_changed_fixtures_use_a_bounded_or_filter()
    {
        var a = FileEdit("AlphaTests.cs", "namespace App; public class AlphaTests { }");
        var b = FileEdit("BetaTests.cs", "namespace App; public class BetaTests { }");
        Assert.Contains("passed", await Bind()("changed", null, [b, a], default));
        Assert.Equal("FullyQualifiedName~App.AlphaTests.|FullyQualifiedName~App.BetaTests.", commands.Requests.Single().Args.Last());
    }
}
