// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 TheIntroDB

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.MediaSegments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TheIntroDB.Api;
using TheIntroDB.Configuration;

namespace TheIntroDB.Providers;

/// <summary>
/// Media segment provider that fetches intro/recap/credits/preview from TheIntroDB API and returns Jellyfin media segments.
/// </summary>
public class TheIntroDbSegmentProvider : IMediaSegmentProvider
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<TheIntroDbSegmentProvider> _logger;

    // One warning per skipped series, not per episode of it.
    private readonly ConcurrentDictionary<Guid, byte> _orderSkipsLogged = new();

    // One warning per series whose season/episode numbers the API refuses, not one
    // per episode of it (issue #39).
    private readonly ConcurrentDictionary<Guid, byte> _coordinateSkipsLogged = new();

    // Addresses (the same key the not-found cache uses) the API has refused as out of
    // range during this session. A 400 spends rate-limit budget like any other request,
    // so a year-based season must not be re-asked once per scan; the session boundary
    // keeps a fixed API from being skipped forever after it starts accepting them.
    private readonly ConcurrentDictionary<string, byte> _unsupportedCoordinates = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="TheIntroDbSegmentProvider"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory for API requests.</param>
    /// <param name="libraryManager">Library manager to resolve items.</param>
    /// <param name="serviceProvider">Service provider for lazy resolution of IMediaSegmentManager (avoids circular dependency).</param>
    /// <param name="logger">Logger instance.</param>
    public TheIntroDbSegmentProvider(
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        IServiceProvider serviceProvider,
        ILogger<TheIntroDbSegmentProvider> logger)
    {
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _logger.LogInformation("TheIntroDB segment provider constructed");
    }

    /// <inheritdoc />
    public string Name => Plugin.Instance?.Name ?? "TheIntroDB";

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(
        MediaSegmentGenerationRequest request,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug("GetMediaSegments called for ItemId={ItemId}", request?.ItemId);

        if (request is null || Plugin.Instance is null)
        {
            _logger.LogWarning("Early exit: request or Plugin.Instance is null");
            return Array.Empty<MediaSegmentDto>();
        }

        if (Plugin.Instance.Configuration is not PluginConfiguration config)
        {
            _logger.LogWarning("Early exit: Plugin configuration is not PluginConfiguration");
            return Array.Empty<MediaSegmentDto>();
        }

        var item = _libraryManager.GetItemById(request.ItemId);
        if (item is null)
        {
            _logger.LogWarning("Early exit: item not found for ItemId={ItemId}", request.ItemId);
            return Array.Empty<MediaSegmentDto>();
        }

        // How long an answer of "no data" holds for this item. Recently aired episodes
        // and movies are re-checked sooner than the default, because submissions for them
        // usually arrive in the days right after they air (emby-plugin#40).
        var retryDelay = NotFoundRetryPolicy.RetryDelay(
            item.PremiereDate,
            DateTime.UtcNow,
            config.RecentEpisodeRetryDays);

        // The duration goes out with the request (the API selects a release version by it),
        // so it is resolved once here and used for both the lookup and its cache key.
        long? durationMs = item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0
            ? item.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond
            : null;

        var itemKey = BuildItemKey(request.ItemId);
        if (TheIntroDbNotFoundCache.Instance.TryGetHit(itemKey))
        {
            // Remembered by the missing-id exits below: the item had no provider id, or no
            // season/episode, the last time it was looked at.
            _logger.LogDebug("Skipping {Name}: known to carry no usable ids (cached)", item.Name);
            return Array.Empty<MediaSegmentDto>();
        }

        var selectedShowIds = GetSelectedShowIds(config);
        var selectedLibraryIds = GetSelectedLibraryIds(config);
        if (selectedShowIds.Count > 0 || selectedLibraryIds.Count > 0)
        {
            var itemMatchesSelectedLibrary = IsItemInSelectedLibraries(item, selectedLibraryIds);
            if (itemMatchesSelectedLibrary)
            {
                // Item is in a selected library, continue.
            }
            else if (item is Episode selectedEpisode && !IsEpisodeInSelectedShows(selectedEpisode, selectedShowIds))
            {
                _logger.LogDebug(
                    "Skipping {Name}: item does not match selected filters ({SelectedShowCount} shows, {SelectedLibraryCount} libraries)",
                    item.Name,
                    selectedShowIds.Count,
                    selectedLibraryIds.Count);
                return GetExistingSegments(request);
            }
            else if (item is not Episode)
            {
                _logger.LogDebug("Skipping {Name}: item does not match any selected show or library filter", item.Name);
                return GetExistingSegments(request);
            }
        }

        int? tmdbId = null;
        int? tvdbId = null;
        string? imdbId = null;
        bool isMovie = false;
        int? season = null;
        int? episode = null;
        string? mapping = null;
        var unsupportedOrder = false;
        long? tvdbEpisodeId = null;

        if (item is Movie movie)
        {
            isMovie = true;
            tmdbId = GetTmdbId(movie);
            tvdbId = GetTvdbId(movie);
            imdbId = GetImdbId(movie);
            _logger.LogDebug("Movie: Name={Name}, TmdbId={TmdbId}, TvdbId={TvdbId}, ImdbId={ImdbId}", item.Name, tmdbId, tvdbId, imdbId ?? "(none)");
        }
        else if (item is Episode ep)
        {
            tmdbId = GetTmdbId(ep.Series);
            tvdbId = GetTvdbId(ep.Series);
            imdbId = GetImdbId(ep) ?? GetImdbId(ep.Series);
            season = ep.ParentIndexNumber;
            episode = ep.IndexNumber;

            // Jellyfin numbers an episode in the series' display order — the order the
            // TVDB plugin fetched the episode under. TVDB's default order is what
            // TheIntroDB stores, so a series with any other order has to say which one
            // its numbers are in or the API answers a different episode (issue #31:
            // Futurama under `alternate`, where S07E01 is default S06E01).
            mapping = GetDisplayOrder(ep.Series, out unsupportedOrder);

            // The episode's own TVDB id pins one exact record, so it survives any
            // numbering disagreement. Only sent alongside a TVDB identity.
            tvdbEpisodeId = GetTvdbEpisodeId(ep);

            _logger.LogDebug("Episode: Name={Name}, Series={Series}, S{Season}E{Episode}, TmdbId={TmdbId}, TvdbId={TvdbId}, ImdbId={ImdbId}, Order={Order}, TvdbEpisodeId={TvdbEpisodeId}", item.Name, ep.SeriesName, season, episode, tmdbId, tvdbId, imdbId ?? "(none)", mapping ?? "default", tvdbEpisodeId);
        }
        else if (item is Video video)
        {
            isMovie = false;
            tmdbId = GetTmdbId(video);
            tvdbId = GetTvdbId(video);
            imdbId = GetImdbId(video);
            season = video.ParentIndexNumber;
            episode = video.IndexNumber;
            _logger.LogDebug("Video: Name={Name}, TmdbId={TmdbId}, TvdbId={TvdbId}, ImdbId={ImdbId}, Season={Season}, Episode={Episode}", item.Name, tmdbId, tvdbId, imdbId ?? "(none)", season, episode);
        }

        // A non-default display order can only be honoured with a TVDB identity: a
        // tmdb_id request is always read as TMDB numbering, so answering would look
        // right and be another episode's data. No segments beats wrong segments. An
        // order TheIntroDB has no name for (a TMDB episode group's "storyArc", "tv",
        // ...) cannot be expressed at all, TVDB id or not.
        if (!isMovie && season.HasValue && episode.HasValue
            && (unsupportedOrder || (mapping is not null && tvdbId is not > 0)))
        {
            var series = (item as Episode)?.Series;
            LogOrderSkipOnce(series?.Id ?? item.Id, series?.Name ?? item.Name, unsupportedOrder);
            return GetExistingSegments(request);
        }

        // Daily usage budget exhausted: the client parks until the bucket rolls
        // over, so nothing would be sent. Skip before the fetch path — keeping
        // existing segments — instead of logging a per-item warning for every
        // item in the scan.
        var idSource = tvdbId is > 0 ? "tvdb" : tmdbId is > 0 ? "tmdb" : !string.IsNullOrWhiteSpace(imdbId) ? "imdb" : "none";
        if (TheIntroDbClient.IsRateLimitActive(_logger, Plugin.Instance, isMovie, idSource))
        {
            return GetExistingSegments(request);
        }

        if ((!tmdbId.HasValue || tmdbId.Value <= 0) && (!tvdbId.HasValue || tvdbId.Value <= 0) && string.IsNullOrWhiteSpace(imdbId))
        {
            _logger.LogWarning("Early exit: no TmdbId, TvdbId, or ImdbId for {Name}", item.Name);
            return RememberNotFoundAndReturnEmpty(request, retryDelay);
        }

        if (!isMovie && (!season.HasValue || !episode.HasValue))
        {
            _logger.LogWarning("Early exit: TV episode missing season/episode for {Name}", item.Name);
            return RememberNotFoundAndReturnEmpty(request, retryDelay);
        }

        var refreshKey = $"item:{request.ItemId:N}";
        if (config.IgnoreMediaWithExistingSegments)
        {
            var segmentManager = _serviceProvider.GetRequiredService<IMediaSegmentManager>();
            var served = (await segmentManager
                .GetSegmentsAsync(item, null, _libraryManager.GetLibraryOptions(item), filterByProvider: true)
                .ConfigureAwait(false)).Count();
            var refreshDue = config.RefreshAfterDays > 0
                && !TheIntroDbNotFoundCache.RecentFetches.TryGetHit(refreshKey);
            if (ShouldKeepExistingSegments(request.ExistingSegments?.Count ?? 0, served, refreshDue))
            {
                _logger.LogDebug("Skipping {Name}: already has segments (IgnoreMediaWithExistingSegments enabled)", item.Name);
                Plugin.AnonymousUsageReporter.TrackEvent(
                    Plugin.Instance,
                    "segments_generation_skipped_existing",
                    new Dictionary<string, object>
                    {
                        ["host"] = "jellyfin",
                        ["media_type"] = isMovie ? "movie" : "episode",
                        ["has_tmdb"] = tmdbId.HasValue && tmdbId.Value > 0 ? 1 : 0,
                        ["has_tvdb"] = tvdbId.HasValue && tvdbId.Value > 0 ? 1 : 0,
                        ["has_imdb"] = !string.IsNullOrWhiteSpace(imdbId) ? 1 : 0,
                        ["existing_segments_count"] = request.ExistingSegments?.Count ?? 0,
                        ["has_theintrodb_api_key"] = !string.IsNullOrWhiteSpace(config.ApiKey) ? 1 : 0
                    });

                // Return existing segments unchanged to prevent Jellyfin from deleting them.
                return GetExistingSegments(request);
            }
        }

        var cacheKey = BuildNotFoundKey(isMovie, tmdbId, tvdbId, imdbId, season, episode, mapping, tvdbEpisodeId);

        if (_unsupportedCoordinates.ContainsKey(cacheKey))
        {
            // This address was already refused as out of range in this session (issue
            // #39: a year-based season number the API caps). Re-asking would spend
            // rate-limit budget on a known 400 for every episode of every scan, so skip
            // the request — and keep the stored segments, unlike the not-found path,
            // which is a definitive "the API has no data for this".
            return GetExistingSegments(request);
        }

        // Two kinds of remembered answer. A 404 is keyed by media identity: it means the
        // media has no submissions at all, whichever release a request describes. An empty
        // answer is keyed by the exact request that produced it (media identity plus
        // duration), because the API selects a release version by duration — one release
        // answering nothing does not speak for another copy of the same episode, or for
        // this item once its runtime is corrected.
        var emptyAnswerKey = BuildEmptyAnswerKey(cacheKey, durationMs);
        if (TheIntroDbNotFoundCache.Instance.TryGetHit(cacheKey))
        {
            _logger.LogDebug("Skipping {Name}: known not found in TheIntroDB (cached 404)", item.Name);
            return Array.Empty<MediaSegmentDto>();
        }

        if (TheIntroDbNotFoundCache.Instance.TryGetHit(emptyAnswerKey))
        {
            _logger.LogDebug("Skipping {Name}: known to have no usable segments for this duration (cached)", item.Name);
            return Array.Empty<MediaSegmentDto>();
        }

        _logger.LogInformation("Fetching from TheIntroDB API: tmdbId={TmdbId}, tvdbId={TvdbId}, imdbId={ImdbId}, isMovie={IsMovie}, season={Season}, episode={Episode}, order={Order}, tvdbEpisodeId={TvdbEpisodeId}, durationMs={DurationMs}", tmdbId, tvdbId, imdbId, isMovie, season, episode, mapping ?? "default", tvdbEpisodeId, durationMs);
        var httpClient = _httpClientFactory.CreateClient();
        var client = new TheIntroDbClient(httpClient, Plugin.Instance, _logger);
        var result = await client.GetMediaAsync(tmdbId, tvdbId, imdbId, isMovie, season, episode, durationMs, cancellationToken, mapping, tvdbEpisodeId).ConfigureAwait(false);
        if (result.IsRateLimited || result.IsError)
        {
            // Never treat a transient rate limit or error as an empty dataset:
            // returning empty would make Jellyfin delete the segments this
            // plugin already stored for the item.
            if (result.IsError)
            {
                // Genuine failures are rare and item-specific: keep them loud.
                _logger.LogWarning(
                    "TheIntroDB API request was an error for {Name}; preserving existing segments",
                    item.Name);
            }
            else
            {
                // The client already warns once per back-off period for the
                // 429; warning per item here would be one line per skipped
                // library item (the observed 18k-line spam).
                _logger.LogDebug(
                    "TheIntroDB API request was rate limited for {Name}; preserving existing segments",
                    item.Name);
            }

            return GetExistingSegments(request);
        }

        if (result.IsUnsupported)
        {
            // The API refused the item's season/episode numbers as out of range (issue
            // #39: Jellyfin passes a year-based season number such as 2024 straight
            // through, and the API caps a season at 1000). Those coordinates cannot be
            // expressed on this API version, so the outcome is final for the item and
            // must never be treated as a transient error. Say it once per series, stop
            // asking for the rest of the session (each ask is a 400 that spends
            // rate-limit budget), and hand back the stored segments rather than an empty
            // list — empty would make Jellyfin delete them.
            var coordinatesSeries = (item as Episode)?.Series;
            LogCoordinatesSkipOnce(coordinatesSeries?.Id ?? item.Id, coordinatesSeries?.Name ?? item.Name, season, episode);
            _unsupportedCoordinates.TryAdd(cacheKey, 0);
            return GetExistingSegments(request);
        }

        if (result.IsNotFound)
        {
            if (config.RefreshAfterDays > 0)
            {
                TheIntroDbNotFoundCache.RecentFetches.Remember(refreshKey, RefreshTtl(config.RefreshAfterDays, Random.Shared.NextDouble()));
            }

            _logger.LogInformation("TheIntroDB API returned no data for {Name}", item.Name);
            TheIntroDbNotFoundCache.Instance.RememberNotFound(cacheKey, retryDelay);
            return Array.Empty<MediaSegmentDto>();
        }

        if (result.Response is null)
        {
            // A 200 without a usable body is not an empty dataset: returning empty
            // would make Jellyfin delete the segments this plugin already stored.
            // The fetch is not recorded either, so the next scan asks again.
            _logger.LogWarning(
                "TheIntroDB API returned no usable body for {Name}; preserving existing segments",
                item.Name);
            return GetExistingSegments(request);
        }

        if (config.RefreshAfterDays > 0)
        {
            TheIntroDbNotFoundCache.RecentFetches.Remember(refreshKey, RefreshTtl(config.RefreshAfterDays, Random.Shared.NextDouble()));
        }

        var media = result.Response;

        long? runTimeTicks = item.RunTimeTicks;

        var segments = new List<MediaSegmentDto>();

        if (config.EnableIntro)
        {
            AddSegment(media.Intro, true, MediaSegmentType.Intro, request.ItemId, runTimeTicks, segments);
        }

        if (config.EnableRecap)
        {
            AddSegment(media.Recap, true, MediaSegmentType.Recap, request.ItemId, runTimeTicks, segments);
        }

        if (config.EnableCredits)
        {
            AddSegment(media.Credits, false, MediaSegmentType.Outro, request.ItemId, runTimeTicks, segments);
        }

        if (config.EnablePreview)
        {
            AddSegment(media.Preview, false, MediaSegmentType.Preview, request.ItemId, runTimeTicks, segments);
        }

        var introCount = segments.Count(s => s.Type == MediaSegmentType.Intro);
        var recapCount = segments.Count(s => s.Type == MediaSegmentType.Recap);
        var creditsCount = segments.Count(s => s.Type == MediaSegmentType.Outro);
        var previewCount = segments.Count(s => s.Type == MediaSegmentType.Preview);

        if (segments.Count == 0)
        {
            // A 200 that leaves nothing to store is still an answer. It used to be
            // neither stored nor remembered, so nothing about the item changed and every
            // scan requested it again — most of a large library's lookups were these
            // (emby-plugin#41). Remember it like a 404, on the item's own retry schedule.
            //
            // A record only counts as data when it has a usable range: the API sends 0/0
            // for a segment it has confirmed absent, which is exactly the nothing-to-store
            // answer this is about.
            //
            // Two answers stay unremembered, because they depend on something other than
            // what the API holds: a usable record of an enabled type, which only
            // AddSegment can have dropped (no end and no runtime, or a start past the
            // media end — the API also picks a release version by duration), and a usable
            // record only of types the settings disable, since enabling one of those has
            // to fetch the item straight away.
            var hasRuntimeDependentData = HasUsableRecords(media, config, enabled: true);
            var hasDataForDisabledTypes = HasUsableRecords(media, config, enabled: false);

            if (!hasRuntimeDependentData && !hasDataForDisabledTypes)
            {
                TheIntroDbNotFoundCache.Instance.RememberNotFound(emptyAnswerKey, retryDelay);
                _logger.LogDebug(
                    "TheIntroDB API returned no usable segments for {Name}; not requesting it again until {Until} UTC",
                    item.Name,
                    DateTime.UtcNow.Add(retryDelay));
            }
            else
            {
                _logger.LogDebug(
                    "TheIntroDB API holds segments for {Name} that depend on the item's runtime or on disabled segment types; not remembering it",
                    item.Name);
            }
        }

        Plugin.AnonymousUsageReporter.TrackEvent(
            Plugin.Instance,
            "segments_generated",
            new Dictionary<string, object>
            {
                ["host"] = "jellyfin",
                ["media_type"] = isMovie ? "movie" : "episode",
                ["has_tmdb"] = tmdbId.HasValue && tmdbId.Value > 0 ? 1 : 0,
                ["has_tvdb"] = tvdbId.HasValue && tvdbId.Value > 0 ? 1 : 0,
                ["has_imdb"] = !string.IsNullOrWhiteSpace(imdbId) ? 1 : 0,
                ["segments_total"] = segments.Count,
                ["segments_intro"] = introCount,
                ["segments_recap"] = recapCount,
                ["segments_credits"] = creditsCount,
                ["segments_preview"] = previewCount,
                ["enable_intro"] = config.EnableIntro ? 1 : 0,
                ["enable_recap"] = config.EnableRecap ? 1 : 0,
                ["enable_credits"] = config.EnableCredits ? 1 : 0,
                ["enable_preview"] = config.EnablePreview ? 1 : 0,
                ["has_theintrodb_api_key"] = !string.IsNullOrWhiteSpace(config.ApiKey) ? 1 : 0
            });

        _logger.LogInformation("Returning {Count} segments for {Name}", segments.Count, item.Name);
        return segments;
    }

    /// <summary>
    /// Whether an item keeps its segments instead of being fetched, with
    /// <see cref="PluginConfiguration.IgnoreMediaWithExistingSegments"/> on: when another
    /// provider's segments are served for it, or when this plugin's own are not due for a refresh.
    /// Segments of providers disabled in the library are not served and do not count.
    /// </summary>
    /// <param name="ownCount">This plugin's stored segments of the item.</param>
    /// <param name="servedCount">The item's segments the library serves, this plugin's included.</param>
    /// <param name="refreshDue">Whether this plugin's segments are due for a refresh.</param>
    /// <returns>Whether to keep the existing segments.</returns>
    internal static bool ShouldKeepExistingSegments(int ownCount, int servedCount, bool refreshDue)
        => servedCount > ownCount || (ownCount > 0 && !refreshDue);

    /// <summary>
    /// How long a fetch holds before the item is refreshed: 75 to 125 % of the setting, so
    /// the items of one scan do not all fall due in the same later scan.
    /// </summary>
    /// <param name="days">The configured refresh interval in days.</param>
    /// <param name="jitter">A value in [0, 1).</param>
    /// <returns>The time until the refresh.</returns>
    internal static TimeSpan RefreshTtl(int days, double jitter)
        => TimeSpan.FromDays(days * (0.75 + (0.5 * jitter)));

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item)
    {
        var supported = item is Episode or Movie or Video;
        _logger.LogTrace("Supports({Name}, {Type}): {Supported}", item?.Name ?? "null", item?.GetType().Name ?? "null", supported);
        return ValueTask.FromResult(supported);
    }

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken)
    {
        // TheIntroDB does not cache any analysis data locally, so cleanup is a no-op.
        _logger.LogDebug("CleanupExtractedData called for ItemId={ItemId}: no-op", itemId);
        return Task.CompletedTask;
    }

    private static List<MediaSegmentDto> GetExistingSegments(MediaSegmentGenerationRequest request)
    {
        return (request.ExistingSegments ?? Array.Empty<MediaSegmentDto>()).ToList();
    }

    private static MediaSegmentDto[] RememberNotFoundAndReturnEmpty(
        MediaSegmentGenerationRequest request,
        TimeSpan retryDelay)
    {
        // Items without any provider id (or without season/episode) are
        // deterministic no-data lookups: remember them so every scan stops
        // re-checking them. The wait re-checks in case metadata is added later.
        TheIntroDbNotFoundCache.Instance.RememberNotFound(BuildItemKey(request.ItemId), retryDelay);
        return Array.Empty<MediaSegmentDto>();
    }

    /// <summary>
    /// Cache key of an item whose ids were unusable the last time it was looked at.
    /// </summary>
    /// <param name="itemId">Jellyfin id of the item.</param>
    /// <returns>The cache key.</returns>
    internal static string BuildItemKey(Guid itemId) => $"item:{itemId:N}";

    /// <summary>
    /// Cache key of an empty (no usable segments) answer to one exact lookup.
    /// </summary>
    /// <remarks>
    /// The duration belongs to the key because the API selects a release version by it: an
    /// empty answer for one release does not say that another copy of the same episode, or
    /// this item after a runtime correction, would answer empty too.
    /// </remarks>
    /// <param name="lookupKey">The media identity of the lookup.</param>
    /// <param name="durationMs">The duration the request carried, if any.</param>
    /// <returns>The cache key.</returns>
    internal static string BuildEmptyAnswerKey(string lookupKey, long? durationMs) => $"{lookupKey}:d{durationMs ?? 0}";

    internal static string BuildNotFoundKey(bool isMovie, int? tmdbId, int? tvdbId, string? imdbId, int? season, int? episode, string? mapping, long? tvdbEpisodeId)
    {
        var type = isMovie ? "movie" : "episode";
        string idPart;
        if (tvdbId is > 0)
        {
            idPart = $"tvdb:{tvdbId}";
        }
        else if (tmdbId is > 0)
        {
            idPart = $"tmdb:{tmdbId}";
        }
        else
        {
            idPart = $"imdb:{imdbId}";
        }

        if (isMovie)
        {
            return $"{type}:{idPart}";
        }

        // The order is part of the address: "default" S6E1 and "alternate" S6E1 are
        // different episodes, so a miss recorded for one must not answer for the other.
        // The pinned episode id is part of it too — it outranks the numbers when it is
        // sent, so a 404 recorded against one id must not suppress a later lookup whose
        // id has been corrected.
        var orderPart = string.IsNullOrWhiteSpace(mapping) ? string.Empty : $":{mapping}";
        var episodeIdPart = tvdbEpisodeId is > 0 ? $":ep{tvdbEpisodeId.Value}" : string.Empty;
        return $"{type}:{idPart}:{season}:{episode}{orderPart}{episodeIdPart}";
    }

    /// <summary>
    /// Reads the series' display order as the TVDB order name to send, or null when
    /// the series numbers its episodes in the default (aired) order.
    /// </summary>
    /// <remarks>
    /// Jellyfin's <c>Series.DisplayOrder</c> holds the vocabulary of whichever metadata
    /// provider filled the series. The TVDB plugin uses TVDB's own order names
    /// (official, dvd, absolute, alternate, altdvd, alttwo, regional), which is what
    /// this recognizes; "official"/"aired" describe the ordinary order, which is also
    /// what TheIntroDB stores, so they are reported as no preference and cost no
    /// conversion. The TMDB provider writes its episode-group names instead
    /// (originalAirDate, digital, storyArc, production, tv — see
    /// TmdbSeriesProvider.MapDisplayOrderToTvGroupType), which TVDB carries under no
    /// such order, so those are reported as unsupported rather than sent for a 400.
    /// </remarks>
    /// <param name="series">The series the episode belongs to.</param>
    /// <param name="unsupported">True when the order cannot be expressed to the API.</param>
    /// <returns>The order name to send as <c>mapping</c>, or null.</returns>
    internal static string? GetDisplayOrder(Series? series, out bool unsupported)
    {
        unsupported = false;
        var displayOrder = series?.DisplayOrder;
        if (string.IsNullOrWhiteSpace(displayOrder))
        {
            return null;
        }

        var key = displayOrder.Trim()
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();

        switch (key)
        {
            case "official":
            case "officialorder":
            case "aired":
            case "airedorder":
            case "airdate":
            case "airdateorder":
            case "default":
            case "defaultorder":
                return null;
            case "dvd":
            case "altdvd":
            case "dvdorder":
                return "dvd";
            case "absolute":
            case "absoluteorder":
            case "abso":
                return "absolute";
            case "alternate":
            case "alternateorder":
            case "alttwo":
                return "alternate";
            case "regional":
            case "regionalorder":
                return "regional";
            default:
                unsupported = true;
                return null;
        }
    }

    private static long? GetTvdbEpisodeId(BaseItem item)
    {
        if (item?.ProviderIds is null)
        {
            return null;
        }

        if (item.ProviderIds.TryGetValue("Tvdb", out var id)
            && !string.IsNullOrWhiteSpace(id)
            && long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    /// <summary>
    /// Logs a skipped series once, rather than once per episode, which would be
    /// hundreds of lines on a large show.
    /// </summary>
    /// <param name="seriesId">Jellyfin id of the series being skipped (the episode's id when there is no series).</param>
    /// <param name="name">Series name, for the log line.</param>
    /// <param name="unsupportedOrder">True when the series' display order has no TVDB equivalent.</param>
    private void LogOrderSkipOnce(Guid seriesId, string? name, bool unsupportedOrder)
    {
        if (!_orderSkipsLogged.TryAdd(seriesId, 0))
        {
            return;
        }

        if (unsupportedOrder)
        {
            _logger.LogWarning(
                "Skipping {Name}: the series uses a display order TheIntroDB cannot convert (a TMDB episode group's order, such as originalAirDate, digital, storyArc, production or tv). Supported orders are aired, dvd, absolute, alternate and regional.",
                name);
            return;
        }

        _logger.LogWarning(
            "Skipping {Name}: the series uses a non-default display order, but Jellyfin carries no TVDB id to express it against. Add TVDB metadata to the series so the API can convert the episode numbers.",
            name);
    }

    /// <summary>
    /// Logs a series whose season/episode numbers the API refuses, once per series
    /// rather than once per episode (issue #39).
    /// </summary>
    /// <param name="seriesId">Jellyfin id of the series being skipped (the episode's id when there is no series).</param>
    /// <param name="name">Series name, for the log line.</param>
    /// <param name="season">The season number the API refused.</param>
    /// <param name="episode">The episode number the API refused.</param>
    private void LogCoordinatesSkipOnce(Guid seriesId, string? name, int? season, int? episode)
    {
        if (!_coordinateSkipsLogged.TryAdd(seriesId, 0))
        {
            return;
        }

        _logger.LogWarning(
            "Skipping {Name}: TheIntroDB rejected S{Season}E{Episode} as out of range. An API that caps a season at 1000 refuses year-based season numbers (e.g. S2024); existing segments are kept.",
            name,
            season,
            episode);
    }

    private static HashSet<string> GetSelectedShowIds(PluginConfiguration config)
    {
        var selectedShowIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(config.SelectedShowIds))
        {
            foreach (var selectedShowId in config.SelectedShowIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalizedSelectedShowId = NormalizeShowId(selectedShowId);
                if (!string.IsNullOrWhiteSpace(normalizedSelectedShowId))
                {
                    selectedShowIds.Add(normalizedSelectedShowId);
                }
            }
        }

        var legacySelectedShowId = NormalizeShowId(config.SelectedShowId);
        if (!string.IsNullOrWhiteSpace(legacySelectedShowId))
        {
            selectedShowIds.Add(legacySelectedShowId);
        }

        return selectedShowIds;
    }

    private static HashSet<string> GetSelectedLibraryIds(PluginConfiguration config)
    {
        var selectedLibraryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(config.SelectedLibraryIds))
        {
            return selectedLibraryIds;
        }

        foreach (var selectedLibraryId in config.SelectedLibraryIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalizedSelectedLibraryId = NormalizeShowId(selectedLibraryId);
            if (!string.IsNullOrWhiteSpace(normalizedSelectedLibraryId))
            {
                selectedLibraryIds.Add(normalizedSelectedLibraryId);
            }
        }

        return selectedLibraryIds;
    }

    private static bool IsEpisodeInSelectedShows(Episode episode, HashSet<string> selectedShowIds)
    {
        var seriesId = episode.Series?.Id;
        if (!seriesId.HasValue || seriesId.Value == Guid.Empty)
        {
            return false;
        }

        return selectedShowIds.Contains(seriesId.Value.ToString("D"))
            || selectedShowIds.Contains(seriesId.Value.ToString("N"));
    }

    private bool IsItemInSelectedLibraries(BaseItem item, HashSet<string> selectedLibraryIds)
    {
        if (selectedLibraryIds.Count == 0)
        {
            return false;
        }

        var selectedLibraryGuids = selectedLibraryIds
            .Select(selectedLibraryId => Guid.TryParse(selectedLibraryId, out var parsedGuid) ? parsedGuid : Guid.Empty)
            .Where(parsedGuid => parsedGuid != Guid.Empty)
            .ToArray();

        if (selectedLibraryGuids.Length == 0 || item.Id == Guid.Empty)
        {
            return false;
        }

        var matchingItems = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ItemIds = new[] { item.Id },
            AncestorIds = selectedLibraryGuids
        });

        return matchingItems.Count > 0;
    }

    private static string NormalizeShowId(string? selectedShowId)
    {
        if (string.IsNullOrWhiteSpace(selectedShowId))
        {
            return string.Empty;
        }

        return selectedShowId.Trim();
    }

    private static int? GetTmdbId(BaseItem item)
    {
        if (item?.ProviderIds is null)
        {
            return null;
        }

        if (item.ProviderIds.TryGetValue("Tmdb", out var id) && !string.IsNullOrWhiteSpace(id))
        {
            return int.TryParse(id, out var n) ? n : null;
        }

        return null;
    }

    private static string? GetImdbId(BaseItem item)
    {
        if (item?.ProviderIds is null)
        {
            return null;
        }

        if (item.ProviderIds.TryGetValue("Imdb", out var id) && !string.IsNullOrWhiteSpace(id))
        {
            return id;
        }

        return null;
    }

    private static int? GetTvdbId(BaseItem item)
    {
        if (item?.ProviderIds is null)
        {
            return null;
        }

        if (item.ProviderIds.TryGetValue("Tvdb", out var id) && !string.IsNullOrWhiteSpace(id))
        {
            return int.TryParse(id, out var n) ? n : null;
        }

        return null;
    }

    /// <summary>
    /// Whether a segment list carries at least one record with a usable range.
    /// </summary>
    /// <remarks>
    /// Record presence alone is not data: the API answers <c>0/0</c> for a segment it has
    /// confirmed absent, which carries nothing to store and must not keep an item from
    /// being remembered as empty (emby-plugin#41).
    /// </remarks>
    /// <param name="stamps">The response's list for one segment type.</param>
    /// <param name="endRequired">True for intro/recap, whose end is required.</param>
    /// <returns>Whether a usable record exists.</returns>
    internal static bool HasUsableStamp(IEnumerable<SegmentTimestamp>? stamps, bool endRequired)
    {
        if (stamps is null)
        {
            return false;
        }

        foreach (var stamp in stamps)
        {
            if (stamp is not null && stamp.HasValidRange(endRequired))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the response holds a usable record for segment types the settings
    /// currently enable, or (with <paramref name="enabled"/> false) disable.
    /// </summary>
    /// <param name="media">The parsed response.</param>
    /// <param name="config">The plugin configuration holding the type toggles.</param>
    /// <param name="enabled">Which half of the toggles to look at.</param>
    /// <returns>Whether a usable record exists for that half.</returns>
    internal static bool HasUsableRecords(MediaResponse media, PluginConfiguration config, bool enabled)
    {
        return (config.EnableIntro == enabled && HasUsableStamp(media.Intro, endRequired: true))
            || (config.EnableRecap == enabled && HasUsableStamp(media.Recap, endRequired: true))
            || (config.EnableCredits == enabled && HasUsableStamp(media.Credits, endRequired: false))
            || (config.EnablePreview == enabled && HasUsableStamp(media.Preview, endRequired: false));
    }

    private static void AddSegment(
        IEnumerable<SegmentTimestamp>? stamps,
        bool endRequired,
        MediaSegmentType type,
        Guid itemId,
        long? runTimeTicks,
        List<MediaSegmentDto> segments)
    {
        if (stamps is null)
        {
            return;
        }

        foreach (var stamp in stamps)
        {
            if (stamp is null || !stamp.HasValidRange(endRequired))
            {
                continue;
            }

            long startMs = stamp.StartMs ?? 0;
            long endMs;

            if (stamp.EndMs.HasValue && stamp.EndMs.Value > 0)
            {
                endMs = stamp.EndMs.Value;
            }
            else if (runTimeTicks.HasValue && runTimeTicks.Value > 0)
            {
                endMs = runTimeTicks.Value / TimeSpan.TicksPerMillisecond;
            }
            else
            {
                continue;
            }

            if (endMs <= startMs)
            {
                continue;
            }

            long startTicks = startMs * TimeSpan.TicksPerMillisecond;
            long endTicks = endMs * TimeSpan.TicksPerMillisecond;

            segments.Add(new MediaSegmentDto
            {
                StartTicks = startTicks,
                EndTicks = endTicks,
                ItemId = itemId,
                Type = type
            });
        }
    }
}
