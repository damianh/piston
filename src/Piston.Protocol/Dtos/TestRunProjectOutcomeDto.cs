// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Protocol.Dtos;

/// <summary>The outcome of running one test project.</summary>
public sealed record TestRunProjectOutcomeDto(
    string ProjectPath,
    string ProjectId,
    string Status,
    int TestCount,
    string? NoTestsReason,
    string? TimedOutTest,
    double? TestTimeoutMs)
{
    /// <summary>True when the project's run was stopped on request rather than by the test timeout.</summary>
    public bool? Stopped { get; init; }

    /// <summary>Project-closure freshness at the end of the run; null for an older server.</summary>
    public string? Freshness { get; init; }

    /// <summary>Project-closure source fingerprint before the build, when available.</summary>
    public SourceFingerprintDto? SourceBefore { get; init; }

    /// <summary>Project-closure source fingerprint after the run, when available.</summary>
    public SourceFingerprintDto? SourceAfter { get; init; }
}
