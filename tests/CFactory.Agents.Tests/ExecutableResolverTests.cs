using CFactory.Core;

namespace CFactory.Agents.Tests;

public class ExecutableResolverTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "cf-resolver-" + Guid.NewGuid().ToString("N"))).FullName;
    private readonly string _originalPath = Environment.GetEnvironmentVariable("PATH") ?? "";

    public ExecutableResolverTests() =>
        Environment.SetEnvironmentVariable("PATH", _dir + Path.PathSeparator + _originalPath);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _originalPath);
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Resolver_wraps_cmd_files()
    {
        if (!OperatingSystem.IsWindows()) return;
        var cmd = Path.Combine(_dir, "cf-fake-tool.cmd");
        File.WriteAllText(cmd, "@echo off");

        var (fileName, prefix) = ExecutableResolver.Resolve("cf-fake-tool");

        Assert.Equal("cmd.exe", fileName);
        Assert.Equal($"/c \"{cmd}\"", prefix);
    }

    [Fact]
    public void Resolver_returns_exe_itself()
    {
        if (!OperatingSystem.IsWindows()) return;
        var exe = Path.Combine(_dir, "cf-fake-tool.exe");
        File.WriteAllText(exe, "not really an exe");

        var (fileName, prefix) = ExecutableResolver.Resolve("cf-fake-tool");

        Assert.Equal(exe, fileName);
        Assert.Equal("", prefix);
    }

    [Fact]
    public void Resolver_leaves_unknown_name_unchanged()
    {
        var (fileName, prefix) = ExecutableResolver.Resolve("no-such-claude");

        Assert.Equal("no-such-claude", fileName);
        Assert.Equal("", prefix);
    }
}
