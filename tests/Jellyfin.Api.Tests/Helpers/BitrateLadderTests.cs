using System.Collections.Generic;
using System.Linq;
using Jellyfin.Api.Helpers;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Jellyfin.Api.Tests.Helpers;

public static class BitrateLadderTests
{
    [Theory]
    [InlineData(null, new int[0])] // unconfigured
    [InlineData("5", new[] { 5 })]
    [InlineData("10 20 5", new int[0])] // not array entries — single bad value ignored
    public static void Parse_HandlesCommonValues(string? value, int[] expected)
    {
        List<string?> values = value is null ? new() { null } : new() { value };
        Assert.Equal(expected, BitrateLadder.Parse(values));
    }

    [Fact]
    public static void Parse_EmptyAndWhitespaceYieldEmpty()
    {
        Assert.Empty(BitrateLadder.Parse(new HashSet<string?> { string.Empty, "   ", string.Empty }));
        Assert.Empty(BitrateLadder.Parse(null));
    }

    [Fact]
    public static void Parse_SortsDescendingAndDeduplicates()
    {
        Assert.Equal(new[] { 20, 12, 6, 3 }, BitrateLadder.Parse(new HashSet<string?> { "6", "20", "3", "12", "20", "6", "3" }));
    }

    [Fact]
    public static void Parse_RejectsInvalidAndOutOfRangeEntries()
    {
        Assert.Empty(BitrateLadder.Parse(new HashSet<string?> { "abc", "0", "-4", "1x", "5.5", "1001" }));
        Assert.Equal(new[] { 1000, 1 }, BitrateLadder.Parse(new HashSet<string?> { "1000", "1" }));
    }

    [Fact]
    public static void Parse_TrimsWhitespace()
    {
        Assert.Equal(new[] { 8, 4 }, BitrateLadder.Parse(new HashSet<string?> { " 8 ", "4" }));
    }

    [Fact]
    public static void ParseEntry_SingleEntry()
    {
        Assert.Equal(10, BitrateLadder.ParseEntry("10"));
        Assert.Equal(10, BitrateLadder.ParseEntry("  10 "));
        Assert.Null(BitrateLadder.ParseEntry("10x"));
        Assert.Null(BitrateLadder.ParseEntry("-1"));
        Assert.Null(BitrateLadder.ParseEntry("1001"));
        Assert.Null(BitrateLadder.ParseEntry(null));
    }

    [Fact]
    public static void FromConfiguration_BindsSectionAndNormalizes()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Transcoding:Ladder:0"] = "6",
                ["Transcoding:Ladder:1"] = "20",
                ["Transcoding:Ladder:2"] = "bad",
                ["Transcoding:Ladder:3"] = "3",
                ["Transcoding:Ladder:4"] = "20"
            })
            .Build();
        Assert.Equal(new[] { 20, 6, 3 }, BitrateLadder.FromConfiguration(configuration));
    }

    [Fact]
    public static void FromConfiguration_MissingSectionIsEmpty()
    {
        var configuration = new ConfigurationBuilder().Build();
        Assert.Empty(BitrateLadder.FromConfiguration(configuration));
        Assert.Empty(BitrateLadder.FromConfiguration(null!));
    }
}
