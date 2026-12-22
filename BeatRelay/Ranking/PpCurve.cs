using System.Globalization;
using System.IO;
using System.Net.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BeatRelay.Ranking;

public sealed class PpCurve
{
    private const double MainReferencePp = 450d;
    private const double MainReferenceStars = 10.685333512d;
    private readonly (double Accuracy, double Pp)[] points;
    private readonly (double Accuracy, double Pp)[]? positivePoints;
    private readonly bool isScoreSaberMain;
    private readonly double? maxPp;

    private PpCurve(
        (double Accuracy, double Pp)[] points,
        (double Accuracy, double Pp)[]? positivePoints = null,
        bool isScoreSaberMain = false,
        double? maxPp = null)
    {
        this.points = points;
        this.positivePoints = positivePoints;
        this.isScoreSaberMain = isScoreSaberMain;
        this.maxPp = maxPp;
    }

    public double? Calculate(double accuracy, double stars, bool positiveModifiers, bool hasDisqualifyingMods)
    {
        if (maxPp.HasValue && hasDisqualifyingMods)
        {
            return 0d;
        }

        if (double.IsNaN(accuracy) || double.IsInfinity(accuracy))
        {
            return null;
        }

        var scale = maxPp ?? 1d;
        if (isScoreSaberMain && !maxPp.HasValue)
        {
            if (!IsNonnegativeFinite(stars))
            {
                return null;
            }

            scale = Math.Round(stars * MainReferencePp / MainReferenceStars, 2);
        }

        var curve = positiveModifiers && positivePoints != null ? positivePoints : points;
        var result = Interpolate(curve, accuracy) * scale;
        return IsNonnegativeFinite(result) ? result : null;
    }

    public static PpCurve? ParseBeatLeader(string json)
    {
        try
        {
            var root = JObject.Parse(json);
            if (root["hasPp"]?.Type == JTokenType.Boolean && !(bool)root["hasPp"]!) return null;
            if (root["points"] is not JArray values) return null;
            var curve = ParsePoints(values, maxAccuracy: 1d);
            return curve == null ? null : new PpCurve(curve);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static PpCurve? ParseScoreSaber(string json, int realmId)
    {
        try
        {
            var root = JObject.Parse(json);
            if (root["curve"] is not JArray values) return null;
            var curve = ParsePoints(values, maxAccuracy: 1d);
            if (curve == null)
            {
                return null;
            }

            (double Accuracy, double Pp)[]? positiveCurve = null;
            if (root["positiveModifierCurve"] is JArray pos && pos.Count > 0)
            {
                positiveCurve = ParsePoints(pos, double.MaxValue);
                if (positiveCurve == null) return null;
            }
            double? maximum = null;
            if (root["maxPP"] is JToken scale && scale.Type != JTokenType.Null)
            {
                if (!TryReadNumber(scale, out var n)) return null;
                maximum = n;
            }
            return realmId == 1 || maximum.HasValue
                ? new PpCurve(curve, positiveCurve, realmId == 1, maximum)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static (double Accuracy, double Pp)[]? ParsePoints(JArray values, double maxAccuracy)
    {
        if (values.Count < 2)
        {
            return null;
        }

        var curve = new (double Accuracy, double Pp)[values.Count];
        var index = 0;
        foreach (var point in values)
        {
            if (point is not JArray pair || pair.Count != 2 ||
                !TryReadNumber(pair[0], out var accuracy) || accuracy > maxAccuracy ||
                !TryReadNumber(pair[1], out var pp))
            {
                return null;
            }

            curve[index++] = (accuracy, pp);
        }

        Array.Sort(curve, (left, right) => left.Accuracy.CompareTo(right.Accuracy));
        for (var i = 1; i < curve.Length; i++)
        {
            if (curve[i - 1].Accuracy == curve[i].Accuracy)
            {
                return null;
            }
        }

        return curve;
    }

    private static bool TryReadNumber(JToken value, out double result)
    {
        result = 0d;
        if (value.Type is not (JTokenType.Integer or JTokenType.Float)) return false;
        result = (double)value;
        return IsNonnegativeFinite(result);
    }

    private static bool IsNonnegativeFinite(double value) => value >= 0d && !double.IsInfinity(value);

    private static double Interpolate((double Accuracy, double Pp)[] curve, double accuracy)
    {
        var lower = 0;
        var upper = curve.Length - 1;
        if (accuracy <= curve[lower].Accuracy)
        {
            return curve[lower].Pp;
        }

        if (accuracy >= curve[upper].Accuracy)
        {
            return curve[upper].Pp;
        }

        while (upper - lower > 1)
        {
            var middle = lower + (upper - lower) / 2;
            if (curve[middle].Accuracy <= accuracy)
            {
                lower = middle;
            }
            else
            {
                upper = middle;
            }
        }

        var (lowAccuracy, lowPp) = curve[lower];
        var (highAccuracy, highPp) = curve[upper];
        var fraction = (accuracy - lowAccuracy) / (highAccuracy - lowAccuracy);
        return lowPp + fraction * (highPp - lowPp);
    }
}

public sealed class PpCurveCache(HttpClient http)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Task<PpCurve?>> requests = new(StringComparer.Ordinal);

    public async Task<PpCurve?> GetAsync(string leaderboardId, int? realmId, string modifiers, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (realmId != 1 && string.IsNullOrWhiteSpace(leaderboardId))
        {
            return null;
        }

        var url = BuildUrl(leaderboardId, realmId, modifiers);
        Task<PpCurve?> request;
        TaskCompletionSource<PpCurve?>? pending = null;
        lock (gate)
        {
            if (!requests.TryGetValue(url, out request!))
            {
                pending = new TaskCompletionSource<PpCurve?>(TaskCreationOptions.RunContinuationsAsynchronously);
                request = pending.Task;
                requests.Add(url, request);
            }
        }

        if (pending != null)
        {
            _ = LoadAsync(url, realmId, pending);
        }

        if (token.CanBeCanceled && !request.IsCompleted)
        {
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => canceled.TrySetResult(true));
            await Task.WhenAny(request, canceled.Task).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        return await request.ConfigureAwait(false);
    }

    private static string BuildUrl(string leaderboardId, int? realmId, string modifiers)
    {
        if (realmId == 1)
        {
            return "https://scoresaber.com/api/v2/realms/1/pp-curve";
        }

        var encodedId = Uri.EscapeDataString(leaderboardId);
        if (realmId.HasValue)
        {
            var realm = realmId.Value.ToString(CultureInfo.InvariantCulture);
            return $"https://scoresaber.com/api/v2/realms/{realm}/pp-curve?leaderboardId={encodedId}";
        }

        return $"https://api.beatleader.com/pp/curve?leaderboardId={encodedId}&modifiers={Uri.EscapeDataString(modifiers)}&context=modifiers";
    }

    private async Task LoadAsync(string url, int? realmId, TaskCompletionSource<PpCurve?> pending)
    {
        PpCurve? curve = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var response = await http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                curve = realmId.HasValue ? PpCurve.ParseScoreSaber(json, realmId.Value) : PpCurve.ParseBeatLeader(json);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or
            OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            if (curve == null)
            {
                lock (gate)
                {
                    requests.Remove(url);
                }
            }

            pending.TrySetResult(curve);
        }
    }
}
