// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.IO.Pipelines;
using System.Reflection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Piston.Hosting;
using Piston.Mcp;
using Xunit;

namespace Piston.Tests.Mcp;

public sealed class McpServerVersionTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Initialize_AdvertisesAssemblyProductVersionWithoutCommitMetadata()
    {
        var informationalVersion = typeof(McpServiceRegistration).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.NotNull(informationalVersion);
        var productVersion = informationalVersion.Split('+', 2)[0];

        await ConnectAsync(client =>
        {
            var serverInfo = client.ServerInfo;
            Assert.NotNull(serverInfo);
            var advertisedVersion = serverInfo.Version;
            Assert.NotNull(advertisedVersion);
            Assert.Equal("piston", serverInfo.Name);
            Assert.Equal(productVersion, advertisedVersion);
            Assert.DoesNotContain("+", advertisedVersion);
        });
    }

    [Fact]
    public Task Initialize_TellsTheClientWhichToolsToUseAfterEditingAndBeforeFinishing() =>
        ConnectAsync(client =>
        {
            Assert.Contains("run_affected_tests", client.ServerInstructions, StringComparison.Ordinal);
            Assert.Contains("verify", client.ServerInstructions, StringComparison.Ordinal);
        });

    private async Task ConnectAsync(Action<McpClient> assert)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var host = new McpStdioHost(new McpStdioHostOptions
        {
            ResolveEngine = _ => throw new InvalidOperationException("No engine is needed for the handshake."),
            Input = toServer.Reader.AsStream(),
            Output = toClient.Writer.AsStream(),
            MonitorParentProcess = false,
            Log = _ => { },
        });
        var run = host.RunAsync(shutdown.Token);

        try
        {
            await using var client = await McpClient.CreateAsync(
                new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
                cancellationToken: _ct);

            assert(client);
        }
        finally
        {
            await shutdown.CancelAsync();
            await toServer.Writer.CompleteAsync();
            _ = await run.WaitAsync(TimeSpan.FromSeconds(15), _ct);
        }
    }
}
