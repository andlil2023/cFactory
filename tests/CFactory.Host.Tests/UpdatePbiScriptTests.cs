using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CFactory.Host.Tests;

/// <summary>
/// Runs skills/factory-update-pbi/update-pbi.ps1 against invented work items, a stand-in for cfactory that hands out a
/// prepared proposal, and a stand-in az (.cmd, like the real one) that records every argument it receives on its own line.
/// </summary>
[Collection("powershell scripts")]
public class UpdatePbiScriptTests : IDisposable
{
    private const string Title = "Fix \"quoted\" title with 100% Åke";
    private const string Type = "Product Backlog Item";
    private const string Description = "<div>First line</div>\nSecond line &amp; \"quotes\" Å";
    private const string CurrentCriteria = "<ul><li>Returns to login</li></ul>";
    private const string FieldPrefix = "Microsoft.VSTS.Common.AcceptanceCriteria=";
    private const string CallMarker = "--- call";

    private static readonly string[] TwoCriteria = ["Shows the login page after logout", "Keeps the session for 30 minutes"];

    private readonly string _directory = InstallScript.TempDirectory();
    private readonly string _temp;
    private readonly string _proposalFile;
    private readonly string _cfactoryRecord;
    private readonly string _azRecord;
    private readonly string _fakeCFactory;
    private readonly string _fakeAz;

    public UpdatePbiScriptTests()
    {
        _temp = Path.Combine(_directory, "tmp");
        Directory.CreateDirectory(_temp);
        _proposalFile = Path.Combine(_directory, "proposal.json");
        _cfactoryRecord = Path.Combine(_directory, "cfactory-args.txt");
        _azRecord = Path.Combine(_directory, "az-args.txt");

        _fakeCFactory = Path.Combine(_directory, "fake-cfactory.cmd");
        File.WriteAllText(_fakeCFactory,
            "@echo off\r\n" +
            ">\"%T_CF_RECORD%\" echo %~1 %~2 %~3\r\n" +
            "if defined T_CF_EXIT (\r\n" +
            "  echo Factory says:\r\n" +
            "  >&2 echo Run #%~2 has no proposal: it has no gaps.\r\n" +
            "  exit /b %T_CF_EXIT%\r\n" +
            ")\r\n" +
            "copy /y \"%T_PROPOSAL%\" \"%~4\" >NUL\r\n" +
            "echo Wrote the proposal of run #%~2 to %~4.\r\n");

        // Each argument is written on its own line with its outer quotes removed. Delayed expansion prints the value
        // after cmd has parsed the line, so <, >, & and ; in a correctly quoted argument are recorded as they are.
        // An argument that reached cmd unquoted is split or cut off before this file runs, and shows as such.
        _fakeAz = Path.Combine(_directory, "fake-az.cmd");
        File.WriteAllText(_fakeAz,
            "@echo off\r\n" +
            "setlocal EnableDelayedExpansion\r\n" +
            ">>\"%T_AZ_RECORD%\" echo " + CallMarker + "\r\n" +
            ":next\r\n" +
            "if \"%~1\"==\"\" goto done\r\n" +
            "set \"arg=%~1\"\r\n" +
            ">>\"%T_AZ_RECORD%\" echo(!arg!\r\n" +
            "shift\r\n" +
            "goto next\r\n" +
            ":done\r\n" +
            "if defined T_AZ_EXIT (\r\n" +
            "  >&2 echo ERROR: stand-in az refused the update.\r\n" +
            "  exit /b %T_AZ_EXIT%\r\n" +
            ")\r\n" +
            "exit /b 0\r\n");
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

    public static IEnumerable<object[]> Shells() => InstallScript.FindPowerShells().Select(shell => new object[] { shell });

    private static Dictionary<string, object?> Fields(string description = Description, string? criteria = CurrentCriteria) => new()
    {
        ["System.Title"] = Title,
        ["System.WorkItemType"] = Type,
        ["System.Description"] = description,
        ["Microsoft.VSTS.Common.AcceptanceCriteria"] = criteria,
    };

    private static string Snapshot(string description = Description, string? criteria = CurrentCriteria) =>
        $"# PBI 1234: {Title}\nType: {Type}\n\n## Description\n{description}\n\n## Acceptance Criteria\n{criteria}\n";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private string WriteWorkItem(Dictionary<string, object?> fields, int rev = 3, string state = "New", int commentCount = 0)
    {
        fields = new Dictionary<string, object?>(fields) { ["System.State"] = state, ["System.CommentCount"] = commentCount };
        var path = Path.Combine(_directory, "work-item.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { id = 1234, rev, fields }, Json), new UTF8Encoding(false));
        return path;
    }

    private void WriteProposal(string snapshotText, string[] criteria, string[]? blockingGaps = null) =>
        File.WriteAllText(_proposalFile,
            JsonSerializer.Serialize(new { pbiId = 1234, snapshotText, criteria, blockingGaps = blockingGaps ?? [] }, Json),
            new UTF8Encoding(false));

    private async Task<(int ExitCode, string Output)> RunAsync(string shell, string workItemJson, bool apply = false,
        string? cfactoryExit = null, string? azExit = null, string? script = null, string? temp = null)
    {
        temp ??= _temp;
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
                     script ?? Path.Combine(InstallScript.RepoRoot, "skills", "factory-update-pbi", "update-pbi.ps1"),
                     "-Run", "7", "-WorkItemJsonFile", workItemJson, "-CFactoryPath", _fakeCFactory, "-AzPath", _fakeAz,
                 })
            startInfo.ArgumentList.Add(argument);
        if (apply) startInfo.ArgumentList.Add("-Apply");
        startInfo.Environment["TEMP"] = temp;
        startInfo.Environment["TMP"] = temp;
        startInfo.Environment["T_PROPOSAL"] = _proposalFile;
        startInfo.Environment["T_CF_RECORD"] = _cfactoryRecord;
        startInfo.Environment["T_AZ_RECORD"] = _azRecord;
        startInfo.Environment.Remove("T_CF_EXIT");
        startInfo.Environment.Remove("T_AZ_EXIT");
        if (cfactoryExit is not null) startInfo.Environment["T_CF_EXIT"] = cfactoryExit;
        if (azExit is not null) startInfo.Environment["T_AZ_EXIT"] = azExit;

        File.Delete(_azRecord);
        File.Delete(_cfactoryRecord);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>Every call of the stand-in az, each as the list of arguments it received.</summary>
    private List<List<string>> AzCalls()
    {
        var calls = new List<List<string>>();
        if (!File.Exists(_azRecord)) return calls;
        foreach (var line in File.ReadAllLines(_azRecord))
        {
            if (line == CallMarker) calls.Add([]);
            else calls[^1].Add(line);
        }
        return calls;
    }

    private bool AzUpdateWasCalled() => AzCalls().Any(call => call.Contains("update"));

    private void AssertNoProposalLeftBehind(string shell) =>
        Assert.True(Directory.GetFiles(_temp).Length == 0, $"{shell}: left in temp: {string.Join(", ", Directory.GetFiles(_temp))}");

    private static string[] ExpectedUpdate(string fieldValue) =>
    [
        "boards", "work-item", "update", "--id", "1234", "--fields", FieldPrefix + fieldValue,
        "--discussion", "Acceptance criteria updated from cFactory run 7.", "--output", "none",
    ];

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task The_preview_shows_current_and_proposed_criteria_and_writes_nothing(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json);

        Assert.True(exitCode == 0, output);
        Assert.Equal(
            "PBI 1234, run #7\n\n" +
            "Current acceptance criteria:\n" + CurrentCriteria + "\n\n" +
            "Proposed acceptance criteria:\n" +
            "1. Shows the login page after logout\n" +
            "2. Keeps the session for 30 minutes\n\n" +
            "Nothing was written. Run again with -Apply to write this.\n",
            output.Replace("\r\n", "\n"));
        Assert.Equal("proposal 7 --out", File.ReadAllText(_cfactoryRecord).Trim());
        Assert.False(AzUpdateWasCalled(), output);
        AssertNoProposalLeftBehind(shell);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task Apply_writes_one_field_and_one_comment(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json, apply: true);

        Assert.True(exitCode == 0, output);
        var call = Assert.Single(AzCalls());
        Assert.Equal(
            ExpectedUpdate("<ol><li>Shows the login page after logout</li><li>Keeps the session for 30 minutes</li></ol>"),
            call);
        Assert.Contains("Wrote 2 acceptance criteria to PBI 1234 and added a comment.", output);
        AssertNoProposalLeftBehind(shell);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task Special_characters_reach_az_as_entities(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), ["Path %PATH% \"quoted\" & <script>alert(1)</script> ^ ! Åke\nsecond line", "Emoji \U0001F600 = done"]);

        var (exitCode, output) = await RunAsync(shell, json, apply: true);

        Assert.True(exitCode == 0, output);
        var call = Assert.Single(AzCalls());
        Assert.Equal(
            ExpectedUpdate(
                "<ol><li>Path &#37;PATH&#37; &#34;quoted&#34; &#38; &#60;script&#62;alert(1)&#60;/script&#62; &#94; &#33; &#197;ke&#10;second line</li>" +
                "<li>Emoji &#128512; &#61; done</li></ol>"),
            call);
        var items = call[6][FieldPrefix.Length..].Replace("<ol><li>", "").Replace("</li><li>", "").Replace("</li></ol>", "");
        foreach (var raw in new[] { "%", "\"", "^", "!", "<", ">", "\n", "\r" })
            Assert.DoesNotContain(raw, items);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_one_word_criterion_reaches_az_as_one_argument(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), ["Fast"]);

        var (exitCode, output) = await RunAsync(shell, json, apply: true);

        Assert.True(exitCode == 0, output);
        var call = Assert.Single(AzCalls());
        Assert.Equal(ExpectedUpdate("<ol><li>Fast</li></ol>"), call);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task An_ampersand_without_spaces_reaches_az_as_one_argument(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), ["a&b"]);

        var (exitCode, output) = await RunAsync(shell, json, apply: true);

        Assert.True(exitCode == 0, output);
        var call = Assert.Single(AzCalls());
        Assert.Equal(ExpectedUpdate("<ol><li>a&#38;b</li></ol>"), call);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_changed_pbi_is_refused(string shell)
    {
        var json = WriteWorkItem(Fields(description: "Somebody edited this description."));
        WriteProposal(Snapshot(), TwoCriteria);

        foreach (var apply in new[] { false, true })
        {
            var (exitCode, output) = await RunAsync(shell, json, apply);

            Assert.True(exitCode == 3, $"apply={apply}: {output}");
            Assert.Contains("PBI 1234 changed after run #7 was submitted. Nothing was written. Submit the PBI again.", output);
            Assert.DoesNotContain("Proposed acceptance criteria:", output);
            Assert.False(AzUpdateWasCalled(), $"apply={apply}: {output}");
            AssertNoProposalLeftBehind(shell);
        }
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_changed_acceptance_criteria_field_alone_is_refused(string shell)
    {
        // The field the script writes is part of the stale check: an edit to it alone is a change.
        var json = WriteWorkItem(Fields(criteria: "<ul><li>Returns to the start page</li></ul>"));
        WriteProposal(Snapshot(), TwoCriteria);

        foreach (var apply in new[] { false, true })
        {
            var (exitCode, output) = await RunAsync(shell, json, apply);

            Assert.True(exitCode == 3, $"apply={apply}: {output}");
            Assert.Contains("PBI 1234 changed after run #7 was submitted. Nothing was written. Submit the PBI again.", output);
            Assert.False(AzUpdateWasCalled(), $"apply={apply}: {output}");
        }
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_blank_criterion_is_refused_even_with_apply(string shell)
    {
        var json = WriteWorkItem(Fields());

        foreach (var criteria in new[] { new[] { "" }, new[] { "Fast", "  " } })
        {
            WriteProposal(Snapshot(), criteria);
            foreach (var apply in new[] { false, true })
            {
                var (exitCode, output) = await RunAsync(shell, json, apply);

                var context = $"criteria={criteria.Length}, apply={apply}: {output}";
                Assert.True(exitCode == 1, context);
                Assert.Contains("Run #7 has a blank criterion. Nothing was written.", output);
                Assert.DoesNotContain("Proposed acceptance criteria:", output);
                Assert.False(AzUpdateWasCalled(), context);
                AssertNoProposalLeftBehind(shell);
            }
        }
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task Criteria_too_long_for_one_az_call_are_refused(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), ["Short one", new string('a', 4000), new string('b', 4000)]);

        var (exitCode, output) = await RunAsync(shell, json, apply: true);

        Assert.True(exitCode == 1, output);
        var match = System.Text.RegularExpressions.Regex.Match(output,
            @"The acceptance criteria are too long to write in one az call \((\d+) characters, limit 8000\)\. Nothing was written\.");
        Assert.True(match.Success, output);
        Assert.True(int.Parse(match.Groups[1].Value) > 8000, output);
        Assert.False(AzUpdateWasCalled(), output);
        Assert.DoesNotContain("acceptance criteria to PBI", output);
        AssertNoProposalLeftBehind(shell);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_temp_path_that_cannot_be_passed_safely_stops_with_a_message(string shell)
    {
        var temp = Path.Combine(_directory, "tmp 100%");
        Directory.CreateDirectory(temp);
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json, apply: true, temp: temp);

        Assert.True(exitCode == 1, output);
        Assert.Contains($"Cannot start {_fakeCFactory}: ", output);
        Assert.Contains(". Nothing was written.", output);
        Assert.DoesNotContain("Exception", output);
        Assert.DoesNotContain("At ", output); // no PowerShell error record
        Assert.False(File.Exists(_cfactoryRecord), output);
        Assert.False(AzUpdateWasCalled(), output);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task Windows_line_endings_and_non_ascii_text_are_not_a_change(string shell)
    {
        var json = WriteWorkItem(Fields(description: "First\r\nSecond Åke"));
        WriteProposal(Snapshot(description: "First\nSecond Åke"), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json);

        Assert.True(exitCode == 0, output);
        Assert.Contains("Proposed acceptance criteria:", output);
        Assert.Contains("Nothing was written.", output);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_state_change_or_a_comment_is_not_a_change(string shell)
    {
        var json = WriteWorkItem(Fields(), rev: 9, state: "Committed", commentCount: 4);
        WriteProposal(Snapshot(), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json);

        Assert.True(exitCode == 0, output);
        Assert.Contains("Proposed acceptance criteria:", output);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task An_empty_current_field_shows_as_empty(string shell)
    {
        var json = WriteWorkItem(Fields(criteria: null));
        WriteProposal(Snapshot(criteria: ""), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json);

        Assert.True(exitCode == 0, output);
        Assert.Contains("Current acceptance criteria:\n(empty)\n\nProposed acceptance criteria:", output.Replace("\r\n", "\n"));
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task An_empty_criteria_list_is_refused_even_with_apply(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), []);

        foreach (var apply in new[] { false, true })
        {
            var (exitCode, output) = await RunAsync(shell, json, apply);

            Assert.True(exitCode == 1, $"apply={apply}: {output}");
            Assert.Contains("Run #7 has no restated criteria. Nothing was written.", output);
            Assert.False(AzUpdateWasCalled(), $"apply={apply}: {output}");
        }
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task Blocking_gaps_are_listed_as_still_open(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), TwoCriteria, ["Which roles may log out others?", "Timeout for idle sessions is not given."]);

        var (exitCode, output) = await RunAsync(shell, json);

        Assert.True(exitCode == 0, output);
        Assert.Contains(
            "2. Keeps the session for 30 minutes\n\n" +
            "Still open, needs your own edit:\n" +
            "- Which roles may log out others?\n" +
            "- Timeout for idle sessions is not given.\n\n" +
            "Nothing was written.",
            output.Replace("\r\n", "\n"));
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_refusal_from_cfactory_is_passed_through(string shell)
    {
        var json = WriteWorkItem(Fields());

        foreach (var apply in new[] { false, true })
        {
            var (exitCode, output) = await RunAsync(shell, json, apply, cfactoryExit: "1");

            Assert.True(exitCode == 1, $"apply={apply}: {output}");
            Assert.Contains("Factory says:", output);
            Assert.Contains("Run #7 has no proposal: it has no gaps.", output);
            Assert.DoesNotContain("Proposed acceptance criteria:", output);
            Assert.False(AzUpdateWasCalled(), $"apply={apply}: {output}");
            AssertNoProposalLeftBehind(shell);
        }

        var (notRunning, _) = await RunAsync(shell, json, cfactoryExit: "2");
        Assert.Equal(2, notRunning);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task A_failed_az_update_is_reported(string shell)
    {
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json, apply: true, azExit: "1");

        var azCalled = AzUpdateWasCalled();
        var diagnostic = $"Shell: {shell}; exit code: {exitCode} (0x{exitCode:X8}); " +
            $"cfactory recorded: {File.Exists(_cfactoryRecord)}; az update recorded: {azCalled}; output: {output}";
        Assert.True(exitCode == 1, diagnostic);
        Assert.True(azCalled, diagnostic);
        Assert.True(output.Contains("ERROR: stand-in az refused the update.", StringComparison.Ordinal), diagnostic);
        Assert.DoesNotContain("acceptance criteria to PBI", output);
        AssertNoProposalLeftBehind(shell);
    }

    [PowerShellTheory]
    [MemberData(nameof(Shells))]
    public async Task Without_the_factory_submit_skill_next_to_it_the_script_stops(string shell)
    {
        var lonely = Path.Combine(_directory, "skills", "factory-update-pbi");
        Directory.CreateDirectory(lonely);
        var script = Path.Combine(lonely, "update-pbi.ps1");
        File.Copy(Path.Combine(InstallScript.RepoRoot, "skills", "factory-update-pbi", "update-pbi.ps1"), script);
        var json = WriteWorkItem(Fields());
        WriteProposal(Snapshot(), TwoCriteria);

        var (exitCode, output) = await RunAsync(shell, json, apply: true, script: script);

        Assert.True(exitCode == 1, output);
        Assert.Contains("The factory-submit skill was not found next to this one. Run install.ps1.", output);
        Assert.False(File.Exists(_cfactoryRecord), output);
        Assert.False(AzUpdateWasCalled(), output);
    }
}
