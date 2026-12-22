using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace BeatRelay.ModMenu;

public sealed class ReleaseCheck
{
    public const string LatestUrl = "https://github.com/Relic-Forge/BeatRelay/releases/latest";
    private const string TagPrefix = "https://github.com/Relic-Forge/BeatRelay/releases/tag/";
    private static readonly Regex SemanticVersion = new(
        @"\A(?<core>(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2})(?<prerelease>-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
    private readonly Lazy<Task<string?>> result;

    // Share one request across menu activations, including a failed/offline check.
    public ReleaseCheck(HttpClient client, string installed)
    {
        result = new Lazy<Task<string?>>(() => FetchAsync(client, installed));
    }

    public Task<string?> GetUpdateAsync() => result.Value;

    private static async Task<string?> FetchAsync(HttpClient client, string installed)
    {
        if (string.IsNullOrEmpty(installed)) return null;
        var installedMatch = SemanticVersion.Match(installed);
        if (!Version.TryParse(installedMatch.Groups["core"].Value, out var current)) return null;
        try
        {
            // GitHub redirects /latest to the published release. Read only
            // that header, without downloading HTML or following external URLs.
            using var request = new HttpRequestMessage(HttpMethod.Head, LatestUrl);
            request.Headers.UserAgent.ParseAdd("BeatRelay/" + installed);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            var location = response.Headers.Location;
            if ((int)response.StatusCode < 300 || (int)response.StatusCode >= 400 || location == null)
                return null;

            var target = new Uri(new Uri(LatestUrl), location).AbsoluteUri;
            if (!target.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            var tag = target.Substring(TagPrefix.Length);
            if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag.Substring(1);
            var latestCore = SemanticVersion.Match(tag).Groups["core"].Value;
            if (tag != latestCore || !Version.TryParse(latestCore, out var latest))
                return null;

            return latest > current || (latest == current && installedMatch.Groups["prerelease"].Success)
                ? latest.ToString()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is FormatException)
        {
            return null;
        }
    }
}
