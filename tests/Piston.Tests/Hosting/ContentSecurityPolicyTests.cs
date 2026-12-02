// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Security.Cryptography;
using System.Text;
using Piston.Hosting;
using Xunit;

namespace Piston.Tests.Hosting;

public sealed class ContentSecurityPolicyTests
{
    [Fact]
    public void Build_AllowsInlineImportMapByHash_AndNotScriptsWithSrc()
    {
        const string importMap = "{\n  \"imports\": {}\n}";
        var html = $"""
            <head>
            <script src="js/theme.js"></script>
            <script type="importmap">{importMap}</script>
            </head>
            """;

        var policy = ContentSecurityPolicy.Build(html);

        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(importMap)));
        (policy).Contains($"script-src 'self' 'wasm-unsafe-eval' 'sha256-{expected}'", StringComparison.Ordinal).ShouldBeTrue();
        _ = (ContentSecurityPolicy.InlineScriptHashes(html)).ShouldHaveSingleItem();
        (policy.Split("style-src")[0]).Contains("'unsafe-inline'; ", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact]
    public void Build_WithoutIndex_StillRestrictsScripts()
    {
        var policy = ContentSecurityPolicy.Build(null);

        (policy).Contains("script-src 'self' 'wasm-unsafe-eval';", StringComparison.Ordinal).ShouldBeTrue();
        (policy).Contains("object-src 'none'", StringComparison.Ordinal).ShouldBeTrue();
        (policy).Contains("frame-ancestors", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\r")]
    [InlineData("\n")]
    public void Build_HashesImportMapsWithBrowserNormalizedLineEndings(string lineEnding)
    {
        var importMap = $"{{{lineEnding}  \"imports\": {{}}{lineEnding}}}";
        const string normalized = "{\n  \"imports\": {}\n}";
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

        var policy = ContentSecurityPolicy.Build($"<script type=\"importmap\">{importMap}</script>");

        (policy).Contains($"'sha256-{expected}'", StringComparison.Ordinal).ShouldBeTrue();
    }
}
