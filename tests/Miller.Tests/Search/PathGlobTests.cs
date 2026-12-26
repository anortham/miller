using System.Diagnostics;
using Miller.Core.Search;
using Miller.Indexing;
using Xunit;

namespace Miller.Tests.Search;

public sealed class PathGlobTests
{
    [Theory]
    [InlineData("src/app.cs", "src/app.cs", true)]
    [InlineData("src/app.cs", "src/app.css", false)]
    [InlineData("src/*.cs", "src/app.cs", true)]
    [InlineData("src/*.cs", "src/sub/app.cs", false)]
    [InlineData("src/**.cs", "src/sub/app.cs", true)]
    [InlineData("src/**/app.cs", "src/a/b/app.cs", true)]
    [InlineData("src/a?p.cs", "src/app.cs", true)]
    [InlineData("src?app.cs", "src/app.cs", false)]
    [InlineData("a+(b).cs", "a+(b).cs", true)]
    [InlineData("*", "", true)]
    [InlineData("", "", true)]
    [InlineData("", "a", false)]
    [InlineData("SRC/*", "src/app.cs", false)]
    public void IsMatch_FollowsTheSharedGlobRules(string pattern, string path, bool expected) =>
        Assert.Equal(expected, new PathGlob(pattern).IsMatch(path));

    [Fact]
    public void RepeatedStars_OnALongNonMatchingPath_FinishQuickly()
    {
        string path = "deep/" + new string('a', 180) + ".json";
        string pattern = string.Concat(Enumerable.Repeat("*a", 12)) + "*b";
        var elapsed = Stopwatch.StartNew();

        Assert.False(PatternPathGlobMatcher.Compile(pattern)(path));

        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
    }
}
