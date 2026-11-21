using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Jellyfin.Api.Helpers;

/// <summary>
/// Parses the configured transcoding bitrate ladder.
/// The ladder is defined in application configuration (e.g. appsettings.json or the
/// <c>JELLYFIN_</c>-prefixed environment variable form) as:
/// <code>
/// {
///   "Transcoding": {
///     "Ladder": [ 20, 12, 6, 3 ]   // Mbps per transcode variant, highest quality first
///   }
/// }
/// </code>
/// An absent or empty ladder means current behavior (no ladder variants are emitted).
/// </summary>
public static class BitrateLadder
{
    /// <summary>
    /// Configuration section key holding the array of ladder entries.
    /// </summary>
    public const string SectionKey = "Transcoding:Ladder";

    /// <summary>
    /// Ladder entries are Mbps values; keep them in a sane bounded range.
    /// An entry of 0 or below is meaningless and 1000 Mbps (1 Gbps) exceeds any
    /// realistic video transcode, so anything outside [1, 1000] is rejected.
    /// </summary>
    public const int MinMbps = 1;

    /// <summary>
    /// Upper bound for a single ladder entry, in Mbps.
    /// </summary>
    public const int MaxMbps = 1000;

    /// <summary>
    /// Reads and parses the ladder from the given configuration root.
    /// Invalid entries are skipped; duplicates are de-duplicated; the result is
    /// always sorted from highest to lowest Mbps and may be empty.
    /// </summary>
    /// <param name="configuration">The configuration root.</param>
    /// <returns>The parsed ladder entries in Mbps, highest first. Empty when unconfigured.</returns>
    public static IReadOnlyList<int> FromConfiguration(IConfiguration configuration)
    {
        if (configuration is null)
        {
            return Array.Empty<int>();
        }

        var values = configuration.GetSection(SectionKey).GetChildren()
            .Select(c => c.Value)
            .ToList();
        return Parse(values);
    }

    /// <summary>
    /// Parses raw ladder entry strings into a normalized, validated ladder.
    /// Rules: entries must be integers in [MinMbps, MaxMbps]; duplicates and
    /// invalid entries are dropped; output is sorted highest to lowest.
    /// </summary>
    /// <param name="values">Raw configuration values (may contain nulls/whitespace).</param>
    /// <returns>The parsed ladder entries in Mbps, highest first. Empty when nothing valid remains.</returns>
    public static IReadOnlyList<int> Parse(IEnumerable<string?>? values)
    {
        if (values is null)
        {
            return Array.Empty<int>();
        }

        return values
            .Select(ParseEntry)
            .Where(b => b.HasValue)
            .Select(b => b!.Value)
            .Distinct()
            .OrderByDescending(b => b)
            .ToList();
    }

    /// <summary>
    /// Converts a raw configuration value into Mbps for validation purposes.
    /// Exposed for tests that need to mirror the parsing rules.
    /// </summary>
    /// <param name="value">The raw value.</param>
    /// <returns>The parsed Mbps, or null when invalid/out of range.</returns>
    public static int? ParseEntry(string? value)
    {
        if (!int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        return parsed is >= MinMbps and <= MaxMbps ? parsed : null;
    }
}
