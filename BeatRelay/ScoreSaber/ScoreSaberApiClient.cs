using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using Newtonsoft.Json;
using System.Threading;
using System.Threading.Tasks;
using BeatRelay.BeatLeader;
using BeatRelay.Diagnostics;

namespace BeatRelay.ScoreSaber;

public sealed class ScoreSaberApiClient : IBeatLeaderApiClient
{
    private static readonly JsonSerializerSettings SerializerSettings = new()
    {
        DateParseHandling = DateParseHandling.None
    };

    private readonly HttpClient httpClient;
    private readonly BeatLeaderRateLimiter rateLimiter;
    private readonly ScoreSaberEndpointBuilder endpoints;
    private readonly IOverlayLogger logger;
    private readonly bool logRequestTimings;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private readonly ScoreSaberRequestCache<Uri, ScoreSaberLeaderboardResponse> leaderboardInfo = new(32, CacheLifetime);
    private readonly ScoreSaberRequestCache<(Uri Uri, int RequestedRealm, int Page, int Count), ScoreSaberScoresResponse> pages =
        new(64, CacheLifetime, (key, scores) => IsCompletePage(scores, key.Page, key.Count));
    private readonly ScoreSaberRequestCache<(Uri Uri, int RequestedRealm), ScoreSaberPlayerScoresResponse> playerBests = new(32, CacheLifetime);
    private readonly object backoffSync = new();
    private DateTimeOffset retryAfterUtc;
    private HttpStatusCode backoffStatus;

    public ScoreSaberApiClient(HttpClient httpClient, BeatLeaderRateLimiter rateLimiter, IOverlayLogger logger)
        : this(httpClient, rateLimiter, new ScoreSaberEndpointBuilder(), logger)
    {
    }

    public ScoreSaberApiClient(
        HttpClient httpClient,
        BeatLeaderRateLimiter rateLimiter,
        ScoreSaberEndpointBuilder endpoints,
        IOverlayLogger logger)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        this.endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        logRequestTimings = ConfigurableOverlayLogger.IsVerbose(logger);
    }

    public string SourceName => "ScoreSaber";

    public Func<int> RealmIdProvider { get; set; } = () => 1;

    public Task<BeatLeaderApiResult<List<ScoreSaberRealmListItemDto>>> GetScoreSaberRealmsAsync(CancellationToken cancellationToken)
    {
        return GetJsonAsync<List<ScoreSaberRealmListItemDto>>(
            endpoints.BuildRealmsUri(), "scoresaber_realms", TimeSpan.FromSeconds(4), cancellationToken);
    }

    public Task<BeatLeaderApiResult<BeatLeaderOAuthIdentityDto>> GetOAuthIdentityAsync(string accessToken, CancellationToken cancellationToken)
    {
        return Task.FromResult(BeatLeaderApiResult<BeatLeaderOAuthIdentityDto>.Failure(HttpStatusCode.NotFound, "ScoreSaber OAuth identity is not configured for BeatRelay."));
    }

    public async Task<BeatLeaderApiResult<LeaderboardScoresResponse>> GetLeaderboardScoresAsync(
        string hash,
        string difficulty,
        string mode,
        int page,
        int count,
        CancellationToken cancellationToken)
    {
        var realmId = RealmIdProvider();
        var infoResult = await GetLeaderboardInfoAsync(hash, difficulty, mode, realmId, cancellationToken).ConfigureAwait(false);
        if (!infoResult.IsSuccess || infoResult.Value == null)
        {
            return BeatLeaderApiResult<LeaderboardScoresResponse>.Failure(infoResult.StatusCode, infoResult.ErrorMessage ?? "ScoreSaber leaderboard unavailable.");
        }

        var scoreRealm = infoResult.Value.Realm!.RealmId;
        var uri = endpoints.BuildLeaderboardScoresUri(hash, difficulty, mode, page, count, scoreRealm);
        var scoresResult = await pages.GetAsync((uri, realmId, page, count), LoadScoresAsync, cancellationToken).ConfigureAwait(false);
        if (!scoresResult.IsSuccess || scoresResult.Value == null)
        {
            return BeatLeaderApiResult<LeaderboardScoresResponse>.Failure(scoresResult.StatusCode, scoresResult.ErrorMessage ?? "ScoreSaber scores unavailable.");
        }

        var mapped = ScoreSaberResponseMapper.ToLeaderboardScoresResponse(hash, difficulty, mode, infoResult.Value, scoresResult.Value);
        if (scoreRealm != realmId)
        {
            mapped.Container!.SharedForRealmId = realmId;
        }
        return BeatLeaderApiResult<LeaderboardScoresResponse>.Success(mapped, scoresResult.StatusCode ?? HttpStatusCode.OK);

        async Task<BeatLeaderApiResult<ScoreSaberScoresResponse>> LoadScoresAsync(CancellationToken token)
        {
            var result = await GetJsonAsync<ScoreSaberScoresResponse>(
                uri, "scoresaber_leaderboard_scores", TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            if (result.Value is { Data: null })
            {
                return BeatLeaderApiResult<ScoreSaberScoresResponse>.Failure(result.StatusCode, "ScoreSaber scores unavailable.");
            }
            if (scoreRealm != realmId && result.Value is { } scores &&
                (scores.Data.Exists(row => row.Pp is > 0) || scores.PlayerScore?.Pp is > 0))
            {
                return RealmUnavailable<ScoreSaberScoresResponse>(realmId, scoreRealm);
            }

            return result;
        }
    }

    private static bool IsCompletePage(ScoreSaberScoresResponse scores, int page, int count)
    {
        var metadata = scores.Metadata;
        if (metadata == null || metadata.Page != page || metadata.ItemsPerPage != count || metadata.TotalItems < 0)
        {
            return false;
        }

        var offset = (long)(page - 1) * count;
        var expected = Math.Max(0L, Math.Min(count, metadata.TotalItems - offset));
        if (scores.Data.Count != expected)
        {
            return false;
        }

        var ranks = new HashSet<int>();
        foreach (var score in scores.Data)
        {
            if (score == null || score.Rank <= offset || score.Rank > offset + expected || !ranks.Add(score.Rank))
            {
                return false;
            }
        }

        return true;
    }

    public Task<BeatLeaderApiResult<BeatLeaderSongResponse>> GetSongByHashAsync(string hash, CancellationToken cancellationToken)
    {
        return Task.FromResult(BeatLeaderApiResult<BeatLeaderSongResponse>.Failure(HttpStatusCode.NotFound, "ScoreSaber does not use BeatLeader song difficulty ratings."));
    }

    public Task<BeatLeaderApiResult<LeaderboardDetailResponse>> GetLeaderboardDetailPageAsync(
        string leaderboardId,
        int page,
        int count,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(BeatLeaderApiResult<LeaderboardDetailResponse>.Failure(HttpStatusCode.NotFound, "ScoreSaber scores already include player avatar data."));
    }

    public async Task<BeatLeaderApiResult<BeatLeaderScoreDto>> GetPlayerBestAsync(
        string leaderboardContext,
        string playerId,
        string hash,
        string difficulty,
        string mode,
        CancellationToken cancellationToken)
    {
        var realmId = RealmIdProvider();
        var info = await GetLeaderboardInfoAsync(hash, difficulty, mode, realmId, cancellationToken).ConfigureAwait(false);
        if (!info.IsSuccess || info.Value == null)
        {
            return BeatLeaderApiResult<BeatLeaderScoreDto>.Failure(info.StatusCode, info.ErrorMessage ?? "ScoreSaber leaderboard unavailable.");
        }

        var scoreRealm = info.Value.Realm!.RealmId;
        var leaderboardId = info.Value.Id.ToString(CultureInfo.InvariantCulture);
        var uri = endpoints.BuildPlayerScoresUri(playerId, leaderboardId, limit: 1, scoreRealm);
        var result = await playerBests.GetAsync((uri, realmId), LoadPlayerBestAsync, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || result.Value?.Data == null || result.Value.Data.Count == 0)
        {
            return BeatLeaderApiResult<BeatLeaderScoreDto>.Failure(result.StatusCode, result.ErrorMessage ?? "ScoreSaber player best unavailable.");
        }

        return BeatLeaderApiResult<BeatLeaderScoreDto>.Success(
            result.Value.Data[0].Score!.ToBeatLeaderScoreDto(), result.StatusCode ?? HttpStatusCode.OK);

        async Task<BeatLeaderApiResult<ScoreSaberPlayerScoresResponse>> LoadPlayerBestAsync(CancellationToken token)
        {
            var loaded = await GetJsonAsync<ScoreSaberPlayerScoresResponse>(
                uri, "scoresaber_player_best", TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            if (!loaded.IsSuccess || loaded.Value?.Data == null || loaded.Value.Data.Count == 0)
            {
                return loaded;
            }

            var entry = loaded.Value.Data[0];
            if (entry?.Leaderboard?.Realm?.RealmId != scoreRealm ||
                (scoreRealm != realmId && (!IsSharedUnranked(realmId, entry.Leaderboard.Realm) || entry.Score?.Pp is > 0)))
            {
                return RealmUnavailable<ScoreSaberPlayerScoresResponse>(realmId, entry?.Leaderboard?.Realm?.RealmId);
            }

            var returnedPlayer = entry.Score?.Player?.Id;
            if (entry.Score == null || entry.Leaderboard.Id != info.Value.Id ||
                (!string.IsNullOrWhiteSpace(returnedPlayer) &&
                    !string.Equals(returnedPlayer!.Trim(), playerId.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return BeatLeaderApiResult<ScoreSaberPlayerScoresResponse>.Failure(
                    loaded.StatusCode, "ScoreSaber player best unavailable for this leaderboard.");
            }

            return loaded;
        }
    }

    private async Task<BeatLeaderApiResult<T>> GetJsonAsync<T>(
        Uri uri,
        string eventName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var result = await GetStringAsync(uri, eventName, timeout, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess || string.IsNullOrWhiteSpace(result.Value))
        {
            return BeatLeaderApiResult<T>.Failure(result.StatusCode, result.ErrorMessage ?? "Request failed.");
        }

        try
        {
            var value = JsonConvert.DeserializeObject<T>(result.Value!, SerializerSettings);
            return value == null
                ? BeatLeaderApiResult<T>.Failure(result.StatusCode, "ScoreSaber response was empty.")
                : BeatLeaderApiResult<T>.Success(value, result.StatusCode ?? HttpStatusCode.OK);
        }
        catch (JsonException)
        {
            logger.Warn($"{eventName}_deserialize_failed", "ScoreSaber response could not be parsed.");
            return BeatLeaderApiResult<T>.Failure(result.StatusCode, "ScoreSaber response could not be parsed.");
        }
    }

    private async Task<BeatLeaderApiResult<ScoreSaberLeaderboardResponse>> GetLeaderboardInfoAsync(
        string hash,
        string difficulty,
        string mode,
        int realmId,
        CancellationToken cancellationToken)
    {
        if (realmId <= 0)
        {
            return RealmUnavailable<ScoreSaberLeaderboardResponse>(realmId, null);
        }

        var uri = endpoints.BuildLeaderboardInfoUri(hash, difficulty, mode, realmId);
        return await leaderboardInfo.GetAsync(uri, LoadInfoAsync, cancellationToken).ConfigureAwait(false);

        async Task<BeatLeaderApiResult<ScoreSaberLeaderboardResponse>> LoadInfoAsync(CancellationToken token)
        {
            var result = await GetJsonAsync<ScoreSaberLeaderboardResponse>(
                uri, "scoresaber_leaderboard_info", TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            if (result.Value is { } info && info.Realm?.RealmId != realmId && !IsSharedUnranked(realmId, info.Realm))
            {
                return RealmUnavailable<ScoreSaberLeaderboardResponse>(realmId, info.Realm?.RealmId);
            }

            return result;
        }
    }

    // PPv3 shares Default's unranked boards. Never infer sharing from an
    // absent status, an API error or a different realm's ranked response.
    private static bool IsSharedUnranked(int requested, ScoreSaberRealmDto? actual) =>
        requested == 2 && actual?.RealmId == 1 && actual.Stars.GetValueOrDefault() == 0d &&
        string.Equals(actual.LeaderboardStatus, "UNRANKED", StringComparison.OrdinalIgnoreCase);

    private BeatLeaderApiResult<T> RealmUnavailable<T>(int requestedRealm, int? returnedRealm)
    {
        var detail = returnedRealm.HasValue ? $"realm {returnedRealm.Value}" : "no realm ID";
        var message = $"ScoreSaber realm {requestedRealm} is unavailable. The request returned {detail}.";
        logger.Warn("scoresaber_realm_unavailable", message);
        return BeatLeaderApiResult<T>.Failure(HttpStatusCode.NotFound, message);
    }

    private async Task<BeatLeaderApiResult<string>> GetStringAsync(
        Uri uri,
        string eventName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        Stopwatch? duration = null;
        var status = "canceled";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetBackoffStatus() is { } existingBackoff)
            {
                return BackoffFailure(existingBackoff);
            }

            await rateLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (GetBackoffStatus() is { } newBackoff)
            {
                return BackoffFailure(newBackoff);
            }

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            cancellationToken.ThrowIfCancellationRequested();
            if (logRequestTimings) duration = Stopwatch.StartNew();
            using var response = await httpClient.GetAsync(uri, timeoutSource.Token).ConfigureAwait(false);
            if (logRequestTimings || !response.IsSuccessStatusCode)
                status = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
            if (!response.IsSuccessStatusCode)
            {
                RecordBackoff(response);
                var message = $"ScoreSaber returned HTTP {status}.";
                logger.Warn($"{eventName}_http_failed", message);
                return BeatLeaderApiResult<string>.Failure(response.StatusCode, message);
            }

            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return BeatLeaderApiResult<string>.Success(content, response.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            status = "timeout";
            logger.Warn($"{eventName}_timeout", "ScoreSaber request timed out.");
            return BeatLeaderApiResult<string>.Failure(null, "ScoreSaber request timed out.");
        }
        catch (HttpRequestException)
        {
            status = "network_error";
            logger.Warn($"{eventName}_request_failed", "ScoreSaber request failed.");
            return BeatLeaderApiResult<string>.Failure(null, "ScoreSaber request failed.");
        }
        finally
        {
            if (duration != null)
            {
                logger.Info("scoresaber_request", $"endpoint={eventName} status={status} durationMs={duration.ElapsedMilliseconds}");
            }
        }
    }

    private HttpStatusCode? GetBackoffStatus()
    {
        lock (backoffSync)
        {
            return DateTimeOffset.UtcNow < retryAfterUtc ? backoffStatus : (HttpStatusCode?)null;
        }
    }

    private void RecordBackoff(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if ((int)response.StatusCode != 429 && (response.StatusCode != HttpStatusCode.ServiceUnavailable || retry == null))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var delay = retry?.Delta ?? (retry?.Date - now) ?? TimeSpan.FromSeconds(5);
        var next = now + TimeSpan.FromSeconds(Math.Max(1, Math.Min(3600, delay.TotalSeconds)));
        lock (backoffSync)
        {
            if (next > retryAfterUtc)
            {
                retryAfterUtc = next;
                backoffStatus = response.StatusCode;
            }
        }
    }

    private static BeatLeaderApiResult<string> BackoffFailure(HttpStatusCode code) =>
        BeatLeaderApiResult<string>.Failure(code, "ScoreSaber is temporarily limiting requests.");
}
