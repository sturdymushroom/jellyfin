using System;
using System.Linq;
using System.Threading.Tasks;
using Emby.Server.Implementations.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Server.Implementations.Item;
using MediaBrowser.Controller.Persistence;
using Xunit;
using BaseItemKind = Jellyfin.Data.Enums.BaseItemKind;

namespace Jellyfin.Server.Implementations.Tests.Item;

/// <summary>
/// Unit tests for the <see cref="FuzzySearchService"/> scorer and the end-to-end fuzzy fallback
/// query: typo tolerance, transposition handling, unrelated-term rejection and result caps.
/// </summary>
public sealed class FuzzySearchServiceTests : SqliteDbTestFixture
{
    private static readonly Guid _interstellarId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid _interceptorId = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid _matrixId = Guid.Parse("30000000-0000-0000-0000-000000000003");

    private readonly FuzzySearchService _service;

    public FuzzySearchServiceTests()
    {
        var itemTypeLookup = new ItemTypeLookup();
        _service = new FuzzySearchService(CreateDbContextFactory(), itemTypeLookup);
        var movieTypeName = itemTypeLookup.BaseItemKindNames[BaseItemKind.Movie]!;

        using (var context = CreateDbContext())
        {
            context.BaseItems.Add(CreateMovie(_interstellarId, movieTypeName, "Interstellar"));
            context.BaseItems.Add(CreateMovie(_interceptorId, movieTypeName, "Interceptor"));
            context.BaseItems.Add(CreateMovie(_matrixId, movieTypeName, "The Matrix"));
            context.SaveChanges();
        }
    }

    private static BaseItemEntity CreateMovie(Guid id, string type, string name)
    {
        return new BaseItemEntity
        {
            Id = id,
            Type = type,
            Name = name,
            CleanName = name.ToLowerInvariant(),
            IsVirtualItem = false
        };
    }

    [Fact]
    public void ScoreTerm_TypoInTheMiddleScoresHigh()
    {
        var score = FuzzySearchService.ScoreTerm("intersteller", "Interstellar");

        // The single-letter typo must land well above the fuzzy minimum.
        Assert.True(score > FuzzySearchService.MinScore, $"score {score} should exceed {FuzzySearchService.MinScore}");
        Assert.True(score >= 75f, $"score {score} for a 1-edit match should be high (>= 75)");
    }

    [Fact]
    public void ScoreTerm_UnrelatedTermScoresLow()
    {
        var score = FuzzySearchService.ScoreTerm("zzzz", "Interstellar");

        Assert.True(score < FuzzySearchService.MinScore, $"score {score} should be below {FuzzySearchService.MinScore}");
        Assert.Equal(0f, score);
    }

    [Fact]
    public void ScoreTerm_ExactTokenScoresHundred()
    {
        Assert.Equal(100f, FuzzySearchService.ScoreTerm("interstellar", "Interstellar"));
        Assert.Equal(
            FuzzySearchService.ScoreTerm("the matrix", "The Matrix"),
            FuzzySearchService.ScoreTerm("THE  MATRIX!", "the matrix"));
    }

    [Fact]
    public void ScoreTerm_TranspositionIsOneEdit()
    {
        var transposed = FuzzySearchService.ScoreTerm("recieve", "receive");
        var singleSub = FuzzySearchService.ScoreTerm("receuve", "receive");

        // Both are valid 1-edit matches, so both stay above the fuzzy minimum...
        Assert.True(transposed >= FuzzySearchService.MinScore, $"transposed score {transposed} too low");
        Assert.True(singleSub >= FuzzySearchService.MinScore, $"substitution score {singleSub} too low");
        // ...and the Damerau transposition is treated identically to a simple substitution,
        // i.e. not charged as two edits.
        Assert.Equal(transposed, singleSub, precision: 4);
    }

    [Fact]
    public void DamerauLevenshteinDistance_BasicCases()
    {
        Assert.Equal(0, FuzzySearchService.DamerauLevenshteinDistance("matrix", "matrix", 10));
        Assert.Equal(1, FuzzySearchService.DamerauLevenshteinDistance("reciever", "receiver", 10));
        Assert.Equal(3, FuzzySearchService.DamerauLevenshteinDistance("abc", "xyz", 10));
    }

    [Fact]
    public async Task GetFuzzyResultsAsync_TypoFindsMovieAndRanksItTop()
    {
        var results = await _service.GetFuzzyResultsAsync("intersteller", TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.NotEmpty(results);
        Assert.Equal(_interstellarId, results[0].Id);
        Assert.True(results[0].Score >= FuzzySearchService.MinScore);
        // The unrelated title is not in the candidate pool's fuzzy winners.
        Assert.DoesNotContain(results, r => r.Id.Equals(_matrixId));
    }

    [Fact]
    public async Task GetFuzzyResultsAsync_ExactMatchOutranksNearMiss()
    {
        var results = await _service.GetFuzzyResultsAsync("interstellar", TestContext.Current.CancellationToken).ConfigureAwait(true);

        // Exact match beats the near-miss title for a term that already matches exactly.
        var ranked = results.Where(r => r.Id.Equals(_interstellarId) || r.Id.Equals(_interceptorId)).ToList();
        Assert.Equal(_interstellarId, ranked[0].Id);
    }

    [Fact]
    public async Task GetFuzzyResultsAsync_ShortTermIsRejected()
    {
        var results = await _service.GetFuzzyResultsAsync("ab", TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.Empty(results);
    }
}
