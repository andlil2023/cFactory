using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;

namespace CFactory.Host.Tests;

public sealed class NestedFixtureTaskDispatchTests
{
    [Fact]
    public Task Task_verification_surfaces_same_file_nested_failure_in_affected_project_scope() =>
        AssertNestedFailureAsync(splitPartial: false, target: "Sample.slnx", scope: "projects");

    [Fact]
    public Task Task_verification_surfaces_nested_failure_in_unchanged_partial_declaration() =>
        AssertNestedFailureAsync(splitPartial: true, target: "Unit.csproj", scope: "configured");

    private static async Task AssertNestedFailureAsync(bool splitPartial, string target, string scope)
    {
        const string project = "Unit.csproj";
        const string changed = "OuterTests.cs";
        var root = Directory.CreateTempSubdirectory("cf-task-nested-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, project), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                    <PackageReference Include="xunit" Version="2.9.3" />
                    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                  </ItemGroup>
                </Project>
                """);
            const string outerFact = "[Xunit.Fact] public void OuterPasses() { }";
            const string nested = """
                public class Nested
                {
                    [Xunit.Fact] public void NestedFails() => Xunit.Assert.Fail("Nested test must reach task verification");
                }
                """;
            if (splitPartial)
            {
                await File.WriteAllTextAsync(Path.Combine(root.FullName, changed),
                    $"namespace App; public partial class OuterTests {{ {outerFact} }}");
                await File.WriteAllTextAsync(Path.Combine(root.FullName, "OuterTests.Other.cs"),
                    $"namespace App; public partial class OuterTests {{ {nested} }}");
            }
            else
            {
                await File.WriteAllTextAsync(Path.Combine(root.FullName, changed),
                    $"namespace App; public class OuterTests {{ {outerFact} {nested} }}");
                await File.WriteAllTextAsync(Path.Combine(root.FullName, target),
                    $"<Solution><Project Path=\"{project}\" /></Solution>");
            }

            var path = root.FullName;
            var run = new Run(1, "pbi:115", "Nested fixture", PbiSnapshot.Create("Surface nested failures"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "repo", RepoPath: path, FinalVerificationEnrolled: true);
            var context = new RunContext(run, path) { Workspace = new(path, path, "branch", "git", "gitfile"), TaskNumber = 1 };
            // Report only the outer file as changed; the other partial declaration is compiled but not edited.
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [[changed]] };
            var commands = new RecordingCommands();
            var services = new FakeAttemptServices();
            var command = new VerifyCommand
            {
                Name = "tests", Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                Args = ["test", target, "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false"]
            };

            var feedback = await new TestImpactCheck(command, workspace, commands).CheckAsync(context, new(1, []), services, default);

            var request = Assert.Single(commands.Tests);
            Assert.Equal(project, request.Args[1]);
            Assert.DoesNotContain("--filter", request.Args);
            Assert.NotNull(feedback);
            Assert.Equal("exit-code", feedback.Reason);
            Assert.Contains("NestedFails", feedback.Details);

            using var evidence = JsonDocument.Parse(Assert.Single(services.Lines, l => l.Kind == "test-impact-evidence").Text);
            var report = evidence.RootElement;
            Assert.Equal(scope, report.GetProperty("scope").GetString());
            Assert.Equal(feedback.Summary, report.GetProperty("error").GetString());
            if (splitPartial)
                Assert.Contains("unchecked partial parts", report.GetProperty("fallbackReason").GetString());
            var results = report.GetProperty("results");
            Assert.Contains(results.EnumerateArray(), r => r.GetProperty("method").GetString() == "App.OuterTests.OuterPasses" &&
                r.GetProperty("outcome").GetString() == "Passed");
            Assert.Contains(results.EnumerateArray(), r => r.GetProperty("method").GetString() == "App.OuterTests+Nested.NestedFails" &&
                r.GetProperty("outcome").GetString() == "Failed");
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class RecordingCommands : ICommandRunner
    {
        private readonly ProcessCommandRunner runner = new();
        public List<CommandRequest> Tests { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            if (request.Args[0] == "test") Tests.Add(request);
            return runner.RunAsync(request, onLine, ct);
        }
    }
}
