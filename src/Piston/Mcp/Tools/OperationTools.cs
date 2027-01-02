// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Piston.Mcp.Tools;

[McpServerToolType]
public sealed class OperationTools(McpOperations operations)
{
    [McpServerTool(Name = "get_mcp_operation"), Description(
        "Wait briefly for an operation returned as pending by run_affected_tests or verify. " +
        "Pass the operation ID from that response. Pending is not a test result or verification.")]
    public Task<string> GetAsync(
        [Description("Operation ID from the pending response.")] string operationId,
        CancellationToken ct = default) => operations.GetAsync(operationId, ct);
}
