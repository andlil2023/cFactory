using CFactory.Core;

namespace CFactory.Core.Tests;

public class VerifyOutputDigestTests
{
    private const string Wd = @"C:\cf\run-38";

    private static string[] Sample(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "TestData", "VerifyOutput", name));

    [Fact]
    public void Plain_output_gives_null()
    {
        Assert.Null(VerifyOutputDigest.Build(new[] { "hello", "world" }, Wd, 8000));
    }

    [Fact]
    public void Warnings_and_passed_summaries_only_give_null()
    {
        var lines = new[]
        {
            @"C:\cf\run-38\a.cs(1,1): warning CS0168: unused [C:\cf\run-38\a.csproj]",
            "Passed!  - Failed:     0, Passed:   189, Skipped:     0, Total:   189, Duration: 2 s - X.dll (net10.0)",
        };
        Assert.Null(VerifyOutputDigest.Build(lines, Wd, 8000));
    }

    [Fact]
    public void Build_errors_are_deduplicated_relative_and_without_warnings()
    {
        var result = VerifyOutputDigest.Build(Sample("build-duplicated.txt"), Wd, 8000);
        Assert.Equal(
            "Build errors (2):\n" +
            "- src/CFactory.Core/TaskPlan.cs(130,21): error CS0136: A local or parameter named 'written' cannot be declared in this scope because that name is used in an enclosing local scope to define a local or parameter\n" +
            "- MSBUILD: error MSB1003: Specify a project or solution file.",
            result);
    }

    [Fact]
    public void Working_directory_match_ignores_case_and_slash_kind()
    {
        var lines = new[] { @"C:\CF\Run-38\src\A.cs(1,2): error CS1: bad [C:\CF\Run-38\a.csproj]" };
        var result = VerifyOutputDigest.Build(lines, "c:/cf/run-38/", 8000);
        Assert.Equal("Build errors (1):\n- src/A.cs(1,2): error CS1: bad", result);
    }

    [Fact]
    public void Path_outside_the_working_directory_is_kept_and_csc_error_is_file_less()
    {
        var lines = new[]
        {
            @"D:\other\A.cs(1,2): error CS1: bad",
            "CSC : error CS2001: Source file 'x.cs' could not be found.",
        };
        var result = VerifyOutputDigest.Build(lines, Wd, 8000);
        Assert.Equal(
            "Build errors (2):\n- D:\\other\\A.cs(1,2): error CS1: bad\n- CSC: error CS2001: Source file 'x.cs' could not be found.",
            result);
    }

    [Fact]
    public void Test_sample_gives_failing_tests_frames_and_summaries()
    {
        var result = VerifyOutputDigest.Build(Sample("test-failures.txt"), Wd, 8000)!;
        Assert.StartsWith("Failed tests (2):\n- CFactory.Core.Tests.RunSchedulerTests.A_plan_where", result);
        Assert.Contains("  System.TimeoutException : The operation has timed out.", result);
        Assert.Contains("  at CFactory.Core.Tests.RunSchedulerTests.A_run_parks_Blocked_when_its_next_task_is_blocked() in tests/CFactory.Core.Tests/RunSchedulerBlockedTests.cs:line 120", result);
        Assert.Contains("  Expected: \"1111111111111111111111111111111111111111\"", result);
        Assert.Contains("Test summary:\nPassed!  - Failed:     0", result);
        Assert.EndsWith("Failed!  - Failed:     2, Passed:   410, Skipped:     0, Total:   412, Duration: 11 s - CFactory.Core.Tests.dll (net10.0)", result);
        Assert.DoesNotContain("->", result);
        Assert.DoesNotContain("Test run for", result);
        Assert.DoesNotContain("[FAIL]", result);
        Assert.DoesNotContain("End of stack trace", result);
        Assert.DoesNotContain("C:\\cf", result);
    }

    [Fact]
    public void Three_failures_with_repeated_name_list_each_test_once()
    {
        var lines = new List<string>();
        foreach (var n in new[] { "A", "B", "C", "A" })
        {
            lines.Add($"  Failed T.{n} [1 ms]");
            lines.Add("  Error Message:");
            lines.Add($"   boom {n}");
            lines.Add("  Stack Trace:");
            lines.Add($@"     at T.{n}() in C:\cf\run-38\t\T.cs:line 3");
        }
        var result = VerifyOutputDigest.Build(lines, Wd, 8000)!;
        Assert.StartsWith("Failed tests (3):", result);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result, "- T\\.A\n"));
        Assert.Contains("- T.C\n  boom C\n  at T.C() in t/T.cs:line 3", result);
    }

    [Fact]
    public void At_most_five_worktree_frames_are_kept_and_outside_frames_are_left_out()
    {
        var lines = new List<string>
        {
            "  Failed T.A [1 ms]", "  Error Message:", "   x", "  Stack Trace:",
            @"     at Xunit.Foo() in C:\nuget\xunit\Foo.cs:line 1",
        };
        for (var i = 1; i <= 8; i++) lines.Add($@"     at T.M{i}() in C:\cf\run-38\t\T.cs:line {i}");
        var result = VerifyOutputDigest.Build(lines, Wd, 8000)!;
        Assert.Equal(5, result.Split('\n').Count(l => l.TrimStart().StartsWith("at ")));
        Assert.Contains("at T.M5()", result);
        Assert.DoesNotContain("T.M6", result);
        Assert.DoesNotContain("Xunit.Foo", result);
    }

    [Fact]
    public void A_long_message_is_cut_at_1500_characters()
    {
        var lines = new[] { "  Failed T.A [1 ms]", "  Error Message:", "   " + new string('x', 3000), "  Stack Trace:" };
        var result = VerifyOutputDigest.Build(lines, Wd, 8000)!;
        Assert.Contains("  " + new string('x', 1500) + "… [truncated]", result);
        Assert.DoesNotContain(new string('x', 1501), result);
    }

    [Fact]
    public void Output_over_the_limit_drops_whole_items_and_counts_them()
    {
        var lines = new List<string>();
        for (var i = 0; i < 20; i++) lines.Add($@"C:\cf\run-38\a.cs({i + 1},1): error CS{1000 + i}: message number {i}");
        for (var i = 0; i < 5; i++)
        {
            lines.Add($"  Failed T.N{i} [1 ms]");
            lines.Add("  Error Message:");
            lines.Add("   failure " + i);
        }
        var result = VerifyOutputDigest.Build(lines, Wd, 400)!;
        Assert.True(result.Length <= 400);
        Assert.Matches(@"… \d+ more build error\(s\) and 5 more failing test\(s\) not shown\.$", result);
        Assert.Contains("CS1000", result);
        Assert.DoesNotContain("CS1019", result);

        var manyTests = new List<string>();
        for (var i = 0; i < 15; i++)
        {
            manyTests.Add($"  Failed T.N{i} [1 ms]");
            manyTests.Add("  Error Message:");
            manyTests.Add("   failure " + i);
        }
        var onlyTests = VerifyOutputDigest.Build(manyTests, Wd, 200)!;
        Assert.True(onlyTests.Length <= 200);
        Assert.EndsWith("not shown.", onlyTests);
    }

    [Fact]
    public void A_single_item_longer_than_the_limit_is_cut()
    {
        var lines = new[] { @"C:\cf\run-38\a.cs(1,1): error CS1: " + new string('y', 500) };
        var result = VerifyOutputDigest.Build(lines, Wd, 100)!;
        Assert.Equal(100, result.Length);
        Assert.EndsWith("… [truncated]", result);
    }
}
