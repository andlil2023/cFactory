using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CFactory.Agents;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;

namespace CFactory.Host.Tests;

public sealed class ChangedTestQuickCheckDispatchTests
{
    [Fact]
    public async Task Internal_provenance_round_trips_but_malformed_metadata_never_reaches_callback()
    {
        var calls = 0;
        TrackedQuickCheck tracked = (name, filter, changes, ct) =>
        {
            calls++;
            Assert.Equal("changed", name);
            Assert.Null(filter);
            Assert.Equal("OwnedTests.cs", Assert.Single(changes!).Path);
            return Task.FromResult("selected");
        };
        var valid = JsonSerializer.Serialize(new { type = "check", text = "changed", changes = new[] {
            new { path = "OwnedTests.cs", original = (string?)null, current = new string('a', 64) } } });
        using var message = JsonDocument.Parse(valid);
        var result = await PiAgentRunner.DispatchQuickCheckAsync(message.RootElement,
            (_, _, _) => throw new Exception("Legacy callback must not run"), _ => Task.CompletedTask, default, tracked);
        Assert.Contains("selected", result);
        string[] invalid = [
            "{\"type\":\"check\",\"text\":\"changed\",\"changes\":{}}",
            "{\"type\":\"check\",\"text\":\"changed\",\"changes\":[{\"path\":\"x\",\"current\":\"bad\",\"original\":null}]}",
            "{\"type\":\"check\",\"text\":\"changed\",\"changes\":[],\"changes\":[]}",
            "{\"type\":\"check\",\"text\":\"changed\",\"project\":\"Other.csproj\"}"
        ];
        foreach (var json in invalid)
        {
            using var bad = JsonDocument.Parse(json);
            Assert.Contains("Denied", await PiAgentRunner.DispatchQuickCheckAsync(bad.RootElement,
                (_, _, _) => throw new Exception("No legacy callback"), _ => Task.CompletedTask, default, tracked));
        }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Real_adapter_evaluates_ownership_and_runs_changed_test_without_failing_sentinel()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-quick-real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Unit.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
                    <PackageReference Include="xunit" Version="2.9.3" />
                    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
                  </ItemGroup>
                </Project>
                """);
            const string source = "namespace App; public class OwnedTests { [Xunit.Fact] public void Changed() { Xunit.Assert.True(true); } }";
            await File.WriteAllTextAsync(Path.Combine(root, "OwnedTests.cs"), source);
            await File.WriteAllTextAsync(Path.Combine(root, "SentinelTests.cs"),
                "namespace App; public class SentinelTests { [Xunit.Fact] public void Unchanged() { Xunit.Assert.Fail(\"Sentinel must not execute\"); } }");
            var commands = new RecordingCommands();
            var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck>
            {
                ["build"] = new("Unit.csproj"), ["changed"] = new("Unit.csproj", "changed-tests")
            }, new FakeWorkspaceProvider(), commands);
            var tracked = checks.BindTracked(new("repo", root, "branch", "git", "gitfile"));
            Assert.Contains("passed", await tracked("build", null, null, default));
            var payload = JsonSerializer.Serialize(new { type = "check", text = "changed", changes = new[] {
                new { path = "OwnedTests.cs", original = (string?)null, current = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))) } } });
            using var message = JsonDocument.Parse(payload);
            var reply = await PiAgentRunner.DispatchQuickCheckAsync(message.RootElement,
                (_, _, _) => throw new Exception("Missing tracked dispatch"), _ => Task.CompletedTask, default, tracked);
            Assert.Contains("passed", reply);
            var test = Assert.Single(commands.Requests, r => r.Args[0] == "test");
            Assert.Equal("FullyQualifiedName~App.OwnedTests.", test.Args.Last());
            Assert.All(commands.Requests, r => Assert.True(r.RequireDirectExecutable));
            Assert.Contains(commands.Lines, line => line.Contains("Passed:") && line.Contains("1"));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class RecordingCommands : ICommandRunner
    {
        private readonly ProcessCommandRunner runner = new();
        public List<CommandRequest> Requests { get; } = [];
        public List<string> Lines { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Requests.Add(request);
            return runner.RunAsync(request, line => { Lines.Add(line); return onLine(line); }, ct);
        }
    }
}
