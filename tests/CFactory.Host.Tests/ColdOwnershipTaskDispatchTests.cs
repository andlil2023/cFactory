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
