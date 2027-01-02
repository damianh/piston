// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Piston.Mcp.Tools;

[McpServerToolType]
public sealed class OperationTools(McpOperations operations, EngineAvailability? availability = null)
{
    [McpServerTool(Name = "get_mcp_operation"), Description(
        "Wait briefly for an operation returned as pending by run_affected_tests or verify. " +
        "Pass the operation ID from that response. Pending is not a test result or verification. " +
        "For verification, Status: Finished means a fresh check is needed; call verify again for a current verdict.")]
    public async Task<string> GetAsync(
        [Description("Operation ID from the pending response.")] string operationId,
        CancellationToken ct = default)
    {
        availability?.ThrowIfUnavailable();
        var result = await operations.GetAsync(operationId, ct).ConfigureAwait(false);
        availability?.ThrowIfUnavailable();
        return result;
    }
}
