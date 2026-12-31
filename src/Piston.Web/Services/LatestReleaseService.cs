// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Serialization;

namespace Piston.Web.Services;

public sealed class LatestReleaseService(HttpClient httpClient)
{
    private static readonly Uri LatestReleaseUri =
        new("https://api.github.com/repos/damianh/piston/releases/latest");

    public async Task<LatestRelease> GetLatestAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));

        using var response = await httpClient.GetAsync(
            LatestReleaseUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();

        var release = await response.Content.ReadFromJsonAsync<GitHubRelease>(timeout.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(release?.TagName)
            || !Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var releaseUri)
            || releaseUri.Scheme != Uri.UriSchemeHttps
            || !releaseUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("GitHub returned incomplete or invalid release information.");
        }

        return new LatestRelease(release.TagName, releaseUri);
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("html_url")] string? HtmlUrl);
}

public sealed record LatestRelease(string Version, Uri Url);
