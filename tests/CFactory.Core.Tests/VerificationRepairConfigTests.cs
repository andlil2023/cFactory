using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class VerificationRepairConfigTests
{
    [Fact]
    public void Benchmarks_capture_and_compare_the_repair_budget()
    {
        var directory = Path.Combine(Path.GetTempPath(), "cfactory-missing-" + Guid.NewGuid().ToString("N"));
        var snapshot = BenchConfigSnapshot.Capture(new FactoryConfig(), directory, "test");
        Assert.Equal(3, snapshot.MaxVerifyRepairs);
        Assert.Equal(snapshot.MaxVerifyRepairs, BenchConfigSnapshot.FromJson(snapshot.ToJson()).MaxVerifyRepairs);
        var difference = Assert.Single(BenchReport.ConfigDifferences(snapshot, snapshot with { MaxVerifyRepairs = 0 }));
        Assert.Equal("maxVerifyRepairs", difference.Field);
    }

    [Fact]
    public void Older_benchmark_snapshots_default_to_no_repair_passes()
    {
        var snapshot = BenchConfigSnapshot.FromJson("""
            {"models":{},"reviewers":[],"maxAttempts":3,"maxTasks":8,"maxReplans":1,"rulesHash":"a","version":"old"}
            """);
        Assert.Equal(0, snapshot.MaxVerifyRepairs);
    }
}
