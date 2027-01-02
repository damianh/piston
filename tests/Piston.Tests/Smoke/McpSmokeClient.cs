// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Piston.Tests.Smoke;

internal static class McpSmokeClient
{
    public static async Task<CallToolResult> CallAsync(
        McpClient client, string tool, Dictionary<string, object?>? arguments, CancellationToken ct)
    {
        string? operationId = null;
        while (true)
        {
            var result = await client.CallToolAsync(operationId is null ? tool : "get_mcp_operation",
                operationId is null ? arguments : new Dictionary<string, object?> { ["operationId"] = operationId },
                cancellationToken: ct);
            var text = string.Join('\n', result.Content.OfType<TextContentBlock>().Select(c => c.Text));
            if (result.IsError == true && text.Contains("Piston is starting. Retry this tool shortly.", StringComparison.Ordinal))
            {
                await Task.Delay(100, ct);
                continue;
            }
            if (result.IsError != true && text.StartsWith("Status: Pending", StringComparison.Ordinal))
            {
                operationId = text.Split('\n')
                    .FirstOrDefault(line => line.StartsWith("Operation: ", StringComparison.Ordinal))?["Operation: ".Length..].Trim()
                    ?? throw new InvalidOperationException("Pending MCP operation has no ID.");
                continue;
            }
            if (result.IsError != true && operationId is not null
                && text.StartsWith("Status: Finished", StringComparison.Ordinal))
            {
                operationId = null;
                continue;
            }
            return result;
        }
    }
}
