// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Net;
using System.Text;
using Piston.Web.Services;
using Xunit;

namespace Piston.Tests.Web;

public sealed class LatestReleaseServiceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetLatestAsync_UsesPublicLatestReleaseAndReturnsVersionAndLink()
    {
        var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"tag_name":"2026.1101.2","html_url":"https://github.com/damianh/piston/releases/tag/2026.1101.2"}""",
                Encoding.UTF8,
                "application/json"),
        });
        using var http = new HttpClient(handler);
        var service = new LatestReleaseService(http);

        var release = await service.GetLatestAsync(_ct);

        Assert.Equal("https://api.github.com/repos/damianh/piston/releases/latest", handler.RequestUri?.AbsoluteUri);
        Assert.Equal("2026.1101.2", release.Version);
        Assert.Equal("https://github.com/damianh/piston/releases/tag/2026.1101.2", release.Url.AbsoluteUri);
    }

    [Fact]
    public async Task GetLatestAsync_RejectsLinksOutsideGitHub()
    {
        var handler = new RecordingHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"tag_name":"2026.1101.2","html_url":"https://example.com/release"}""",
                Encoding.UTF8,
                "application/json"),
        });
        using var http = new HttpClient(handler);
        var service = new LatestReleaseService(http);

        _ = await Assert.ThrowsAsync<InvalidDataException>(() => service.GetLatestAsync(_ct));
    }

    private sealed class RecordingHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(response);
        }
    }
}
