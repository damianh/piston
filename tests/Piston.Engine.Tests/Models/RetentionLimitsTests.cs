// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Xunit;

namespace Piston.Engine.Tests.Models;

public sealed class RetentionLimitsTests
{
    [Fact]
    public void TruncateHead_LeavesShortTextUnchanged_AndMarksLongText()
    {
        const int limit = RetentionLimits.MaxTestTextLength;
        var shortText = new string('s', limit);
        var longText = new string('x', limit + 100);

        (RetentionLimits.TruncateHead(shortText, limit)).ShouldBeSameAs(shortText);
        var truncated = RetentionLimits.TruncateHead(longText, limit)!;
        (truncated.Length).ShouldBeInRange(1, limit);
        (truncated).StartsWith(new string('x', 100), StringComparison.Ordinal).ShouldBeTrue();
        (truncated).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        (truncated).EndsWith("…", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void TruncateHeadTail_KeepsBothEndsWithinLimit()
    {
        const int limit = RetentionLimits.MaxTestTextLength;
        var original = new string('a', limit) + new string('z', limit);

        var truncated = RetentionLimits.TruncateHeadTail(original, limit)!;

        (truncated.Length).ShouldBeInRange(1, limit);
        (truncated).StartsWith(new string('a', 100), StringComparison.Ordinal).ShouldBeTrue();
        (truncated).EndsWith(new string('z', 100), StringComparison.Ordinal).ShouldBeTrue();
        (truncated).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
    }
}
