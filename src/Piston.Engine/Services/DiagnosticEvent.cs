// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Engine.Services;

internal enum DiagnosticSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// A problem or lifecycle event worth scanning for, written as one JSON line to the central events file
/// (see <see cref="DiagnosticLogLocation"/>) and as an ordinary line to the diagnostics log.
/// </summary>
/// <param name="Kind">Stable kebab-case identifier, such as <c>project-timed-out</c>.</param>
internal sealed record DiagnosticEvent(string Kind, DiagnosticSeverity Severity, string Message)
{
    public string? RunId { get; init; }

    public string? Project { get; init; }

    public string? Test { get; init; }

    public TimeSpan? Duration { get; init; }
}
