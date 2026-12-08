using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Host.Tests;

/// <summary>A fact that is reported as skipped, with a reason, when no PowerShell executable is on PATH.</summary>
public sealed class PowerShellFactAttribute : FactAttribute
{
    public PowerShellFactAttribute()
    {
        if (InstallScript.FindPowerShell() is null) Skip = "No PowerShell executable (pwsh or powershell.exe) found on PATH.";
    }
}

public sealed class PowerShellTheoryAttribute : TheoryAttribute
{
    public PowerShellTheoryAttribute()
    {
        if (InstallScript.FindPowerShell() is null) Skip = "No PowerShell executable (pwsh or powershell.exe) found on PATH.";
    }
}

internal static class InstallScript
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string? FindPowerShell() => FindPowerShells().FirstOrDefault();

    /// <summary>Every PowerShell on PATH: pwsh first, then Windows PowerShell 5.1 (powershell.exe), which the skill invokes.</summary>
    public static IReadOnlyList<string> FindPowerShells()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "pwsh.exe", "powershell.exe" } : new[] { "pwsh" };
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var found = new List<string>();
        foreach (var name in names)
        {
            foreach (var directory in directories)
            {
                try
                {
                    var candidate = Path.Combine(directory.Trim('"'), name);
                    if (File.Exists(candidate))
                    {
                        found.Add(candidate);
                        break;
                    }
                }
                catch (ArgumentException)
                {
                    // A malformed PATH entry is not a PowerShell location.
                }
            }
        }
        return found;
    }

    private static string FindRepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "CFactory.slnx"))) return directory.FullName;
        }
        throw new InvalidOperationException("CFactory.slnx not found above " + AppContext.BaseDirectory);
    }

    /// <param name="pathPrefix">A folder put first on PATH for the script (a stand-in podman, for example).</param>
    public static async Task<(int ExitCode, string Output)> RunAsync(string stateDir, string skillsDir, string? pathPrefix, params string[] switches)
    {
        var startInfo = new ProcessStartInfo(FindPowerShell()!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(),
        };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(RepoRoot, "install.ps1") })
            startInfo.ArgumentList.Add(argument);
        foreach (var option in switches) startInfo.ArgumentList.Add(option);
        startInfo.ArgumentList.Add("-SkillsDir");
        startInfo.ArgumentList.Add(skillsDir);
        startInfo.Environment["CFACTORY_HOME"] = stateDir;
        if (pathPrefix is not null)
            startInfo.Environment["PATH"] = pathPrefix + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        // A build server left behind by dotnet can keep the pipes open after the script exits; do not wait for it.
        var drained = Task.WhenAll(stdout, stderr);
        if (await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(10))) != drained)
            return (process.ExitCode, "(output not captured: a child process kept the pipe open)");
        return (process.ExitCode, await stdout + await stderr);
    }

    public static async Task<string> MergePathAsync(string? raw, string bin)
    {
        var startInfo = new ProcessStartInfo(FindPowerShell()!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add($". '{Path.Combine(RepoRoot, "scripts", "PathMerge.ps1")}'; " +
            "$r = Merge-PathEntry -RawPath $env:T_RAW -BinDir $env:T_BIN; if ($null -eq $r) { '<nochange>' } else { $r }");
        startInfo.Environment.Remove("T_RAW");
        if (raw is not null) startInfo.Environment["T_RAW"] = raw;
        startInfo.Environment["T_BIN"] = bin;
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return (await stdout).TrimEnd('\r', '\n');
    }

    public static string TempDirectory() => Path.Combine(Path.GetTempPath(), "cfactory-install-" + Guid.NewGuid().ToString("N"));
}

[Collection("powershell scripts")]
public class InstallScriptTests : IDisposable
{
    private readonly string _state = InstallScript.TempDirectory();
    private readonly string _skills = InstallScript.TempDirectory();

    public void Dispose()
    {
        foreach (var directory in new[] { _state, _skills })
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                // Temp cleanup must not fail the test.
            }
        }
    }

    private static readonly string LocalBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cFactory", "bin");

    [PowerShellFact]
    public async Task PathMerge_appends_and_keeps_unexpanded_entries_untouched()
    {
        var merged = await InstallScript.MergePathAsync(@"C:\a;%USERPROFILE%\.dotnet\tools;C:\b", LocalBin);
        Assert.Equal(@"C:\a;%USERPROFILE%\.dotnet\tools;C:\b;" + LocalBin, merged);
    }

    [PowerShellTheory]
    [InlineData(null)]
    [InlineData("")]
    public async Task PathMerge_empty_or_missing_path_becomes_just_the_bin_dir(string? raw)
    {
        Assert.Equal(LocalBin, await InstallScript.MergePathAsync(raw, LocalBin));
    }

    [PowerShellTheory]
    [InlineData(@"C:\a;{bin};C:\b")]
    [InlineData(@"C:\a;{bin}\;C:\b")]
    [InlineData(@"C:\a;{binUpper};C:\b")]
    [InlineData(@"C:\a;%LOCALAPPDATA%\cFactory\bin;C:\b")]
    [InlineData(@"%LOCALAPPDATA%\CFACTORY\BIN\")]
    public async Task PathMerge_recognises_an_existing_entry_in_any_spelling(string template)
    {
        var raw = template.Replace("{bin}", LocalBin).Replace("{binUpper}", LocalBin.ToUpperInvariant());
        Assert.Equal("<nochange>", await InstallScript.MergePathAsync(raw, LocalBin));
    }

    [PowerShellTheory]
    [InlineData(@"C:\a;", @"C:\a;")]
    [InlineData(@"C:\a;;", @"C:\a;")]
    [InlineData(";", "")]
    public async Task PathMerge_does_not_introduce_stray_semicolons(string raw, string expectedPrefix)
    {
        var merged = await InstallScript.MergePathAsync(raw, LocalBin);
        Assert.Equal(expectedPrefix + LocalBin, merged);
        Assert.DoesNotContain(";;", merged);
    }

    [PowerShellFact]
    public async Task CheckOnly_changes_nothing_and_reports_each_prerequisite()
    {
        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null, "-CheckOnly", "-SkipPrereqChecks", "-NoPathUpdate");

        Assert.Equal(0, exitCode);
        foreach (var name in new[] { "dotnet", "git", "podman", "claude", "az" })
            Assert.Contains(output.Split('\n'), line => line.StartsWith('[') && line.Contains(name + ":"));
        Assert.False(Directory.Exists(_state), "CheckOnly must not create the state directory.");
        Assert.False(Directory.Exists(_skills), "CheckOnly must not create the skills directory.");
    }

    [PowerShellFact]
    public async Task Pi_check_only_checks_Node_and_npm_not_Claude()
    {
        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null,
            "-Backend", "pi", "-CheckOnly", "-SkipPrereqChecks", "-NoPathUpdate", "-PiSkillsDir", _skills);
        Assert.Equal(0, exitCode);
        Assert.Contains("[skipped] node:", output);
        Assert.Contains("[skipped] npm:", output);
        Assert.DoesNotContain("claude:", output);
        Assert.False(Directory.Exists(_state));
        Assert.False(Directory.Exists(_skills));
    }

    [PowerShellFact]
    public async Task Mixed_hosting_checks_both_CLIs_without_installing_anything()
    {
        Directory.CreateDirectory(_state);
        await File.WriteAllTextAsync(Path.Combine(_state, "config.json"), """
            {"hostingProvider":"github","repos":{"legacy":{"hostingProvider":"azure-devops"}}}
            """);
        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null,
            "-Backend", "pi", "-CheckOnly", "-SkipPrereqChecks", "-NoPathUpdate", "-PiSkillsDir", _skills);
        Assert.Equal(0, exitCode);
        Assert.Contains("[skipped] gh:", output);
        Assert.Contains("[skipped] az:", output);
        Assert.False(Directory.Exists(_skills));
        Assert.False(Directory.Exists(Path.Combine(_state, "bin")));
    }

    [PowerShellFact]
    public async Task Install_with_SkipImage_publishes_exe_writes_config_and_installs_skill()
    {
        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null, "-SkipPrereqChecks", "-SkipImage", "-NoPathUpdate");

        Assert.True(exitCode == 0, output);
        Assert.True(File.Exists(Path.Combine(_state, "bin", "cfactory.dll")), output);
        Assert.True(File.Exists(Path.Combine(_skills, "factory-submit", "SKILL.md")), output);
        Assert.True(File.Exists(Path.Combine(_skills, "factory-submit", "submit-pbi.ps1")), output);
        var configPath = Path.Combine(_state, "config.json");
        Assert.True(File.Exists(configPath), output);
        var config = FactoryConfig.Load(configPath);
        Assert.Equal(new FactoryConfig().ApiPort, config.ApiPort);
        Assert.Equal(new FactoryConfig().DashboardPort, config.DashboardPort);
        Assert.Equal("haiku", config.ModelFor("summarise"));
    }

    [PowerShellFact]
    public async Task Install_copies_both_skills()
    {
        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null, "-SkipPrereqChecks", "-SkipImage", "-NoPathUpdate");

        Assert.True(exitCode == 0, output);
        foreach (var file in new[]
                 {
                     Path.Combine("factory-submit", "SKILL.md"),
                     Path.Combine("factory-submit", "submit-pbi.ps1"),
                     Path.Combine("factory-submit", "pbi-snapshot.ps1"),
                     Path.Combine("factory-update-pbi", "SKILL.md"),
                     Path.Combine("factory-update-pbi", "update-pbi.ps1"),
                 })
            Assert.True(File.Exists(Path.Combine(_skills, file)), $"{file} missing. {output}");
    }

    [PowerShellFact]
    public async Task The_installer_creates_the_default_rules_folder()
    {
        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null, "-SkipPrereqChecks", "-SkipImage", "-NoPathUpdate");

        Assert.True(exitCode == 0, output);
        Assert.True(Directory.Exists(Path.Combine(_state, "rules")), output);
    }

    [PowerShellFact]
    public async Task An_install_over_an_existing_config_creates_the_rules_folder()
    {
        Directory.CreateDirectory(_state);
        File.WriteAllText(Path.Combine(_state, "config.json"), "{ \"apiPort\": 5999 }");

        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null, "-SkipPrereqChecks", "-SkipImage", "-NoPathUpdate");

        Assert.True(exitCode == 0, output);
        Assert.True(Directory.Exists(Path.Combine(_state, "rules")), output);
    }

    [PowerShellFact]
    public async Task Skill_and_config_are_installed_even_when_the_image_step_fails()
    {
        // A stand-in podman that always fails: the real one is never called.
        var fakeBin = InstallScript.TempDirectory();
        Directory.CreateDirectory(fakeBin);
        try
        {
            File.WriteAllText(Path.Combine(fakeBin, "podman.cmd"), "@echo off\r\nexit /b 1\r\n");

            var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, fakeBin, "-SkipPrereqChecks", "-NoPathUpdate");

            Assert.NotEqual(0, exitCode);
            Assert.True(File.Exists(Path.Combine(_skills, "factory-submit", "SKILL.md")), output);
            Assert.True(File.Exists(Path.Combine(_state, "config.json")), output);
        }
        finally
        {
            Directory.Delete(fakeBin, true);
        }
    }

    [PowerShellFact]
    public async Task Reinstall_keeps_existing_config_and_db()
    {
        Directory.CreateDirectory(_state);
        var configPath = Path.Combine(_state, "config.json");
        var dbPath = Path.Combine(_state, "factory.db");
        const string customConfig = "{ \"apiPort\": 5999 }";
        File.WriteAllText(configPath, customConfig);
        File.WriteAllBytes(dbPath, [1, 2, 3, 4]);

        var (exitCode, output) = await InstallScript.RunAsync(_state, _skills, null, "-SkipPrereqChecks", "-SkipImage", "-NoPathUpdate");

        Assert.True(exitCode == 0, output);
        Assert.Equal(customConfig, File.ReadAllText(configPath));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(dbPath));
        Assert.True(File.Exists(Path.Combine(_state, "bin", "cfactory.dll")), output);
    }
}
