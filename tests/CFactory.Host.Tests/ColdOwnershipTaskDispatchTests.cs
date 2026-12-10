using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;

namespace CFactory.Host.Tests;

public sealed class ColdOwnershipTaskDispatchTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cold_dispatch_uses_evaluated_ownership_and_preserves_nested_failures(bool nested)
    {
        var root = Directory.CreateTempSubdirectory("cf-cold-task-");
        try
        {
            void Write(string name, string text)
            {
                var path = Path.Combine(root.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            const string packages = """
                <ItemGroup>
                  <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                  <PackageReference Include="xunit" Version="2.9.3" />
                  <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                </ItemGroup>
                """;
            Write("App.slnx", "<Solution><Project Path=\"Dependency/Dependency.csproj\" /><Project Path=\"Consumer/Consumer.csproj\" /><Project Path=\"Other/Other.csproj\" /></Solution>");
            Write("Dependency/Dependency.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include=\"../Shared/Linked.cs\" Link=\"Linked.cs\" /></ItemGroup></Project>");
            Write("Shared/Linked.cs", "namespace App; public class Linked { }");
            Write("Consumer/Consumer.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>{packages}<ItemGroup><ProjectReference Include=\"../Dependency/Dependency.csproj\" /></ItemGroup></Project>");
            Write("Other/Other.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>{packages}</Project>");
            Write("Consumer/OuterTests.cs", nested
                ? "namespace App; public class OuterTests { [Xunit.Fact] public void OuterPasses() {} public class Nested { [Xunit.Fact] public void NestedFails() => Xunit.Assert.Fail(\"nested failure\"); } }"
                : "namespace App; public class OuterTests { [Xunit.Fact] public void OuterPasses() { _ = new Linked(); } }");
            Write("Other/OtherTests.cs", "namespace Other; public class OtherTests { [Xunit.Fact] public void Works() {} }");
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "Consumer/obj")));
            var run = new Run(1, "pbi:131", "Cold", PbiSnapshot.Create("Cold ownership"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "repo", RepoPath: root.FullName, FinalVerificationEnrolled: true);
            var context = new RunContext(run, root.FullName) { Workspace = new(root.FullName, root.FullName, "branch", "git", "gitfile"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [[nested ? "Consumer/OuterTests.cs" : "Shared/Linked.cs"]] };
            var commands = new RecordingCommands();
            var services = new FakeAttemptServices();
            var command = new VerifyCommand { Name = "tests", Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                Args = ["test", "App.slnx", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"] };
            var feedback = await new TestImpactCheck(command, workspace, commands).CheckAsync(context, new(1, []), services, default);
            Assert.Single(commands.Requests, r => r.Args[0] == "restore");
            var test = Assert.Single(commands.Requests, r => r.Args[0] == "test");
            Assert.Equal("Consumer/Consumer.csproj", test.Args[1].Replace('\\', '/'));
            Assert.DoesNotContain("--filter", test.Args);
            Assert.Equal(nested, feedback is not null);
            using var evidence = JsonDocument.Parse(Assert.Single(services.Lines, l => l.Kind == "test-impact-evidence").Text);
            Assert.Equal("projects", evidence.RootElement.GetProperty("scope").GetString());
            var results = evidence.RootElement.GetProperty("results").EnumerateArray().ToArray();
            Assert.Contains(results, r => r.GetProperty("method").GetString() == "App.OuterTests.OuterPasses" && r.GetProperty("outcome").GetString() == "Passed");
            if (nested)
                Assert.Contains(results, r => r.GetProperty("method").GetString() == "App.OuterTests+Nested.NestedFails" && r.GetProperty("outcome").GetString() == "Failed");
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Later_source_only_task_covers_new_consumer_after_project_edit(bool viaPackageImport, bool alreadyRestored)
    {
        var root = Directory.CreateTempSubdirectory("cf-later-task-");
        try
        {
            void Write(string name, string text)
            {
                var path = Path.Combine(root.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            const string sdk = "<PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>";
            const string tests = """
                <ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" /></ItemGroup>
                """;
            const string reference = "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup>";
            void Project(string name, string items) => Write($"{name}/{name}.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\">{sdk}{items}</Project>");
            Write("App.slnx", "<Solution><Project Path=\"Lib/Lib.csproj\"/><Project Path=\"A/A.csproj\"/><Project Path=\"B/B.csproj\"/></Solution>");
            Project("Lib", "");
            Write("Lib/Product.cs", "namespace Lib; public class Product { public const int Value = 1; }");
            Project("A", tests + reference);
            Project("B", tests);
            foreach (var name in new[] { "A", "B" })
                Write($"{name}/{name}Tests.cs", $"namespace {name}; public class {name}Tests {{ [Xunit.Fact] public void Observed() {{ }} }}");

            // Use an isolated package folder; the outer test build has already restored the fixture's test SDK and adapter.
            var cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            Directory.CreateDirectory(Path.Combine(root.FullName, "feed"));
            Write("NuGet.Config", new System.Xml.Linq.XElement("configuration", new System.Xml.Linq.XElement("packageSources",
                new System.Xml.Linq.XElement("clear"), new System.Xml.Linq.XElement("add", new System.Xml.Linq.XAttribute("key", "fixture"), new System.Xml.Linq.XAttribute("value", "feed")),
                new System.Xml.Linq.XElement("add", new System.Xml.Linq.XAttribute("key", "cached"), new System.Xml.Linq.XAttribute("value", cache)))).ToString());
            using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(root.FullName, "feed/ExtraConsumer.1.0.0.nupkg"), System.IO.Compression.ZipArchiveMode.Create))
            {
                void Entry(string path, string content) { using var writer = new StreamWriter(zip.CreateEntry(path).Open()); writer.Write(content); }
                Entry("ExtraConsumer.nuspec", "<package><metadata><id>ExtraConsumer</id><version>1.0.0</version><authors>fixture</authors><description>Test dependency</description></metadata></package>");
                Entry("build/ExtraConsumer.targets", "<Project>" + reference + "</Project>");
            }
            var commands = new RecordingCommands();
            var run = new Run(1, "fixture", "Successive tasks", PbiSnapshot.Create("ownership"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "repo", RepoPath: root.FullName, FinalVerificationEnrolled: true);
            var context = new RunContext(run, root.FullName) { Workspace = new(root.FullName, root.FullName, "branch", "git", "gitfile"), TaskNumber = 1 };
            var check = new TestImpactCheck(new VerifyCommand { Name = "tests", Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                Args = ["test", "App.slnx", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"],
                Env = new() { ["NUGET_PACKAGES"] = Path.Combine(root.FullName, "packages") } },
                new FakeWorkspaceProvider { ChangedFiles = [["Lib/Product.cs"]] }, commands);
            Assert.Null(await check.CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            var restore = Assert.Single(commands.Requests, r => r.Args[0] == "restore");
            Assert.Equal("A/A.csproj", Assert.Single(commands.Requests, r => r.Args[0] == "test").Args[1].Replace('\\', '/'));

            // The project edit belongs to an intervening commit. Only the source edit is in the next task's diff.
            Project("B", tests + (viaPackageImport ? "<ItemGroup><PackageReference Include=\"ExtraConsumer\" Version=\"1.0.0\" /></ItemGroup>" : reference));
            Write("B/BTests.cs", "namespace B; public class BTests { [Xunit.Fact] public void Observed() => Xunit.Assert.True(Lib.Product.Value > 0); }");
            Write("Lib/Product.cs", "namespace Lib; public class Product { public const int Value = 2; }");
            // Positive control: same package and project bytes, but a real solution restore already regenerated the import.
            if (alreadyRestored)
            {
                var refreshed = await commands.RunAsync(restore, _ => Task.CompletedTask, default);
                Assert.False(refreshed.TimedOut);
                Assert.Equal(0, refreshed.ExitCode);
            }
            context.TaskNumber = 2;
            context.TaskTestEvidence.Clear();
            commands.Requests.Clear();
            var services = new FakeAttemptServices();
            Assert.Null(await check.CheckAsync(context, new(1, []), services, default));
            Assert.DoesNotContain(commands.Requests, r => r.Args[0] == "restore");
            if (viaPackageImport && !alreadyRestored)
            {
                var test = Assert.Single(commands.Requests, r => r.Args[0] == "test");
                Assert.Equal("App.slnx", test.Args[1]);
                Assert.DoesNotContain("--filter", test.Args);
                var evidence = Assert.Single(context.TaskTestEvidence);
                Assert.Contains("freshness", evidence.FallbackReason);
                using var prep = JsonDocument.Parse(Assert.Single(services.Lines, l => l.Kind == "test-impact-ownership-preparation").Text);
                Assert.Equal("not-attempted", prep.RootElement.GetProperty("outcome").GetString());
                Assert.Equal("restore-input-freshness-unverified", prep.RootElement.GetProperty("reason").GetString());
            }
            var observed = Assert.Single(context.TaskTestEvidence).Results.Where(r => r.Outcome == SelectedTestOutcome.Passed).Select(r => r.Method).ToArray();
            var dispatched = commands.Requests.Where(r => r.Args[0] == "test").Select(r => r.Args[1]).ToArray();
            Assert.Contains("A.ATests.Observed", observed);
            Assert.True(observed.Contains("B.BTests.Observed"), $"Later task dispatched [{string.Join(", ", dispatched)}]; no passing result for newly affected B.BTests.Observed.");
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Cold_solution_context_dependent_inputs_keep_configured_scope_unfiltered()
    {
        var root = Directory.CreateTempSubdirectory("cf-cold-context-");
        try
        {
            void Write(string name, string text)
            {
                var path = Path.Combine(root.FullName, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            Write("App.slnx", "<Solution><Project Path=\"Consumer/Consumer.csproj\" /></Solution>");
            Write("Consumer/Consumer.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                    <PackageReference Include="xunit" Version="2.9.3" />
                    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                    <Compile Include="../Shared/ContextTests.cs" Condition="'$(SolutionName)' == 'App'" />
                  </ItemGroup>
                </Project>
                """);
            Write("Consumer/OuterTests.cs", "namespace App; public class OuterTests { public static bool Helper() => false; [Xunit.Fact] public void OuterPasses() {} }");
            Write("Shared/ContextTests.cs", "namespace App; public class ContextTests { [Xunit.Fact] public void ContextFails() => Xunit.Assert.True(OuterTests.Helper()); }");
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "Consumer/obj")));
            var run = new Run(1, "pbi:131", "Cold", PbiSnapshot.Create("Cold ownership"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "repo", RepoPath: root.FullName, FinalVerificationEnrolled: true);
            var context = new RunContext(run, root.FullName) { Workspace = new(root.FullName, root.FullName, "branch", "git", "gitfile"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [["Consumer/OuterTests.cs"]] };
            var commands = new RecordingCommands();
            var services = new FakeAttemptServices();
            var command = new VerifyCommand { Name = "tests", Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                Args = ["test", "App.slnx", "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"] };
            var feedback = await new TestImpactCheck(command, workspace, commands).CheckAsync(context, new(1, []), services, default);
            Assert.Single(commands.Requests, r => r.Args[0] == "restore");
            var test = Assert.Single(commands.Requests, r => r.Args[0] == "test");
            Assert.Equal("App.slnx", test.Args[1]);
            Assert.DoesNotContain("--filter", test.Args);
            Assert.NotNull(feedback);
            using var evidence = JsonDocument.Parse(Assert.Single(services.Lines, l => l.Kind == "test-impact-evidence").Text);
            Assert.Equal("configured", evidence.RootElement.GetProperty("scope").GetString());
            var results = evidence.RootElement.GetProperty("results").EnumerateArray().ToArray();
            Assert.Contains(results, r => r.GetProperty("method").GetString() == "App.OuterTests.OuterPasses" && r.GetProperty("outcome").GetString() == "Passed");
            Assert.Contains(results, r => r.GetProperty("method").GetString() == "App.ContextTests.ContextFails" && r.GetProperty("outcome").GetString() == "Failed");
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class RecordingCommands : ICommandRunner
    {
        private readonly ProcessCommandRunner runner = new();
        public List<CommandRequest> Requests { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Requests.Add(request);
            return runner.RunAsync(request, onLine, ct);
        }
    }
}
