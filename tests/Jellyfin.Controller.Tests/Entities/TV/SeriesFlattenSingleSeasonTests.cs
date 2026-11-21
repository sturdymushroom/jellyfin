using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Controller.Tests.Entities.TV;

/// <summary>
/// Tests the decision logic for flattening single-season series.
/// </summary>
public class SeriesFlattenSingleSeasonTests
{
    [Theory]
    [InlineData(1, true, true)]
    [InlineData(2, true, false)]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(3, false, false)]
    public void ShouldFlattenSingleSeason_FlagAndSeasonCountDriveDecision(int seasonCount, bool flattenOption, bool expected)
    {
        Assert.Equal(expected, Series.ShouldFlattenSingleSeason(seasonCount, flattenOption));
    }

    [Fact]
    public void ShouldFlattenSingleSeason_ExactSingleSeasonOnly()
    {
        Assert.True(Series.ShouldFlattenSingleSeason(1, true));
        Assert.False(Series.ShouldFlattenSingleSeason(2, true));
    }
}
