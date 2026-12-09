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

    [Theory]
    [InlineData(false, "App.Tests.csproj")]
    [InlineData(true, "App.slnx")]
    public async Task Unsafe_owned_input_dispatches_its_project_instead_of_solution(bool unknown, string expected)
    {
        using var f = new Fixture();
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "App.slnx"] };
        var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: f.Root.FullName, FinalVerificationEnrolled: true), f.Root.FullName)
            { Workspace = new(f.Root.FullName, f.Root.FullName, "branch", f.Root.FullName, "gitdir: fake"), TaskNumber = 1 };
        var runner = new VerificationRunner();
        var workspace = new FakeWorkspaceProvider { ChangedFiles = [unknown ? ["src/Qa/FixtureCases.cs", "unowned.cs"] : ["src/Qa/FixtureCases.cs"]] };
        Assert.Null(await new TestImpactCheck(command, workspace, runner, new EvaluatedTestInputResolver(f)).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
        Assert.Equal(expected, Assert.Single(runner.Calls).Args[1]);
        Assert.DoesNotContain("--filter", runner.Calls[0].Args);
        Assert.Equal("App.slnx", command.Args[1]);
    }

    [Theory]
    [InlineData("mixed", "App.Tests.csproj,Consumer.csproj,Linked.csproj,Safe.csproj")]
    [InlineData("production", "App.Tests.csproj,Consumer.csproj")]
    [InlineData("compiled-markdown", "App.Tests.csproj,Linked.csproj,Unrelated.csproj")]
    [InlineData("unowned", "App.slnx")]
    [InlineData("docs", "App.slnx")]
    [InlineData("evaluation-failed", "App.slnx")]
    [InlineData("solution-context", "App.slnx")]
    [InlineData("missing", "App.Tests.csproj,Linked.csproj")]
    [InlineData("Failed", "App.Tests.csproj,Linked.csproj")]
    [InlineData("NotExecuted", "App.Tests.csproj,Linked.csproj")]
    [InlineData("mutated", "App.Tests.csproj,Linked.csproj")]
    public async Task Solution_dispatch_preserves_scope_and_reports_actual_project_results(string scenario, string expected)
    {
        using var f = new Fixture();
        f.AddProjects();
        if (scenario == "solution-context") File.WriteAllText(Path.Combine(f.Root.FullName, "Linked.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup Condition=\"'$(SolutionName)' == 'App'\"><DefineConstants>IN_SOLUTION</DefineConstants></PropertyGroup></Project>");
        if (scenario == "evaluation-failed") f.Fault = "json";
        const string unsafeFile = "src/Qa/FixtureCases.cs";
        string[] changed = scenario switch
        {
            "mixed" => [unsafeFile, "SafeTests.cs", "lib/Product.cs"], "production" => ["lib/Product.cs"],
            "unowned" => [unsafeFile, "missing.cs"], "docs" => ["Notes.md"], "compiled-markdown" => [unsafeFile, "Compiled.md"], _ => [unsafeFile]
        };
        var ws = new FakeWorkspaceProvider { ChangedFiles = [changed], Snapshots = scenario == "mutated" ? ["a", "a", "b"] : ["a"] };
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "App.slnx", "-c", "Release"], Env = new() { ["CF_FIXTURE"] = "keep" } };
        var ctx = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: f.Root.FullName, FinalVerificationEnrolled: true), f.Root.FullName)
            { Workspace = new(f.Root.FullName, f.Root.FullName, "branch", f.Root.FullName, "gitdir: fake"), TaskNumber = 1 };
        var runner = new VerificationRunner(scenario is "Failed" or "missing" or "NotExecuted" ? scenario : null);
        var output = new FakeAttemptServices();
        var check = new TestImpactCheck(command, ws, runner, new EvaluatedTestInputResolver(f));
        var failed = scenario is "missing" or "mutated" or "Failed";
        if (scenario is "missing" or "mutated") await Assert.ThrowsAsync<StepFailedException>(() => check.CheckAsync(ctx, new(1, []), output, default));
        else Assert.Equal(failed, await check.CheckAsync(ctx, new(1, []), output, default) is not null);
        Assert.Equal(!failed, ctx.TaskTestEvidence.Count == 1);
        var targets = expected.Split(',');
        Assert.Equal(targets, runner.Calls.Select(r => r.Args[1]));
        Assert.Equal(new[] { "test", "App.slnx", "-c", "Release" }, command.Args);
        foreach (var call in runner.Calls)
        {
            Assert.Equal(new[] { "-c", "Release" }, call.Args.Skip(2).Take(2));
            Assert.Equal("keep", call.Env!["CF_FIXTURE"]);
            Assert.Equal(call.Args[1] == "Safe.csproj", call.Args.Contains("--filter"));
            if (call.Args[1] == "Safe.csproj") Assert.Contains("FullyQualifiedName~.SafeTests.", call.Args);
        }
        using var input = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-input").Text);
        using var result = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
        var scope = expected == "App.slnx" ? "configured" : "projects";
        Assert.Equal(scope, input.RootElement.GetProperty("scope").GetString());
        Assert.Equal(scope, result.RootElement.GetProperty("scope").GetString());
        if (scope == "projects")
        {
            Assert.False(string.IsNullOrEmpty(input.RootElement.GetProperty("fallbackReason").GetString()));
            Assert.Equal(targets, input.RootElement.GetProperty("targets").EnumerateArray().Select(e => e.GetString()));
            var invocations = result.RootElement.GetProperty("invocations").EnumerateArray().ToArray();
            Assert.Equal(targets, invocations.Select(e => e.GetProperty("target").GetString()));
            Assert.Equal(scenario == "missing" ? 0 : 1, invocations[^1].GetProperty("results").GetArrayLength());
            Assert.Equal(failed, invocations[^1].TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String);
        }
    }

    [Theory]
    [InlineData("start")]
    [InlineData("exit")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    [InlineData("json")]
    [InlineData("identity")]
    [InlineData("unrestored-tests")]
    [InlineData("success")]
    [InlineData("null-compile")]
    [InlineData("null-reference")]
    [InlineData("ref-props")]
    [InlineData("fallback-failed")]
    public async Task Cold_preparation_never_substitutes_for_configured_verification(string scenario)
    {
        using var f = new Fixture { Fault = "unrestored-tests" };
        using var cancellation = new CancellationTokenSource();
        var runner = new ColdRunner(f, scenario, cancellation);
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "App.slnx", "-c", "Release", "-f", "net10.0"],
            Env = new() { ["CF_CONTEXT"] = "%PATH%" } };
        var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC3"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: f.Root.FullName, FinalVerificationEnrolled: true), f.Root.FullName)
            { Workspace = new(f.Root.FullName, f.Root.FullName, "branch", f.Root.FullName, "gitdir: fake"), TaskNumber = 1 };
        var output = new FakeAttemptServices();
        if (scenario == "success") runner.OnTest = () => Assert.Single(output.Lines, l => l.Kind == "test-impact-ownership-preparation");
        var check = new TestImpactCheck(command, new FakeWorkspaceProvider { ChangedFiles = [scenario == "success" ? ["lib/Product.cs"] : scenario == "fallback-failed" ? ["unowned.cs"] : ["ConsumerTests.cs"]] }, runner);
        if (scenario == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.CheckAsync(context, new(1, []), output, cancellation.Token));
            Assert.Empty(runner.Tests);
            using var interrupted = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-ownership-preparation").Text);
            Assert.Equal("interrupted", interrupted.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("cancelled", interrupted.RootElement.GetProperty("reason").GetString());
            Assert.True(interrupted.RootElement.GetProperty("elapsedSeconds").GetDouble() > 0);
            return;
        }
        var feedback = await check.CheckAsync(context, new(1, []), output, default);
        using var preparationOutput = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-ownership-preparation").Text);
        var expectedOutcome = scenario is "success" or "fallback-failed" ? "successful" : scenario is "start" or "exit" or "timeout" ? "failed" : "inconclusive";
        var expectedPreparationReason = scenario switch { "start" => "restore-unavailable", "exit" => "restore-failed", "timeout" => "restore-timeout", "success" or "fallback-failed" => "evaluated", _ => "unusable-evaluation" };
        Assert.Equal(expectedOutcome, preparationOutput.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(expectedPreparationReason, preparationOutput.RootElement.GetProperty("reason").GetString());
        Assert.True(preparationOutput.RootElement.GetProperty("elapsedSeconds").GetDouble() > 0);
        if (scenario == "success") Assert.True(preparationOutput.RootElement.GetProperty("elapsedSeconds").GetDouble() >= 0.1);
        using var evidence = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
        Assert.Equal(scenario == "success" ? "projects" : "configured", evidence.RootElement.GetProperty("scope").GetString());
        Assert.Equal(scenario == "fallback-failed", evidence.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String);
        Assert.Equal(scenario == "fallback-failed", feedback is not null);
        Assert.Equal(1, runner.Restores);
        var restore = Assert.Single(runner.Preparations);
        Assert.Equal(command.Command, restore.FileName);
        Assert.Equal(f.Root.FullName, restore.WorkingDirectory);
        Assert.Equal(Environment.ExpandEnvironmentVariables("%PATH%"), restore.Env!["CF_CONTEXT"]);
        Assert.Equal(new[] { "restore", "App.slnx", "-p:Configuration=Release", "-p:TargetFramework=net10.0" }, restore.Args);
        Assert.All(f.Calls, request =>
        {
            Assert.Equal(command.Command, request.FileName);
            Assert.Equal(f.Root.FullName, request.WorkingDirectory);
            Assert.Equal(Environment.ExpandEnvironmentVariables("%PATH%"), request.Env!["CF_CONTEXT"]);
            Assert.Contains("-p:Configuration=Release", request.Args);
            Assert.Contains("-p:TargetFramework=net10.0", request.Args);
        });
        if (scenario is "success" or "fallback-failed") Assert.True(f.Calls.Count >= 3);
        var test = Assert.Single(runner.Tests);
        Assert.Equal(scenario == "success" ? "App.Tests.csproj" : "App.slnx", test.Args[1]);
        Assert.DoesNotContain("--filter", test.Args);
        using var input = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-input").Text);
        var reason = input.RootElement.GetProperty("fallbackReason").GetString()!;
        Assert.False(string.IsNullOrEmpty(reason));
        Assert.Equal(reason, evidence.RootElement.GetProperty("fallbackReason").GetString());
        if (scenario == "success")
        {
            Assert.Equal("projects", input.RootElement.GetProperty("scope").GetString());
            Assert.Single(context.TaskTestEvidence);
            return;
        }
        var expectedReason = scenario switch
        {
            "start" => "could not start",
            "exit" => "failed",
            "timeout" => "timed out",
            "fallback-failed" => "unknown",
            _ => "inconclusive"
        };
        Assert.Contains(expectedReason, reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(scenario == "fallback-failed" ? 0 : 1, context.TaskTestEvidence.Count);
    }

    [Theory]
    [InlineData("warm")]
    [InlineData("no-restore")]
    [InlineData("custom")]
    [InlineData("nonrecoverable")]
    [InlineData("injected")]
    public async Task Preparation_is_opted_in_only_for_supported_cold_production_resolution(string scenario)
    {
        using var f = new Fixture { Fault = scenario == "warm" ? null : scenario == "nonrecoverable" ? "json" : "unrestored-tests" };
        var args = new List<string> { "test", "App.slnx" };
        if (scenario == "no-restore") args.Add("--no-restore");
        if (scenario == "custom") args.AddRange(["--filter", "Name~Example"]);
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = args };
        var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC8"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: f.Root.FullName, FinalVerificationEnrolled: true), f.Root.FullName)
            { Workspace = new(f.Root.FullName, f.Root.FullName, "branch", f.Root.FullName, "gitdir: fake"), TaskNumber = 1 };
        var runner = new ColdRunner(f, scenario);
        var check = new TestImpactCheck(command, new FakeWorkspaceProvider { ChangedFiles = [["unowned.cs"]] }, runner,
            scenario == "injected" ? new EvaluatedTestInputResolver(f) : null);
        var output = new FakeAttemptServices();
        Assert.Null(await check.CheckAsync(context, new(1, []), output, default));
        using var preparation = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-ownership-preparation").Text);
        Assert.Equal("not-attempted", preparation.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(scenario switch { "custom" => "custom-command", "injected" => "injected-resolver", "no-restore" => "unsupported-command", _ => "imports-available-or-unrecoverable" }, preparation.RootElement.GetProperty("reason").GetString());
        Assert.Equal  (0d, preparation.RootElement.GetProperty("elapsedSeconds").GetDouble());
        using var evidence = JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
        Assert.Equal("configured", evidence.RootElement.GetProperty("scope").GetString());
        Assert.False(evidence.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String);
        Assert.Equal(0, runner.Restores);
        var request = Assert.Single(runner.Tests);
        Assert.Equal("App.slnx", request.Args[1]);
        if (scenario == "no-restore") Assert.Contains("--no-restore", request.Args);
        if (scenario == "custom") Assert.Equal(args, request.Args);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Warm_dispatch_respects_worktree_provenance_without_preparation(bool reopened, bool fallbackFails)
    {
        using var f = new Fixture();
        var run = new Run(1, "fixture", "warm", PbiSnapshot.Create("warm"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: f.Root.FullName,
            WorktreePath: reopened ? f.Root.FullName : null, FinalVerificationEnrolled: true);
        var context = new RunContext(run, f.Root.FullName) { TaskNumber = 2,
            Workspace = new(f.Root.FullName, f.Root.FullName, "branch", f.Root.FullName, "gitdir: fake") };
        var runner = new ColdRunner(f, fallbackFails ? "fallback-failed" : "warm");
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "App.slnx", "--no-restore"] };
        var check = new TestImpactCheck(command, new FakeWorkspaceProvider { ChangedFiles = [["ConsumerTests.cs"]] }, runner);
        var feedback = await check.CheckAsync(context, new(1, []), new FakeAttemptServices(), default);
        Assert.Equal(fallbackFails, feedback is not null);
        Assert.Equal(0, runner.Restores);
        var dispatched = Assert.Single(runner.Tests);
        Assert.Contains("--no-restore", dispatched.Args);
        Assert.Equal(!reopened, dispatched.Args.Contains("--filter"));
        if (reopened) Assert.Equal("App.slnx", dispatched.Args[1]);
    }

    private sealed class ColdRunner(Fixture fixture, string scenario, CancellationTokenSource? cancellation = null) : ICommandRunner
    {
        public int Restores { get; private set; }
        public List<CommandRequest> Preparations { get; } = [];
        public List<CommandRequest> Tests { get; } = [];
        public Action? OnTest { get; set; }
        private bool delayedEvaluation;
        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            if (request.Args[0] == "msbuild")
            {
                if (scenario == "success" && Restores > 0 && !delayedEvaluation)
                {
                    delayedEvaluation = true;
                    await Task.Delay(150, ct);
                }
                return await fixture.RunAsync(request, onLine, ct);
            }
            if (request.Args[0] == "restore")
            {
                Restores++;
                Preparations.Add(request);
                if (scenario == "start") throw new CommandStartException("unavailable");
                if (scenario == "cancel") { cancellation!.Cancel(); ct.ThrowIfCancellationRequested(); }
                fixture.Fault = scenario is "json" or "identity" or "unrestored-tests" or "null-compile" or "null-reference" or "ref-props" ? scenario : null;
                return new(scenario == "exit" ? 1 : 0, scenario == "timeout", TimeSpan.FromSeconds(1));
            }
            OnTest?.Invoke();
            Tests.Add(request);
            var args = request.Args.ToList();
            var failed = scenario == "fallback-failed";
            if (args.Contains("--results-directory"))
                File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "task.trx"),
                    SelectedTestExecutionTests.Trx([("App.Tests.ConsumerTests.Works", failed ? "Failed" : "Passed")]));
            return new(failed ? 1 : 0, false, TimeSpan.FromSeconds(1));
        }
    }

    private sealed class VerificationRunner(string? lastOutcome = null) : ICommandRunner
    {
        public List<CommandRequest> Calls { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Calls.Add(request);
            var args = request.Args.ToList();
            var outcome = args[1] == "Linked.csproj" ? lastOutcome ?? "Passed" : "Passed";
            if (outcome != "missing") File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "task.trx"),
                SelectedTestExecutionTests.Trx([(args[1] == "Safe.csproj" ? "App.Tests.SafeTests.Works" : "App.Tests.ConsumerTests.Works", outcome)]));
            return Task.FromResult(new CommandResult(outcome == "Failed" ? 1 : 0, false, TimeSpan.FromSeconds(1)));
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
