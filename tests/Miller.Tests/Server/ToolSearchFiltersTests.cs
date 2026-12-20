using Miller.Server.Tools;
using Xunit;

namespace Miller.Tests.Server;

public sealed class ToolSearchFiltersTests
{
    [Fact]
    public void Allows_PathologicalGlobAgainstLongPath()
    {
        ToolSearchFilters filters = ToolSearchFilters.Parse(
            "**a**a**a**a**a**a**a**a**a**a**b",
            language: null);

        Assert.False(filters.Allows(new string('a', 2_000), "csharp"));
    }

    [Fact]
    public void Allows_LongPatternAndPath()
    {
        string pattern = new string('*', 2_000);
        ToolSearchFilters filters = ToolSearchFilters.Parse(pattern, language: null);

        Assert.True(filters.Allows(new string('a', 2_000), "csharp"));
    }
}
