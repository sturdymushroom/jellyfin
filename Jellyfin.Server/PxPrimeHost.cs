using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Security;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Server;

/// <summary>
/// PXcache prime: when the server is idle, pre-generate the HLS rendition that
/// the most recently active device actually received, for the items most likely
/// to be played next. The rendition params come from PxPrimeProfiles (written by
/// TranscodeManager at every completed transcode) — self-correcting: if the
/// client ever renegotiates to different params, prime follows automatically.
/// </summary>
public sealed class PxPrimeHost : BackgroundService
{
    private readonly ILogger<PxPrimeHost> _logger;
    private readonly IServerApplicationHost _appHost;
    private readonly ILibraryManager _libraryManager;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly ISessionManager _sessionManager;
    private readonly IUserManager _userManager;
    private readonly IAuthenticationManager _authenticationManager;
    private readonly IHttpClientFactory _httpClientFactory;

    private readonly HashSet<string> _completedRenditions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _retryAfter = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private const int FailureCooldownMinutes = 2;
    private const int PrimeItemBudgetMinutes = 10;
    private readonly SemaphoreSlim _primeSlots = new(2, 2);
    private string? _apiKey;

    /// <summary>
    /// Initializes a new instance of the <see cref="PxPrimeHost"/> class.
    /// </summary>
    public PxPrimeHost(
        ILogger<PxPrimeHost> logger,
        IServerApplicationHost appHost,
        IServerConfigurationManager serverConfigurationManager,
        ILibraryManager libraryManager,
        ISessionManager sessionManager,
        IUserManager userManager,
        IAuthenticationManager authenticationManager,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _appHost = appHost;
        _serverConfigurationManager = serverConfigurationManager;
        _libraryManager = libraryManager;
        _sessionManager = sessionManager;
        _userManager = userManager;
        _authenticationManager = authenticationManager;
        _httpClientFactory = httpClientFactory;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("PXPRIME_DISABLED"), "1", StringComparison.Ordinal))
        {
            _logger.LogInformation("PXcache: prime host disabled (PXPRIME_DISABLED=1)");
            return;
        }

        if (!int.TryParse(Environment.GetEnvironmentVariable("PXPRIME_TICK_SECONDS"), out var tick) || tick < 15)
        {
            tick = 60;
        }

        // 2 s poll: hover intents prime within seconds; the DatePlayed idle scan
        // keeps its own PXPRIME_TICK_SECONDS cadence.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var nextIdleScan = DateTime.MinValue;
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var intents = PxPrimeProfiles.DrainIntents();
                if (intents.Count > 0)
                {
                    StartPrimeBatch(intents, stoppingToken);
                }
                else if (DateTime.UtcNow >= nextIdleScan)
                {
                    await PrimeTickAsync(stoppingToken).ConfigureAwait(false);
                    nextIdleScan = DateTime.UtcNow.AddSeconds(tick);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PXcache: prime tick failed");
            }
        }
    }

    /// <summary>
    /// Prime the items a device just hovered (PlaybackInfo), using that device's
    /// captured rendition so the cache key matches its next real request.
    /// </summary>
    /// <summary>
    /// Queue hover/preview primes without ever blocking the scheduler loop: each item
    /// runs in its own background slot so a hung or slow transcode can never starve
    /// a fresh hover.
    /// </summary>
    private void StartPrimeBatch(List<(string DeviceId, Guid ItemId)> intents, CancellationToken stoppingToken)
    {
        if (_sessionManager.Sessions.Any(s => s.NowPlayingItem is not null))
        {
            return; // real playback first, always
        }

        foreach (var (deviceId, itemId) in intents)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var item = _libraryManager.GetItemById(itemId);
            if (item is not Video video)
            {
                continue;
            }

            if (_sessionManager.Sessions.Any(s => s.NowPlayingItem is not null))
            {
                return; // re-check: a real playback beats prime, always
            }

            _logger.LogInformation(
                "PXcache: hover prime requested for {Item} (device {Device})",
                video.Name,
                string.IsNullOrEmpty(deviceId) ? "default" : deviceId);

            StartPrimeItemAsync(video, deviceId, stoppingToken);
        }
    }

    /// <summary>
    /// Run one item prime in a background slot with a hard budget so the scheduler
    /// loop stays responsive to hovers no matter what the self-requests do.
    /// </summary>
    private void StartPrimeItemAsync(Video video, string deviceId, CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        var paths = _serverConfigurationManager.ApplicationPaths;
        var profile = PxPrimeProfiles.ForDevice(paths, deviceId);
        var renditionKey = $"{video.Id}:{profile.VideoCodec}:{profile.VideoBitRate}:{profile.AudioCodec}:{profile.AudioBitRate}:{profile.MaxHeight}";

        lock (_completedRenditions)
        {
            if (_completedRenditions.Contains(renditionKey) || _inFlight.Contains(renditionKey))
            {
                _logger.LogInformation("PXcache: prime already warm for {Item} (skip)", video.Name);
                return;
            }

            _inFlight.Add(renditionKey);
        }

        _ = Task.Run(async () =>
        {
            await _primeSlots.WaitAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                var apiKey = await EnsureApiKeyAsync(stoppingToken).ConfigureAwait(false);
                if (apiKey is null)
                {
                    return;
                }

                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromMinutes(PrimeItemBudgetMinutes));
                await PrimeItemAsync(video, profile, apiKey, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("PXcache: prime budget exceeded for {Item}", video.Name);
            }
            catch (Exception ex)
            {
                _logger.LogInformation("PXcache: prime aborted for {Item}: {Message}", video.Name, ex.Message);
            }
            finally
            {
                _primeSlots.Release();
                lock (_completedRenditions)
                {
                    _inFlight.Remove(renditionKey);
                }
            }
        }, stoppingToken);
    }

    private async Task PrimeTickAsync(CancellationToken cancellationToken)
    {
        // Idle gate: never compete with real playback.
        if (_sessionManager.Sessions.Any(s => s.NowPlayingItem is not null))
        {
            return;
        }

        if (!int.TryParse(Environment.GetEnvironmentVariable("PXPRIME_MAX_ITEMS"), out var maxItems) || maxItems < 1)
        {
            maxItems = 3;
        }

        var profile = PxPrimeProfiles.Latest(_serverConfigurationManager.ApplicationPaths);
        var apiKey = await EnsureApiKeyAsync(cancellationToken).ConfigureAwait(false);
        if (apiKey is null)
        {
            return;
        }

        var primed = 0;
        foreach (var user in _userManager.GetUsers())
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                MediaTypes = [MediaType.Video],
                OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
                Limit = maxItems,
                Recursive = true
            });

            foreach (var item in items.OfType<BaseItem>())
            {
                if (cancellationToken.IsCancellationRequested || primed >= maxItems)
                {
                    return;
                }

                // Re-check the idle gate before every item: a real playback beats prime, always.
                if (_sessionManager.Sessions.Any(s => s.NowPlayingItem is not null))
                {
                    return;
                }

                if (item is not Video v)
                {
                    continue;
                }

                try
                {
                    var profileKey = $"{v.Id}:{profile.VideoCodec}:{profile.VideoBitRate}:{profile.AudioCodec}:{profile.AudioBitRate}:{profile.MaxHeight}";
                    var already = false;
                    lock (_completedRenditions)
                    {
                        already = _completedRenditions.Contains(profileKey) || _inFlight.Contains(profileKey);
                    }

                    if (already)
                    {
                        primed++;
                    }
                    else
                    {
                        StartPrimeItemAsync(v, string.Empty, cancellationToken);
                        primed++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "PXcache: prime skipped for {Item}", item.Name);
                }
            }
        }

        if (primed > 0)
        {
            _logger.LogInformation("PXcache: prime pass generated {Count} rendition(s) ({VideoCodec}/{VideoBitRate}/{MaxHeight})", primed, profile.VideoCodec, profile.VideoBitRate, profile.MaxHeight);
        }
    }

    private async Task<bool> PrimeItemAsync(BaseItem item, PxPrimeProfiles.PxPrimeProfile profile, string apiKey, CancellationToken cancellationToken)
    {
        var baseUrl = $"http://127.0.0.1:{_appHost.HttpPort}";
        var masterUrl = $"{baseUrl}/Videos/{item.Id}/master.m3u8?DeviceId=pxprime&MediaSourceId={item.Id}&VideoCodec={Uri.EscapeDataString(profile.VideoCodec)}&AudioCodec={Uri.EscapeDataString(profile.AudioCodec)}";

        if (profile.VideoBitRate is int vb && vb > 0)
        {
            masterUrl += $"&VideoBitRate={vb}";
        }

        if (profile.AudioBitRate is int ab && ab > 0)
        {
            masterUrl += $"&AudioBitRate={ab}";
        }

        if (profile.MaxHeight is int mh && mh > 0)
        {
            masterUrl += $"&MaxHeight={mh}";
        }

        var renditionKey = $"{item.Id}:{profile.VideoCodec}:{profile.VideoBitRate}:{profile.AudioCodec}:{profile.AudioBitRate}:{profile.MaxHeight}";
        lock (_completedRenditions)
        {
            if (_completedRenditions.Contains(renditionKey))
            {
                _logger.LogInformation("PXcache: prime already warm for {Item} (skip)", item.Name);
                return false;
            }

            if (_retryAfter.TryGetValue(renditionKey, out var retryAt) && DateTime.UtcNow < retryAt)
            {
                return false;
            }

            _completedRenditions.Add(renditionKey); // reservation: in-flight until removed on failure
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, masterUrl);
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $@"MediaBrowser Token=""{apiKey}"", Client=""PXPrimeHost"", Device=""PXPrimeHost"", DeviceId=""pxprime-host"", Version=""{_appHost.ApplicationVersion}""");

        using var http = _httpClientFactory.CreateClient("PXPrimeHost");
        http.Timeout = TimeSpan.FromSeconds(20); // self-request: bound every phase, never hang
        http.Timeout = TimeSpan.FromMinutes(30);
        // Auth must ride the client's default headers: GetAsync(masterUrl)/GetAsync(seg)
        // construct their own request objects, so headers attached to `request` never go out.
        http.DefaultRequestHeaders.TryAddWithoutValidation(
            "Authorization",
            $"MediaBrowser Token=\"{apiKey}\", Client=\"PXPrimeHost\", Device=\"PXPrimeHost\", DeviceId=\"pxprime-host\", Version=\"{_appHost.ApplicationVersion}\"");

        using var response = await http.GetAsync(request.RequestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("PXcache: prime master request failed for {Item}: {Status}", item.Name, response.StatusCode);
            lock (_completedRenditions)
            {
                _completedRenditions.Remove(renditionKey); // release reservation; cooldown gates the retry
                _retryAfter[renditionKey] = DateTime.UtcNow.AddMinutes(FailureCooldownMinutes);
            }

            return false;
        }

        var masterText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var baseUri = new Uri(masterUrl);

        // Descend the master playlist: variant entries -> the actual media playlist.
        var variants = masterText
            .Split(['\n', '\r'])
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => new Uri(baseUri, l).ToString())
            .Distinct()
            .ToList();

        if (variants.Count == 0)
        {
            _logger.LogDebug("PXcache: no variants in master for {Item}", item.Name);
            return false;
        }

        var segments = new List<string>();
        foreach (var variant in variants)
        {
            using var vResp = await http.GetAsync(variant, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!vResp.IsSuccessStatusCode)
            {
                _logger.LogDebug("PXcache: prime variant failed for {Item}: {Status} {Variant}", item.Name, vResp.StatusCode, variant);
                continue;
            }

            var vText = await vResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            segments.AddRange(vText
                .Split(['\n', '\r'])
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(l => new Uri(new Uri(variant), l).ToString()));
        }

        segments = segments.Distinct().ToList();
        if (segments.Count == 0)
        {
            lock (_completedRenditions)
            {
                _completedRenditions.Remove(renditionKey);
                _retryAfter[renditionKey] = DateTime.UtcNow.AddMinutes(FailureCooldownMinutes);
            }

            _logger.LogInformation("PXcache: prime {Result} for {Item} (no segments in variant playlist)", "did not complete", item.Name);
            return false;
        }

        _logger.LogInformation("PXcache: priming {Item} ({Count} segments)", item.Name, segments.Count);
        var failedPulls = 0;
        await Parallel.ForEachAsync(
            segments,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (seg, token) =>
            {
                try
                {
                    using var segResp = await http.GetAsync(seg, token).ConfigureAwait(false);
                    if (!segResp.IsSuccessStatusCode)
                    {
                        Interlocked.Increment(ref failedPulls);
                        _logger.LogDebug("PXcache: prime segment failed: {Status} {Seg}", segResp.StatusCode, seg);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failedPulls);
                    _logger.LogDebug(ex, "PXcache: prime segment exception: {Seg}", seg);
                }
            }).ConfigureAwait(false);

        if (failedPulls > 0)
        {
            lock (_completedRenditions)
            {
                _completedRenditions.Remove(renditionKey); // allow a retry on a later tick
                _retryAfter[renditionKey] = DateTime.UtcNow.AddMinutes(FailureCooldownMinutes);
            }

            _logger.LogInformation("PXcache: prime {Result} for {Item} ({Failed} segment(s) failed)", "did not complete", item.Name, failedPulls);
            return false;
        }

        // All segments pulled through the live transcode path: the final segment request
        // returns only after ffmpeg has encoded it, so the job has finished and the server
        // has already marked the playlist as a complete reusable VOD.
        _logger.LogInformation("PXcache: prime completed for {Item}", item.Name);
        return true;
    }

    private async Task<string?> EnsureApiKeyAsync(CancellationToken cancellationToken)
    {
        if (_apiKey is not null)
        {
            return _apiKey;
        }

        try
        {
            var keys = await _authenticationManager.GetApiKeys().ConfigureAwait(false);
            var existing = keys.FirstOrDefault(k => string.Equals(k.AppName, "PXPrimeHost", StringComparison.Ordinal));
            if (existing is not null)
            {
                _apiKey = existing.AccessToken;
                return _apiKey;
            }

            var created = await _authenticationManager.CreateApiKey("PXPrimeHost").ConfigureAwait(false);
            _apiKey = created.AccessToken;
            _logger.LogInformation("PXcache: prime host registered API key PXPrimeHost");
            return _apiKey;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PXcache: prime host could not ensure an API key");
            return null;
        }
    }
}
