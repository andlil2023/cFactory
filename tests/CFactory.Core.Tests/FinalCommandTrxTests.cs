using CFactory.Core;

namespace CFactory.Core.Tests;

public class FinalCommandTrxTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Folded_storage_cannot_distinguish_two_case_sensitive_producers(bool includeAbsoluteCodeBase)
    {
        // Both absolute paths produce the same storage text. ResolvePath needs no filesystem IO.
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "case-proof")).ToLowerInvariant();
        var worktree = Path.Combine(root, "run-1");
        var mapped = Path.Combine(worktree, "out", "app.tests.dll");
        var source = Path.Combine(root, "Run-1", "out", "app.tests.dll");
        var map = new CFactory.Core.TestImpact.ResolvedAssemblies([mapped], [], [], []);
        Assert.NotEqual(mapped, source);
        Assert.Equal(mapped, source.ToLowerInvariant());
        var trx = new FinalTrxProducer(source.ToLowerInvariant(), includeAbsoluteCodeBase ? source : Path.GetFileName(source), "app.tests");
        Assert.Null(trx.ResolvePath(map, worktree));
    }

    [Fact]
    public void Capture_never_creates_artifacts_inside_candidate()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var nested = root.CreateSubdirectory("cache");
            Assert.Null(FinalCommandTrx.TryCreate(root.FullName, root.FullName));
            Assert.Null(FinalCommandTrx.TryCreate(root.FullName, nested.FullName));
            Assert.Empty(root.EnumerateFiles("*", SearchOption.AllDirectories));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("two-failures")] [InlineData("duplicate-message")] [InlineData("other-namespace")]
    [InlineData("no-definitions")] [InlineData("unknown-id")] [InlineData("duplicate-id")] [InlineData("no-method")]
    [InlineData("dtd")] [InlineData("too-many-lines")] [InlineData("line-too-long")] [InlineData("too-large")]
    public void Unsupported_report_is_not_repair_evidence(string mode)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var candidate = root.CreateSubdirectory("repo");
            using var channel = FinalCommandTrx.TryCreate(candidate.FullName, root.FullName);
            Assert.NotNull(channel);
            var message = mode switch { "too-many-lines" => string.Join("\n", Enumerable.Repeat("x", 100)),
                "line-too-long" => new string('x', 2001), _ => "assertion" };
            var result = $"<UnitTestResult testId='row' testName='Widget' outcome='Failed'><Output><ErrorInfo><Message>{message}</Message>" +
                (mode == "duplicate-message" ? "<Message>other</Message>" : "") + "</ErrorInfo></Output></UnitTestResult>";
            var definition = $"<UnitTest id='{(mode == "unknown-id" ? "other" : "row")}'>{(mode == "no-method" ? "" : "<TestMethod className='Suite' name='Widget'/>")}</UnitTest>";
            var definitions = mode == "no-definitions" ? "" : $"<TestDefinitions>{definition}{(mode == "duplicate-id" ? definition : "")}</TestDefinitions>";
            var xml = (mode == "dtd" ? "<!DOCTYPE TestRun>" : "") +
                $"<TestRun xmlns='{(mode == "other-namespace" ? "urn:other" : "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")}'><Results>" +
                result + (mode == "two-failures" ? result : "") + "</Results>" + definitions + "</TestRun>";
            File.WriteAllText(channel.Path, xml);
            if (mode == "too-large")
            {
                using var outFile = new FileStream(channel.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                outFile.SetLength(4 * 1024 * 1024 + 1);
            }
            Assert.Null(channel.ReadFailure());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void External_channel_supports_in_place_writer_and_imports_only_plain_messages(bool nested)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var repo = root.CreateSubdirectory("repo");
            var temp = root.CreateSubdirectory("repo-temp");
            string path;
            using (var channel = FinalCommandTrx.TryCreate(repo.FullName, temp.FullName))
            {
                Assert.NotNull(channel);
                path = channel.Path;
                if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.Move(path, path + ".moved"));
                File.WriteAllText(path, $"<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><TestDefinitions><UnitTest id='one'><TestMethod className='Suite' name='Check'/></UnitTest></TestDefinitions><Results><UnitTestResult testId='one' testName='Widget' outcome='Failed'><Output><ErrorInfo><Message>{(nested ? "<child>nested</child>" : "plain assertion")}</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>");
                var evidence = channel.ReadFailure();
                if (nested) Assert.Null(evidence);
                else
                {
                    Assert.Equal(["Failed test (TRX): Widget", "plain assertion"], evidence!.Diagnostic);
                    Assert.Equal(["Suite.Check"], evidence.FailedTests);
                }
            }
            Assert.False(File.Exists(path));
        }
        finally { root.Delete(true); }
    }
}
