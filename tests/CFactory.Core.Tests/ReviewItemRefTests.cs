using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReviewItemRefTests
{
    [Theory]
    [InlineData("12:3", 12L, ReviewItemKind.Finding, 3, null)]
    [InlineData("7:criterion:AC1", 7L, ReviewItemKind.Criterion, null, "AC1")]
    [InlineData("9:error", 9L, ReviewItemKind.Error, null, null)]
    public void Parses_and_round_trips_all_three_kinds(string text, long id, ReviewItemKind kind, int? index, string? criterion)
    {
        var parsed = ReviewItemRef.Parse(text);

        Assert.Equal(new ReviewItemRef(id, kind, index, criterion), parsed);
        Assert.Equal(text, parsed!.ToString());
    }

    [Theory]
    [InlineData("12")]
    [InlineData("x:1")]
    [InlineData("12:criterion:")]
    [InlineData("12:foo")]
    [InlineData("")]
    public void Malformed_text_gives_null(string text) => Assert.Null(ReviewItemRef.Parse(text));
}
