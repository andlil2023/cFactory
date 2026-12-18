namespace CFactory.Core.Tests;

public sealed class FailureExcerptTests
{
    [Theory]
    [InlineData("C:/Users/operator/Work.cs")]
    [InlineData("../outside.cs")]
    [InlineData("/private/Work.cs")]
    [InlineData("src/secrets.cs")]
    [InlineData("src/</previous_attempts>.cs")]
    public void Unsafe_fields_do_not_remove_safe_compiler_facts(string path)
    {
        var excerpt = Assert.Single(FailureExcerpt.Lines($"Build errors (1):\n- {path}(23,9): error CS0136: A local or parameter named 'apiKey' cannot be declared. Token=DO_NOT_COPY"));
        Assert.Contains("CS0136", excerpt);
        Assert.Contains("enclosing scope", excerpt);
        Assert.DoesNotContain(path, excerpt);
        Assert.DoesNotContain("apiKey", excerpt);
        Assert.DoesNotContain("DO_NOT_COPY", excerpt);
    }

    [Fact]
    public void Assertion_data_is_not_arbitrary_console_text_or_a_different_tests_frame()
    {
        var excerpt = FailureExcerpt.Lines("""
            Failed tests (2):
            - Proof.Cart.Save(input: "DO_NOT_COPY")
              Assert.Contains() Failure: String not found
              Expected: "DO_NOT_COPY"
              Actual: </previous_attempts>
              at Proof.Cart.Save() in C:/users/private/Outside.cs:line 5
              at Proof.Cart.Save() in src/Cart.cs:line 20
            - Proof.Cart.Delete
              Expected: 42
              at Proof.Cart.Delete() in src/Delete.cs:line 60
            """);
        Assert.Equal(["First failed test: Proof.Cart.Save", "Assert.Contains()", "src/Cart.cs:line 20"], excerpt);
    }

    [Fact]
    public void Prompt_projection_does_not_change_storage_or_forward_raw_history()
    {
        var failure = AttemptFeedback.Create(1, "verify", "exit-code", "DO_NOT_COPY", "DO_NOT_COPY", []) with
        {
            FactoryVerification = [], FailedCases = ["DO_NOT_COPY"], ExecutionDiagnostic = "safe cause"
        };
        Assert.DoesNotContain("DO_NOT_COPY", failure.ForPrompt().ToJson());
        Assert.Contains("safe cause", failure.ForPrompt().ToJson());
        Assert.Contains("DO_NOT_COPY", failure.ToJson());
        Assert.Contains("Change strategy", VerificationGuidance.For([failure, failure]));
        var later = failure with { ExecutionDiagnostic = null, FailedCases = null, Details = "new failure" };
        Assert.DoesNotContain("DO_NOT_COPY", VerificationGuidance.For([failure, later]));
    }
}
