using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Extensions;
using Microsoft.EntityFrameworkCore;

using MediaBrowser.Controller.Persistence;

namespace Jellyfin.Server.Implementations.Item;

/// <summary>
/// Bounded fuzzy-search fallback for typo-tolerant matching over item names.
///
/// Runs only when the exact/substring search returns few results. The candidate set is a cheap
/// SQL prefilter (LIKE substring match on the normalized name OR the common item types), capped
/// at <see cref="CandidateLimit"/> rows; the expensive Damerau-Levenshtein scoring then runs in
/// memory over the normalized tokens of those candidates only. Callers must keep the fuzzy
/// scores below the exact-search scoring tiers so exact results always outrank fuzzy ones.
/// </summary>
#pragma warning disable CA1812 // Instantiated via DI
public sealed class FuzzySearchService
{
    /// <summary>Maximum number of fuzzy results returned.</summary>
    public const int MaxResults = 20;

    /// <summary>Maximum number of candidate rows pulled from the database.</summary>
    public const int CandidateLimit = 5000;

    /// <summary>Minimum search term length before fuzzy matching is attempted.</summary>
    public const int MinSearchTermLength = 3;

    /// <summary>Minimum normalized score (0-100) for a fuzzy match to be returned.</summary>
    public const float MinScore = 25f;

    private readonly IDbContextFactory<JellyfinDbContext> _dbProvider;
    private readonly IItemTypeLookup _itemTypeLookup;

    /// <summary>
    /// Initializes a new instance of the <see cref="FuzzySearchService"/> class.
    /// </summary>
    /// <param name="dbProvider">The database context factory.</param>
    /// <param name="itemTypeLookup">Maps item kinds to their stored type names.</param>
    public FuzzySearchService(IDbContextFactory<JellyfinDbContext> dbProvider, IItemTypeLookup itemTypeLookup)
    {
        _dbProvider = dbProvider;
        _itemTypeLookup = itemTypeLookup;
    }

    /// <summary>Stored type name for movies, used by the candidate-set prefilter.</summary>
    private string MovieTypeName => _itemTypeLookup.BaseItemKindNames[BaseItemKind.Movie];

    /// <summary>Stored type name for series, used by the candidate-set prefilter.</summary>
    private string SeriesTypeName => _itemTypeLookup.BaseItemKindNames[BaseItemKind.Series];

    /// <summary>Stored type name for episodes, used by the candidate-set prefilter.</summary>
    private string EpisodeTypeName => _itemTypeLookup.BaseItemKindNames[BaseItemKind.Episode];

    /// <summary>
    /// Scores a single search term against a single item name, fully in memory (no database).
    /// Both inputs are normalized (lowercase, diacritics and punctuation removed) and tokenized.
    /// Each term token is matched against the best name token; the result is the average of the
    /// per-token best matches, expressed as 0-100. Exact token equality scores 100; a token
    /// within the bounded edit distance scores proportionally; anything beyond the allowed
    /// distance contributes 0.
    /// </summary>
    /// <param name="searchTerm">The raw or pre-normalized search term.</param>
    /// <param name="itemName">The raw or pre-normalized item name.</param>
    /// <returns>A score from 0 to 100, where higher is a better fuzzy match.</returns>
    public static float ScoreTerm(string searchTerm, string itemName)
    {
        var termTokens = Tokenize(searchTerm);
        if (termTokens.Count == 0)
        {
            return 0f;
        }

        var nameTokens = Tokenize(itemName);
        if (nameTokens.Count == 0)
        {
            return 0f;
        }

        float total = 0f;
        foreach (var termToken in termTokens)
        {
            float best = 0f;
            foreach (var nameToken in nameTokens)
            {
                float candidate;
                if (string.Equals(termToken, nameToken, StringComparison.Ordinal))
                {
                    candidate = 100f;
                }
                else
                {
                    var allowed = AllowedDistance(termToken);
                    var distance = DamerauLevenshteinDistance(termToken, nameToken, allowed + 1);
                    if (distance <= allowed)
                    {
                        var maxLen = Math.Max(termToken.Length, nameToken.Length);
                        // Exact token equality is the only way to reach 100; a 1-edit match on a
                        // long token stays comfortably high, a 1-edit match on a short token is
                        // penalized for the higher chance of coincidence.
                        candidate = 100f * (1f - (distance / (float)maxLen));
                        if (candidate < MinScore)
                        {
                            candidate = 0f;
                        }
                    }
                    else
                    {
                        candidate = 0f;
                    }
                }

                if (candidate > best)
                {
                    best = candidate;
                }
            }

            total += best;
        }

        return total / termTokens.Count;
    }

    /// <summary>
    /// Maximum bounded distance for Damerau-Levenshtein comparisons: at most 2 edits for tokens
    /// of length 6 or less, at most 3 edits for longer tokens.
    /// </summary>
    /// <param name="token">The token being compared.</param>
    /// <returns>The allowed edit distance.</returns>
    public static int AllowedDistance(string token) => token.Length <= 6 ? 2 : 3;

    /// <summary>
    /// Runs the bounded fuzzy fallback for a search term: pulls a cheap candidate set from the
    /// database, scores it in memory, and returns the top <see cref="MaxResults"/> item ids with
    /// their normalized 0-100 scores. Only scores of <see cref="MinScore"/> or higher are kept.
    /// </summary>
    /// <param name="searchTerm">The raw search term.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Item ids ordered by descending fuzzy score, capped at <see cref="MaxResults"/>.</returns>
    public async Task<IReadOnlyList<(Guid Id, float Score)>> GetFuzzyResultsAsync(string searchTerm, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(searchTerm) || searchTerm.Trim().Length < MinSearchTermLength)
        {
            return [];
        }

        var normalized = Normalize(searchTerm);
        if (normalized.Length == 0)
        {
            return [];
        }

        var dbContext = await _dbProvider.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (dbContext.ConfigureAwait(false))
        {
            // Cheap SQL prefilter: anything whose normalized name substring-matches the term, or
            // the common media item types (a typo'd term naturally falls in here), bounded by a
            // row limit so scoring cost is O(CandidateLimit) in the worst case. Normalization
            // already stripped punctuation, so LIKE wildcards cannot survive in the term.
            var like = "%" + normalized + "%";

            var candidates = await dbContext.BaseItems
                .AsNoTracking()
                .Where(e => !e.IsVirtualItem && e.Id != Guid.Empty)
                .Where(e => EF.Functions.Like(e.CleanName!, like)
                    || e.Type == MovieTypeName
                    || e.Type == SeriesTypeName
                    || e.Type == EpisodeTypeName)
                .Select(e => new { e.Id, e.CleanName, e.Type })
                .Take(CandidateLimit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var scored = new List<(Guid Id, float Score)>(candidates.Count);
            foreach (var candidate in candidates)
            {
                var score = ScoreTerm(normalized, candidate.CleanName ?? string.Empty);
                if (score >= MinScore)
                {
                    scored.Add((candidate.Id, score));
                }
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Id)
                .Take(MaxResults)
                .ToList();
        }
    }

    private static string Normalize(string input)
        => (input ?? string.Empty).GetCleanValue();

    private static List<string> Tokenize(string input)
    {
        var normalized = Normalize(input);
        if (normalized.Length == 0)
        {
            return [];
        }

        var tokens = new List<string>();
        foreach (var token in normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length > 0)
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    /// <summary>
    /// Bounded Damerau-Levenshtein distance (insertions, deletions, substitutions and adjacen
    /// transpositions). The <paramref name="maxDistance"/> cutoff lets the DP bail out early
    /// once the distance provably exceeds it; the returned distance may then be a loose lower
    /// bound equal to <paramref name="maxDistance"/>. Treat any value at or below the allowed
    /// distance as valid; the allowed distance must be strictly less than the cutoff.
    /// </summary>
    /// <param name="first">The first token.</param>
    /// <param name="second">The second token.</param>
    /// <param name="maxDistance">Cutoff boundary (exclusive for validity).</param>
    /// <returns>A distance value not exceeding <paramref name="maxDistance"/>, or the cutoff itself.</returns>
    public static int DamerauLevenshteinDistance(string first, string second, int maxDistance)
    {
        if (maxDistance < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDistance));
        }

        if (first.Length == 0)
        {
            return Math.Min(second.Length, maxDistance);
        }

        if (second.Length == 0)
        {
            return Math.Min(first.Length, maxDistance);
        }

        // Length difference alone bounds the distance from below.
        if (Math.Abs(first.Length - second.Length) >= maxDistance)
        {
            return maxDistance;
        }

        var firstChars = first;
        var secondChars = second;

        // Optimal string alignment (Damerau-Levenshtein): keep three rolling rows so the
        // transposition step can reference the cell at (i-2, j-2).
        var rowTwoBack = new int[secondChars.Length + 1];   // row i-2 (never read for i < 2)
        var rowOneBack = new int[secondChars.Length + 1];   // row i-1
        var currentRow = new int[secondChars.Length + 1];   // row i

        // Entry initialization: row 0 is the i-1 row for i=1.
        for (var j = 0; j <= secondChars.Length; j++)
        {
            rowOneBack[j] = j;
        }

        for (var i = 1; i <= firstChars.Length; i++)
        {
            currentRow[0] = i;
            var rowMin = i;

            for (var j = 1; j <= secondChars.Length; j++)
            {
                var cost = firstChars[i - 1] == secondChars[j - 1] ? 0 : 1;
                var value = Math.Min(
                    Math.Min(
                        currentRow[j - 1] + 1,          // insertion
                        rowOneBack[j] + 1),             // deletion  (row i-1)
                    rowOneBack[j - 1] + cost);          // substitution (row i-1)

                // Adjacent transposition, referencing row i-2 (only defined for i >= 2, j >= 2).
                if (i > 1 && j > 1
                    && firstChars[i - 1] == secondChars[j - 2]
                    && firstChars[i - 2] == secondChars[j - 1])
                {
                    value = Math.Min(value, rowTwoBack[j - 2] + 1);
                }

                if (value < rowMin)
                {
                    rowMin = value;
                }

                currentRow[j] = value;
            }

            if (rowMin >= maxDistance)
            {
                // Every entry in this row (and all later rows) is at least maxDistance.
                return maxDistance;
            }

            // Roll the rows: row i-1 becomes i-2, row i becomes i-1, and the old i-2 buffer
            // becomes the writable row for the next iteration.
            (rowTwoBack, rowOneBack, currentRow) = (rowOneBack, currentRow, rowTwoBack);
        }

        return Math.Min(rowOneBack[secondChars.Length], maxDistance);
    }
}

#pragma warning restore CA1812
