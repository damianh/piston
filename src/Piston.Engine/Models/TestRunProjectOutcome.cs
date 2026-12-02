// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

namespace Piston.Engine.Models;

/// <summary>Outcome of one selected test project within a run.</summary>
/// <param name="ProjectPath">The test project.</param>
/// <param name="Status">How its run ended.</param>
/// <param name="TestCount">The tests it reported.</param>
/// <param name="NoTestsReason">Why an unfiltered run of the project reported no tests, when it reported none.</param>
/// <param name="TimedOut">The test that ran longer than the test timeout, when the project's run timed out.</param>
public sealed record TestRunProjectOutcome(
    string ProjectPath,
    ProjectRunStatus Status,
    int TestCount,
    string? NoTestsReason = null,
    TestTimeout? TimedOut = null)
{
    public string ProjectId { get; init; } = ProjectPath;

    /// <summary>Fingerprint of the project's evaluated input closure before the build, when available.</summary>
    public SourceFingerprint? SourceBefore { get; init; }

    /// <summary>Fingerprint of the same input closure after the test run, when available.</summary>
    public SourceFingerprint? SourceAfter { get; init; }

    /// <summary>Watcher generation captured before this project's run, within the originating engine instance.</summary>
    public long? SourceGeneration { get; init; }

    /// <summary>Whether the project's recorded input closure remained current for the run.</summary>
    public ResultFreshness Freshness { get; init; } = ResultFreshness.Unknown;

    /// <summary>The exclusive test resources the project held and how long it waited, when it needed any.</summary>
    public TestProjectResources? Resources { get; init; }

    /// <summary>
    /// Set when a failed project's output looks like a port or container name conflict, with the evidence
    /// and a hint to declare the resource in <c>testResources</c>.
    /// </summary>
    public string? SuspectedResourceConflict { get; init; }
}
