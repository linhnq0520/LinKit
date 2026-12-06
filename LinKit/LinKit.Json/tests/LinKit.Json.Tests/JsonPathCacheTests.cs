using LinKit.Json;
using Xunit;

namespace LinKit.Json.Tests;

/// <summary>
/// The string overloads of the path accessors all funnel through <see cref="JsonPath.Parse"/>, so repeated paths must
/// be parsed once.
/// </summary>
public sealed class JsonPathCacheTests
{
    [Fact]
    public void ParseReturnsTheSameInstanceForRepeatedPath()
    {
        JsonPath first = JsonPath.Parse("$.items[0].name");
        JsonPath second = JsonPath.Parse("$.items[0].name");

        Assert.Same(first, second);
    }

    [Fact]
    public void ParseDistinguishesDifferentPaths()
    {
        Assert.NotSame(JsonPath.Parse("$.a"), JsonPath.Parse("$.b"));
    }

    [Fact]
    public void LongPathsAreNotCachedButStillParse()
    {
        string longPath = "$." + new string('a', 200);
        JsonPath first = JsonPath.Parse(longPath);
        JsonPath second = JsonPath.Parse(longPath);

        Assert.NotSame(first, second);
        Assert.Equal(longPath, first.ToString());
    }
}
