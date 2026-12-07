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
            var test = Path.GetFileName(project) == "App.Tests.csproj";
            var compile = test ? new[] { "ConsumerTests.cs", "src/Qa/FixtureCases.cs" }.Concat(LinkProduct ? ["lib/Product.cs"] : []).ToArray() : ["lib/Product.cs", "src/Qa/FixtureCases.cs"];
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
                    Compile = compile.Select(p => new { FullPath = Fault == "outside" ? Path.GetFullPath(Path.Combine(Root.FullName, "../escape.cs")) : Path.Combine(Root.FullName, p) }),
                    ProjectReference = test ? new[] { new
                    {
                        FullPath = Path.Combine(Root.FullName, "lib/App.csproj"),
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
        Assert.Empty(ownership.ProductionFiles);
        Assert.Empty(ownership.TestFiles);
        var decision = TaskTestSelection.Evaluate(f.Root.FullName, "App.Tests.csproj", ["lib/Product.cs", "ConsumerTests.cs"], ownership);
        Assert.Empty(decision.Classes);
        Assert.Contains(ownership.Limitation, decision.FallbackReason);
    }

    [Fact]
    public async Task Ownership_failure_is_reported_by_the_real_check_and_review_not_just_the_resolver()
    {
        using var f = new Fixture { Fault = "json" };
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "App.Tests.csproj"] };
        var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: f.Root.FullName, FinalVerificationEnrolled: true), f.Root.FullName)
            { Workspace = new(f.Root.FullName, f.Root.FullName, "branch", f.Root.FullName, "gitdir: fake"), TaskNumber = 1 };
        var runner = new VerificationRunner();
        var output = new FakeAttemptServices();
        var workspace = new FakeWorkspaceProvider { ChangedFiles = [["ConsumerTests.cs"]] };
        Assert.Null(await new TestImpactCheck(command, workspace, runner, new EvaluatedTestInputResolver(f)).CheckAsync(context, new(1, []), output, default));
        Assert.DoesNotContain("--filter", Assert.Single(runner.Calls).Args);
        Assert.Contains("ownership", Assert.Single(context.TaskTestEvidence).FallbackReason);
        using var durable = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
        Assert.Contains("ownership", durable.RootElement.GetProperty("fallbackReason").GetString());
        var store = new InMemoryRunStore();
        await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", f.Root.FullName);
        var services = new ReviewServices();
        Assert.Null(await new ReviewCheck(store, workspace, []).CheckAsync(context, new(1, []), services, default));
        Assert.Contains("Could not establish evaluated compile-input ownership", services.Prompt);
    }

    private sealed class VerificationRunner : ICommandRunner
    {
        public List<CommandRequest> Calls { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Calls.Add(request);
            var args = request.Args.ToList();
            File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "task.trx"),
                SelectedTestExecutionTests.Trx([("App.Tests.ConsumerTests.Works", "Passed")]));
            return Task.FromResult(new CommandResult(0, false, TimeSpan.FromSeconds(1)));
        }
    }

    private sealed class ReviewServices : IAttemptServices
    {
        public string Prompt { get; private set; } = "";
        public Task WriteAsync(string kind, string text) => Task.CompletedTask;
        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt, IReadOnlyList<string> notes, CancellationToken ct)
        {
            Prompt = prompt;
            return Task.FromResult(new CheckAgentRun(1, "{\"summary\":\"fine\",\"findings\":[]}", []));
        }
    }
}
