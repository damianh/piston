// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;

namespace Piston.Engine.Scheduling;

internal sealed record RetryGroup(
    IReadOnlyList<string>? Targets, IReadOnlyList<TestSuite> Suites, List<(string Suite, TestResult Test)> Failed);

internal sealed record RetryAssessment(string? SkippedReason, IReadOnlyList<ProjectTestResult> Interrupted);

// Pure retry decisions, independent of execution, state publication and artifact retention.
internal static class RetryPolicy
{
    public static (List<RetryGroup> Groups, List<string> Reasons) Plan(
        string solutionPath, IReadOnlyList<string>? targets, IReadOnlyList<TestSuite> suites,
        IReadOnlyList<ProjectTestResult> projects, int maxFailures)
    {
        var groups = projects.Count > 0
            ? projects
                .Where(p => p.TimedOut is null)
                .Select(p => (Targets: string.Equals(p.ProjectPath, solutionPath, StringComparison.Ordinal) ? null : (IReadOnlyList<string>)[p.ProjectPath], p.Suites))
                .ToList()
            : [(Targets: targets, Suites: suites)];
        var reasons = new List<string>();
        if (projects.Any(p => p.TimedOut is not null && p.Suites.SelectMany(s => s.Tests).Any(t => t.Status == TestStatus.Failed)))
        {
            reasons.Add("Tests of a project that timed out are not retried.");
        }

        var failing = groups
            .Select(g => new RetryGroup(g.Targets, g.Suites, g.Suites
                .SelectMany(s => s.Tests
                    .GroupBy(t => t.ResultKey, StringComparer.Ordinal)
                    .Where(d => d.Count() == 1 && d.First().Status == TestStatus.Failed)
                    .Select(d => (Suite: s.Name, Test: d.First())))
                .ToList()))
            .Where(g => g.Failed.Count > 0)
            .ToList();
        var failedCount = failing.Sum(g => g.Failed.Count);
        if (failedCount > maxFailures)
        {
            reasons.Insert(0, $"{failedCount} tests failed; runs with more than {maxFailures} failed tests are not retried.");
            failing.Clear();
        }

        return (failing, reasons);
    }

    public static RetryAssessment Assess(
        RetryGroup group, TestRunResult result, IReadOnlyList<ProjectTestResult> completed)
    {
        var projects = completed.Concat(result.Projects).ToArray();
        var interrupted = projects.Where(p => p.Cancelled || p.Superseded).ToArray();
        if (interrupted.Length > 0)
        {
            return new RetryAssessment(
                "A retry was cancelled or superseded, so its results were not used and its tests were not retried again.",
                interrupted);
        }

        if (result.RunnerError is not null
            || projects.Any(p => p.Crashed || p.TimedOut is not null || p.RunnerError is not null))
        {
            return new RetryAssessment(
                "A retry crashed, timed out or did not run, so its results were not used and its tests were not retried again.", []);
        }

        if (result.Suites.Any(s => s.Tests.Any(t =>
            t.Status == TestStatus.Failed && !group.Failed.Any(f => f.Suite == s.Name && f.Test.ResultKey == t.ResultKey))))
        {
            return new RetryAssessment(
                "A retry failed tests that were not being retried, so its results were not used and its tests were not retried again.", []);
        }

        return new RetryAssessment(null, []);
    }

    public static Dictionary<(string Suite, string ResultKey), TestResult> Match(IReadOnlyList<TestSuite> suites) =>
        suites.SelectMany(s => s.Tests.Select(t => (Suite: s.Name, Test: t)))
            .GroupBy(r => (r.Suite, r.Test.ResultKey))
            .Where(g => g.Count() == 1 && g.First().Test.Status is TestStatus.Passed or TestStatus.Failed)
            .ToDictionary(g => g.Key, g => g.First().Test);
}
