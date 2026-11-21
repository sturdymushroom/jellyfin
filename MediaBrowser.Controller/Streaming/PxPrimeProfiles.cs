using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace MediaBrowser.Controller.Streaming;

/// <summary>
/// PXcache prime: store of per-device records of the exact HLS rendition last
/// transcoded for that device (self-correcting profile). PxPrimeHost reads the
/// freshest record so it pre-generates the same rendition key the device's next
/// real playback will request.
/// </summary>
public static class PxPrimeProfiles
{
    private const string ProfileDirName = "pxprime";
    private const int MaxIntents = 16;
    private const char Quote = '"';
    private static readonly object _lock = new object();
    private static readonly object _intentLock = new object();
    private static readonly Queue<(string DeviceId, Guid ItemId)> _intents = new();
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Gets the baseline fallback replicated from the known TV playback route; used only
    /// before the first real transcode has been observed.
    /// </summary>
    public static PxPrimeProfile Default => new("h265", 800000, "aac", 128000, 360, DateTime.MinValue);

    /// <summary>
    /// Record a PlaybackInfo hover/preview so the prime scheduler can pre-generate
    /// the item for that device while the user is still reading the synopsis.
    /// </summary>
    /// <param name="authHeader">The raw Authorization header (may carry DeviceId).</param>
    /// <param name="embyDeviceId">The X-Emby-DeviceId header value, if any.</param>
    /// <param name="itemId">The hovered item.</param>
    public static void NotifyPlaybackInfo(string? authHeader, string? embyDeviceId, Guid itemId)
    {
        if (itemId.Equals(Guid.Empty))
        {
            return;
        }

        var deviceId = string.IsNullOrWhiteSpace(embyDeviceId) ? null : embyDeviceId.Trim();
        if (string.IsNullOrWhiteSpace(deviceId) && !string.IsNullOrEmpty(authHeader))
        {
            var i = authHeader.IndexOf("DeviceId=", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                i += "DeviceId=".Length;
                var rest = authHeader[i..];
                if (rest.StartsWith(Quote))
                {
                    var end = rest.IndexOf(Quote, 1);
                    if (end > 0)
                    {
                        deviceId = rest[1..end];
                    }
                }
                else
                {
                    var end = rest.IndexOf(',', StringComparison.Ordinal);
                    deviceId = end < 0 ? rest : rest[..end];
                }
            }
        }

        lock (_intentLock)
        {
            _intents.Enqueue((deviceId ?? string.Empty, itemId));
            while (_intents.Count > MaxIntents)
            {
                _intents.Dequeue();
            }
        }
    }

    /// <summary>
    /// Take and clear pending hover intents.
    /// </summary>
    /// <returns>The pending (deviceId, itemId) pairs.</returns>
    public static List<(string DeviceId, Guid ItemId)> DrainIntents()
    {
        lock (_intentLock)
        {
            var list = new List<(string, Guid)>(_intents.Count);
            while (_intents.Count > 0)
            {
                var e = _intents.Dequeue();
                list.Add((e.DeviceId, e.ItemId));
            }

            return list;
        }
    }

    /// <summary>
    /// The recorded rendition for a device, or the freshest overall.
    /// </summary>
    /// <param name="paths">The server application paths.</param>
    /// <param name="deviceId">The device id.</param>
    /// <returns>The device's rendition or the freshest recorded one.</returns>
    public static PxPrimeProfile ForDevice(IServerApplicationPaths paths, string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                var path = GetStorePath(paths);
                if (File.Exists(path))
                {
                    lock (_lock)
                    {
                        var store = JsonSerializer.Deserialize<Dictionary<string, PxPrimeProfile>>(File.ReadAllText(path), _jsonOptions);
                        if (store is not null && store.TryGetValue(deviceId, out var rec))
                        {
                            return rec;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return Latest(paths);
    }

    /// <summary>
    /// Path of the per-device rendition store.
    /// </summary>
    /// <param name="paths">The server application paths.</param>
    /// <returns>The profiles.json path.</returns>
    public static string GetStorePath(IServerApplicationPaths paths)
        => Path.Combine(paths.DataPath, ProfileDirName, "profiles.json");

    /// <summary>
    /// Record the rendition a device just received. Failures are logged and
    /// swallowed — prime targeting is best-effort.
    /// </summary>
    /// <param name="paths">The server application paths.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="deviceId">The id of the device that received the rendition.</param>
    /// <param name="videoCodec">The video codec actually delivered, if known.</param>
    /// <param name="videoBitRate">The video bitrate actually delivered, if known.</param>
    /// <param name="audioCodec">The audio codec actually delivered, if known.</param>
    /// <param name="audioBitRate">The audio bitrate actually delivered, if known.</param>
    /// <param name="maxHeight">The max picture height actually delivered, if known.</param>
    public static void Capture(
        IServerApplicationPaths paths,
        ILogger logger,
        string? deviceId,
        string? videoCodec,
        int? videoBitRate,
        string? audioCodec,
        int? audioBitRate,
        int? maxHeight)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                return;
            }

            lock (_lock)
            {
                var path = GetStorePath(paths);
                Dictionary<string, PxPrimeProfile> store = new(StringComparer.Ordinal);
                if (File.Exists(path))
                {
                    var existing = File.ReadAllText(path);
                    if (existing.Length > 0)
                    {
                        store = JsonSerializer.Deserialize<Dictionary<string, PxPrimeProfile>>(existing, _jsonOptions)
                                ?? new Dictionary<string, PxPrimeProfile>(StringComparer.Ordinal);
                    }
                }

                store[deviceId] = new PxPrimeProfile(
                    videoCodec ?? Default.VideoCodec,
                    videoBitRate,
                    audioCodec ?? Default.AudioCodec,
                    audioBitRate,
                    maxHeight,
                    DateTime.UtcNow);

                var dir = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);
                File.WriteAllText(path, JsonSerializer.Serialize(store, _jsonOptions));
                logger.LogInformation("PXcache: prime profile captured for device {Device}", deviceId);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "PXcache: failed to capture prime profile for {Device}", deviceId);
        }
    }

    /// <summary>
    /// The most recently captured rendition across all devices.
    /// </summary>
    /// <param name="paths">The server application paths.</param>
    /// <returns>The most recent rendition, or the baseline fallback.</returns>
    public static PxPrimeProfile Latest(IServerApplicationPaths paths)
    {
        try
        {
            var path = GetStorePath(paths);
            if (!File.Exists(path))
            {
                return Default;
            }

            lock (_lock)
            {
                var store = JsonSerializer.Deserialize<Dictionary<string, PxPrimeProfile>>(File.ReadAllText(path), _jsonOptions);
                PxPrimeProfile? best = null;
                if (store is not null)
                {
                    foreach (var p in store.Values)
                    {
                        if (best is null || p.UpdatedAtUtc > best.UpdatedAtUtc)
                        {
                            best = p;
                        }
                    }
                }

                return best ?? Default;
            }
        }
        catch
        {
            return Default;
        }
    }

    /// <summary>
    /// Rendition recorded for a device.
    /// </summary>
    /// <param name="VideoCodec">The output video codec the device received.</param>
    /// <param name="VideoBitRate">The output video bitrate the device received.</param>
    /// <param name="AudioCodec">The output audio codec the device received.</param>
    /// <param name="AudioBitRate">The output audio bitrate the device received.</param>
    /// <param name="MaxHeight">The output video max height the device received.</param>
    /// <param name="UpdatedAtUtc">When this rendition was last observed.</param>
    public sealed record PxPrimeProfile(
        string VideoCodec,
        int? VideoBitRate,
        string AudioCodec,
        int? AudioBitRate,
        int? MaxHeight,
        DateTime UpdatedAtUtc);
}
