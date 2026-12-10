using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class EvaluatedTestInputResolverTests
{
    private sealed class Fixture : ICommandRunner, IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("cf-inputs-");
        public List<CommandRequest> Calls { get; } = [];
        public bool LinkProduct { get; set; }
        public string? Fault { get; set; }
        public bool MultiProject { get; set; }
        public void AddProjects()
        {
            MultiProject = true;
            foreach (var name in new[] { "Linked", "Safe", "Consumer", "Unrelated" }) Write(name + ".csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("SafeTests.cs", "namespace App.Tests; class SafeTests { }");
            Write("Compiled.md", "namespace App.Tests; class Extra { }");
            Write("Notes.md", "notes");
            Write("App.slnx", "<Solution>" + string.Concat(new[] { "App.Tests", "lib/App", "Linked", "Safe", "Consumer", "Unrelated" }.Select(p => $"<Project Path=\"{p}.csproj\" />")) + "</Solution>");
        }
        public Fixture()
        {
            Write("App.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("lib/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            Write("lib/Product.cs", "partial class Product(int value) { int[] x = [value]; }");
            Write("src/Qa/FixtureCases.cs", "partial class FixtureCases { }");
            Write("ConsumerTests.cs", "namespace App.Tests; class ConsumerTests { }");
            Write("App.slnx", "<Solution><Project Path=\"App.Tests.csproj\" /><Project Path=\"lib/App.csproj\" /></Solution>");
        }
        private void Write(string path, string value)
        {
            var full = Path.Combine(Root.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, value);
        }
        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Calls.Add(request);
            Assert.Equal("msbuild", request.Args[0]);
            Assert.DoesNotContain("-restore", request.Args);
            Assert.DoesNotContain("--filter", request.Args);
            var project = request.Args[1];
            var name = Path.GetFileNameWithoutExtension(project);
            var test = name != "App";
            var compile = test ? new[] { "ConsumerTests.cs", "src/Qa/FixtureCases.cs" }.Concat(LinkProduct ? ["lib/Product.cs"] : []).ToArray() : ["lib/Product.cs", "src/Qa/FixtureCases.cs"];
            if (MultiProject) compile = name switch
            {
                "Linked" => ["src/Qa/FixtureCases.cs"], "Safe" => ["SafeTests.cs"], "Unrelated" => ["Compiled.md"],
                "Consumer" => [], "App" => ["lib/Product.cs"], _ => compile
            };
            var properties = new Dictionary<string, string>
            {
                ["MSBuildProjectFullPath"] = Fault == "identity" ? Path.Combine(Root.FullName, "wrong.csproj") : project,
                ["IsTestProject"] = test ? "true" : "",
                ["IsTestingPlatformApplication"] = "",
                ["TargetFramework"] = "net10.0",
                ["TargetFrameworks"] = Fault == "multi" ? "net9.0;net10.0" : ""
            };
            var json = JsonSerializer.Serialize(new
            {
                Properties = properties,
                Items = new
                {
                    Compile = compile.Select(p => new { FullPath = Fault == "null-compile" ? null : Fault == "outside" ? Path.GetFullPath(Path.Combine(Root.FullName, "../escape.cs")) : Path.Combine(Root.FullName, p) }),
                    ProjectReference = (name == "App.Tests" || name == "Consumer") ? new[] { new
                    {
                        FullPath = Fault == "null-reference" ? null : Path.Combine(Root.FullName, "lib/App.csproj"),
                        AdditionalProperties = Fault == "ref-props" ? "Configuration=Other" : "",
                        GlobalPropertiesToRemove = ";WebPublishProfileFile"
                    } } : [],
                    PackageReference = test ? [] : new[] { new { Identity = Fault == "unrestored-tests" ? "Microsoft.NET.Test.Sdk" : "Microsoft.TestPlatform.TranslationLayer" } }
                }
            });
            await onLine(Fault == "json" ? "not json" : Fault == "size" ? new string('x', 2_000_001) : json);
            return new(Fault == "exit" ? 1 : 0, Fault == "timeout", TimeSpan.FromMilliseconds(1));
        }
        public void Dispose() => Root.Delete(true);
    }

    [Theory]
    [InlineData("App.Tests.csproj")]
    [InlineData("App.slnx")]
    public async Task Evaluated_linked_inputs_override_production_ownership_and_recompute_each_pass(string target)
    {
        using var f = new Fixture();
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", target, "-c", "Release"], Env = new() { ["CF_INPUT_TEST"] = "value" } };
        var resolver = new EvaluatedTestInputResolver(f);
        var first = await resolver.ResolveAsync(f.Root.FullName, command, default);
        Assert.Null(first.Limitation);
        Assert.False(first.MissingTestImports);
        Assert.Contains("lib/Product.cs", first.ProductionFiles);
        Assert.Contains("src/Qa/FixtureCases.cs", first.TestFiles);
        Assert.DoesNotContain("src/Qa/FixtureCases.cs", first.ProductionFiles);
        Assert.Equal(2, f.Calls.Count);
        Assert.All(f.Calls, r => { Assert.Contains("-p:Configuration=Release", r.Args); Assert.Equal("value", r.Env!["CF_INPUT_TEST"]); });
        f.LinkProduct = true;
        var second = await resolver.ResolveAsync(f.Root.FullName, command, default);
        Assert.Null(second.Limitation);
        Assert.Contains("lib/Product.cs", second.TestFiles);
        Assert.DoesNotContain("lib/Product.cs", second.ProductionFiles);
        Assert.Equal(4, f.Calls.Count);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("multi")]
    [InlineData("outside")]
    [InlineData("json")]
    [InlineData("size")]
    [InlineData("exit")]
    [InlineData("timeout")]
    [InlineData("unrestored-tests")]
    [InlineData("ref-props")]
    [InlineData("custom-target")]
    [InlineData("custom-import")]
    public async Task Incomplete_or_untrusted_ownership_never_exempts_source(string fault)
    {
        using var f = new Fixture { Fault = fault };
        if (fault == "custom-target")
            File.WriteAllText(Path.Combine(f.Root.FullName, "App.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><Target Name=\"AddSources\" BeforeTargets=\"Compile\"><ItemGroup><Compile Include=\"lib/Product.cs\" /></ItemGroup></Target></Project>");
        if (fault == "custom-import")
            File.WriteAllText(Path.Combine(f.Root.FullName, "Directory.Build.props"), "<Project><Import Project=\"extra.props\" /></Project>");
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "App.Tests.csproj"] };
        var ownership = await new EvaluatedTestInputResolver(f).ResolveAsync(f.Root.FullName, command, default);
        Assert.NotNull(ownership.Limitation);
        Assert.Equal(fault == "unrestored-tests", ownership.MissingTestImports);
        Assert.Null(ownership.Projects);
        Assert.Empty(ownership.ProductionFiles);
        Assert.Empty(ownership.TestFiles);
        var decision = TaskTestSelection.Evaluate(f.Root.FullName, "App.Tests.csproj", ["lib/Product.cs", "ConsumerTests.cs"], ownership);
        Assert.Empty(decision.Classes);
        Assert.Contains(ownership.Limitation, decision.FallbackReason);
    }
}
