// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Net;
using ModelContextProtocol.Client;
using Piston.Engine;
using Piston.Engine.Execution;
using Piston.Hosting;
using Piston.Hosting.Protocol;
using Piston.Tests.Mcp;
using Xunit;

namespace Piston.Tests.Hosting;

public sealed class DashboardHostTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Daemons_EphemeralPorts_AdvertiseReachableDistinctEndpoints()
    {
        var root = Path.Combine(Path.GetTempPath(), $"piston-daemon-ports-{Guid.NewGuid():N}");
        var coordination = new ExecutionCoordinationDirectory(Path.Combine(root, "coordination"));
        DaemonHost CreateHost(string name)
        {
            var worktree = Path.Combine(root, name);
            _ = Directory.CreateDirectory(Path.Combine(worktree, ".git"));
            var solution = Path.Combine(worktree, "App.slnx");
            File.WriteAllText(solution, "<Solution />");
            return new DaemonHost(new DaemonHostOptions
            {
                SolutionPath = solution,
                PipeName = $"piston-ports-{Guid.NewGuid():N}",
                WebPort = 0,
                McpPort = 0,
                EngineOptions = new PistonOptions
                {
                    SolutionPath = solution,
                    ExecutionCoordinationDirectory = coordination.BaseDirectory,
                    CoverageEnabled = false,
                    HistoryEnabled = false,
                    PersistResults = false,
                },
                Log = _ => { },
            });
        }

        try
        {
            await using var first = CreateHost("first");
            await using var second = CreateHost("second");
            await first.StartAsync(_ct);
            await second.StartAsync(_ct);

            var urls = new[] { first.WebUrl, first.McpUrl!, second.WebUrl, second.McpUrl! };
            (urls.Distinct().Count()).ShouldBe(4);
            foreach (var url in urls)
            {
                var endpoint = new Uri(url);
                (endpoint.Host).ShouldBe("127.0.0.1");
                (endpoint.Port > 0).ShouldBeTrue();
            }

            using var http = new HttpClient();
            foreach (var host in new[] { first, second })
            {
                var info = host.GetInfo();
                (info.WebUrl).ShouldBe(host.WebUrl);
                (info.McpUrl).ShouldBe(host.McpUrl);
                var discovery = DashboardDiscovery.Inspect(info.SolutionPath, coordination);
                (discovery.State).ShouldBe("connected");
                (discovery.Url).ShouldBe(host.WebUrl);
                using var dashboard = await http.GetAsync($"{discovery.Url}/api/dashboard", _ct);
                (dashboard.StatusCode).ShouldBe(HttpStatusCode.OK);
                await using var mcp = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(info.McpUrl!),
                }), cancellationToken: _ct);
                (await mcp.ListToolsAsync(cancellationToken: _ct)).ShouldNotBeEmpty();
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EphemeralEndpoint_ReportsOwnerLossAndRecovery()
    {
        var owner = new ExecutionOwnerInfo(Environment.ProcessId, "App.slnx", "/repo", DateTimeOffset.UtcNow);
        var current = owner;
        await using var router = new ProtocolRouter(new StubEngine());
        await using var host = new DashboardHost();
        await host.StartAsync(router, "http://127.0.0.1:0", () => current, _ct);

        var endpoint = new Uri(host.Url);
        (endpoint.Port > 0).ShouldBeTrue();
        using var http = new HttpClient { BaseAddress = endpoint };
        var json = await http.GetStringAsync("/api/dashboard", _ct);
        (json).ShouldContain("\"worktreePath\":\"/repo\"");

        current = null;
        using var unavailable = await http.GetAsync("/api/dashboard", _ct);
        (unavailable.StatusCode).ShouldBe(HttpStatusCode.ServiceUnavailable);

        current = owner;
        using var recovered = await http.GetAsync("/api/dashboard", _ct);
        (recovered.StatusCode).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ArtifactEndpoint_ServesOnlyKnownArtifacts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"piston-dashboard-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "report.txt");
        await File.WriteAllTextAsync(path, "test artifact", _ct);
        try
        {
            var engine = new StubEngine();
            engine.TestArtifacts[("run-1", 2)] = path;
            await using var router = new ProtocolRouter(engine);
            await using var host = new DashboardHost();
            await host.StartAsync(router, "http://127.0.0.1:0", () => null, _ct);

            using var http = new HttpClient { BaseAddress = new Uri(host.Url) };
            using var response = await http.GetAsync("/artifacts/run-1/2", _ct);
            (response.StatusCode).ShouldBe(HttpStatusCode.OK);
            (response.Content.Headers.ContentType?.MediaType).ShouldBe("text/plain");
            (await response.Content.ReadAsStringAsync(_ct)).ShouldBe("test artifact");

            using var missing = await http.GetAsync("/artifacts/run-1/3", _ct);
            (missing.StatusCode).ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
