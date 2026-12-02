// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Protocol.Dtos;
using Piston.Web.Models;
using Xunit;

namespace Piston.Tests.Web;

public sealed class TestRetriesTests
{
    private static TestResultDto Result(TestStatusDto status, params TestAttemptDto[] attempts) =>
        new("A.B", "B", status, 1, null, null, null, null, Attempts: attempts.Length == 0 ? null : attempts);

    private static TestAttemptDto Attempt(TestStatusDto status, string? message = null) => new(status, 1, message, null);

    [Fact]
    public void DescribesHowARetriedTestEnded()
    {
        (TestRetries.Describe(Result(TestStatusDto.Passed))).ShouldBeNull();
        (TestRetries.Describe(Result(TestStatusDto.Passed, Attempt(TestStatusDto.Failed)))).ShouldBe("Passed on attempt 2 after 1 failure");
        (TestRetries.Describe(Result(TestStatusDto.Passed, Attempt(TestStatusDto.Failed), Attempt(TestStatusDto.Failed)))).ShouldBe("Passed on attempt 3 after 2 failures");
        (TestRetries.Describe(Result(TestStatusDto.Failed, Attempt(TestStatusDto.Failed)))).ShouldBe("Failed all 2 attempts");
    }

    [Fact]
    public void DescribesStoredRetries()
    {
        (TestRetries.Describe(new StoredTestResultDto("P", "A.B", "Passed", 1, null, null))).ShouldBeNull();
        (TestRetries.Describe(
            new StoredTestResultDto("P", "A.B", "Passed", 1, null, null, [new StoredAttemptDto("Failed", 1, "boom")]))).ShouldBe("Passed on attempt 2 after 1 failure");
    }

    [Fact]
    public void FirstLineFallsBackToStatus()
    {
        (TestRetries.FirstLine("boom\r\nat X()", "Failed")).ShouldBe("boom");
        (TestRetries.FirstLine(null, "Failed")).ShouldBe("Failed");
        (TestRetries.FirstLine("  ", "Failed")).ShouldBe("Failed");
    }

    [Fact]
    public void FlakyTitleCarriesTheEvidence()
    {
        var at = new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var evidence = new FlakyEvidenceDto("abc", 1, 1, 1, ["feature-x"], "Passed 1 and failed 1 time(s) on source abc.",
        [
            new("r2", at, "Passed", 1, null),
            new("r9", at, "Failed", 0, "feature-x"),
        ]);

        (TestRetries.FlakyTitle(evidence)).ShouldBe("Flaky: Passed 1 and failed 1 time(s) on source abc.");
        (TestRetries.FlakyTitle(null)).ShouldBe("Flaky: passed and failed on the same source");
        var lines = TestRetries.DescribeOutcomes(evidence).Split(Environment.NewLine);
        (lines[0]).ShouldEndsWith("Passed run r2 retry 1");
        (lines[1]).ShouldEndsWith("Failed run r9 in worktree feature-x");
    }
}
