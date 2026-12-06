using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class AlreadySatisfiedClaimTests
{
    private const string Claim = """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"code.txt","line":1,"observation":"behavior","verification":"suite"}]}""";

    [Fact]
    public void Every_owned_criterion_needs_a_complete_unique_claim()
    {
        Assert.NotNull(AlreadySatisfiedClaim.Parse(Claim, ["AC1"], false));
        Assert.Null(AlreadySatisfiedClaim.Parse(Claim, ["AC1", "AC2"], false));
        Assert.Null(AlreadySatisfiedClaim.Parse(Claim.Replace("AC1", "AC9"), ["AC1"], false));
        Assert.Null(AlreadySatisfiedClaim.Parse(Claim.Replace("\"line\":1", "\"line\":\"one\""), ["AC1"], false));
        Assert.Null(AlreadySatisfiedClaim.Parse(Claim.Replace("\"suite\"", "\" \""), ["AC1"], false));
        Assert.Null(AlreadySatisfiedClaim.Parse(Claim, ["AC1"], true));
    }

    [Fact]
    public void Repository_evidence_requires_a_real_in_scope_file_and_line()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-satisfaction-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "code.txt"), "first\nsecond\n");
            var item = new SatisfactionEvidence("AC1", "code.txt", 2, "behavior", "suite");
            Assert.True(AlreadySatisfiedClaim.SourcesExist(root, [item]));
            Assert.False(AlreadySatisfiedClaim.SourcesExist(root, [item with { Line = 3 }]));
            Assert.False(AlreadySatisfiedClaim.SourcesExist(root, [item with { File = "../code.txt" }]));
            Assert.False(AlreadySatisfiedClaim.SourcesExist(root, [item with { File = ".git/config" }]));
            Assert.False(AlreadySatisfiedClaim.SourcesExist(root, [item with { File = "missing.txt" }]));
            var spec = new Specification(1, SpecificationOutcome.Clear, "", [new Criterion("AC1", "behavior", null, CriterionCheck.Test, null)], [], []);
            var results = new[] { new VerifyResult("suite", true, 0, TimeSpan.Zero) };
            Assert.False(AlreadySatisfiedClaim.VerificationExists(root, [item], spec, results));
            var withTest = item with { VerificationFile = "code.txt", VerificationLine = 1, Command = "suite" };
            Assert.True(AlreadySatisfiedClaim.VerificationExists(root, [withTest], spec, results));
            Assert.False(AlreadySatisfiedClaim.VerificationExists(root, [withTest with { Command = "unknown" }], spec, results));
            Assert.False(AlreadySatisfiedClaim.VerificationExists(root, [withTest with { VerificationFile = "missing.txt" }], spec, results));
            Assert.False(AlreadySatisfiedClaim.VerificationExists(root, [withTest], spec, [new VerifyResult("suite", false, 1, TimeSpan.Zero)]));
        }
        finally { Directory.Delete(root, true); }
    }
}
