using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CFactory.Host.Tests;

/// <summary>Runs skills/factory-submit/submit-pbi.ps1 against invented work items and a stand-in for cfactory.</summary>
[Collection("powershell scripts")]
public class SubmitPbiScriptTests : IDisposable
{
    private const string Title = "Fix \"quoted\" title for $env:USERNAME with `tick` and 100% Åke";
    private const string Description = "<div>First line</div>\nSecond line with <b>bold</b> &amp; \"quotes\" $(whoami) `x` Å\r\nThird";
    private const string Criteria = "<ul><li>Returns to login</li></ul>";

    private readonly string _directory = InstallScript.TempDirectory();
    private readonly string _temp;
    private readonly string _recordFile;
    private readonly string _copyFile;
    private readonly string _standIn;

    public SubmitPbiScriptTests()
    {
        _temp = Path.Combine(_directory, "tmp");
        Directory.CreateDirectory(_temp);
        _recordFile = Path.Combine(_directory, "args.txt");
        _copyFile = Path.Combine(_directory, "snapshot-copy.md");
        _standIn = Path.Combine(_directory, "fake-cfactory.cmd");
        File.WriteAllText(_standIn,
            "@echo off\r\n" +
            ">\"%T_RECORD%\" echo %1 %2 %3 %4 %~5 %6 %7 %8 %9\r\n" +
            "copy /y \"%~5\" \"%T_COPY%\" >NUL\r\n" +
            "echo Queued run #1: stand-in\r\n" +
            "if defined T_EXIT exit /b %T_EXIT%\r\n");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (IOException)
        {
            // Temp cleanup must not fail the test.
        }
    }

    private string WriteWorkItem(Dictionary<string, object?> fields)
    {
        var path = Path.Combine(_directory, "work-item.json");
        var json = JsonSerializer.Serialize(new { id = 1234, fields },
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    private async Task<(int ExitCode, string Output)> RunAsync(string shell, string jsonFile, string? exitCode = null, string? repo = null)
    {
        var startInfo = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                     Path.Combine(InstallScript.RepoRoot, "skills", "factory-submit", "submit-pbi.ps1"),
                     "-Id", "1234", "-WorkItemJsonFile", jsonFile, "-CFactoryPath", _standIn,
                 })
            startInfo.ArgumentList.Add(argument);
        if (repo is not null)
        {
            startInfo.ArgumentList.Add("-Repo");
            startInfo.ArgumentList.Add(repo);
        }
        startInfo.Environment["TEMP"] = _temp;
        startInfo.Environment["TMP"] = _temp;
        startInfo.Environment["T_RECORD"] = _recordFile;
        startInfo.Environment["T_COPY"] = _copyFile;
        startInfo.Environment.Remove("T_EXIT");
        if (exitCode is not null) startInfo.Environment["T_EXIT"] = exitCode;

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    private static string Snapshot(string description, string criteria) =>
        $"# PBI 1234: {Title}\nType: Product Backlog Item\n\n## Description\n{description}\n\n## Acceptance Criteria\n{criteria}\n";

    [PowerShellFact]
    public async Task Awkward_characters_reach_cfactory_unchanged_through_an_argument_array()
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
            ["System.Description"] = Description,
            ["Microsoft.VSTS.Common.AcceptanceCriteria"] = Criteria,
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            File.Delete(_copyFile);
            var (exitCode, output) = await RunAsync(shell, json);

            Assert.True(exitCode == 0, $"{shell}: {output}");
            Assert.Contains("Queued run #1: stand-in", output);
            var snapshotPath = Path.Combine(_temp, "cfactory-pbi-1234.md");
            Assert.Equal($"submit --pbi 1234 --snapshot-file {snapshotPath}", (await File.ReadAllTextAsync(_recordFile)).TrimEnd());
            var expected = new UTF8Encoding(false).GetBytes(Snapshot(Description, Criteria));
            Assert.Equal(expected, await File.ReadAllBytesAsync(_copyFile));
            Assert.False(File.Exists(snapshotPath), $"{shell}: the snapshot temp file was left behind");
        }
    }

    [PowerShellFact]
    public async Task Missing_or_null_fields_give_empty_sections()
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
            ["System.Description"] = null,
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            var (exitCode, output) = await RunAsync(shell, json);

            Assert.True(exitCode == 0, $"{shell}: {output}");
            var expected = new UTF8Encoding(false).GetBytes(Snapshot("", ""));
            Assert.Equal(expected, await File.ReadAllBytesAsync(_copyFile));
        }
    }

    [PowerShellFact]
    public async Task Exit_code_of_cfactory_is_passed_through()
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            var (exitCode, _) = await RunAsync(shell, json, exitCode: "7");

            Assert.True(exitCode == 7, $"{shell}: exit code {exitCode}");
            Assert.False(File.Exists(Path.Combine(_temp, "cfactory-pbi-1234.md")), $"{shell}: the snapshot temp file was left behind");
        }
    }

    [PowerShellFact]
    public async Task The_repository_is_passed_to_cfactory()
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            var (exitCode, output) = await RunAsync(shell, json, repo: "cfactory");

            Assert.True(exitCode == 0, $"{shell}: {output}");
            var snapshotPath = Path.Combine(_temp, "cfactory-pbi-1234.md");
            Assert.Equal($"submit --pbi 1234 --snapshot-file {snapshotPath} --repo cfactory", (await File.ReadAllTextAsync(_recordFile)).TrimEnd());
        }
    }

    [PowerShellFact]
    public async Task Without_a_repository_the_command_line_is_unchanged()
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            var (exitCode, output) = await RunAsync(shell, json);

            Assert.True(exitCode == 0, $"{shell}: {output}");
            Assert.DoesNotContain("--repo", await File.ReadAllTextAsync(_recordFile));
        }
    }

    [PowerShellTheory]
    [InlineData("my repo")]
    [InlineData("-foo")]
    [InlineData("--foo")]
    [InlineData("a\"b")]
    [InlineData("a\" --x \"b")]
    public async Task An_invalid_repository_name_is_refused_and_cfactory_is_not_called(string repo)
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            File.Delete(_recordFile);
            var (exitCode, output) = await RunAsync(shell, json, repo: repo);

            Assert.True(exitCode != 0, $"{shell}: {output}");
            Assert.Contains("letters, digits", output);
            Assert.False(File.Exists(_recordFile), $"{shell}: cfactory was called");
        }
    }

    [PowerShellFact]
    public async Task A_repository_name_with_dot_underscore_and_dash_is_one_argument()
    {
        var json = WriteWorkItem(new()
        {
            ["System.Title"] = Title,
            ["System.WorkItemType"] = "Product Backlog Item",
        });

        foreach (var shell in InstallScript.FindPowerShells())
        {
            var (exitCode, output) = await RunAsync(shell, json, repo: "c4D_Server.v2-x");

            Assert.True(exitCode == 0, $"{shell}: {output}");
            var snapshotPath = Path.Combine(_temp, "cfactory-pbi-1234.md");
            Assert.Equal($"submit --pbi 1234 --snapshot-file {snapshotPath} --repo c4D_Server.v2-x", (await File.ReadAllTextAsync(_recordFile)).TrimEnd());
        }
    }
}
