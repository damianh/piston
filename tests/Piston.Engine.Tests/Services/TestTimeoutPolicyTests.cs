// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestTimeoutPolicyTests
{
    [Fact]
    public void HangThresholdIsHalfTheTimeoutByDefault()
    {
        var policy = new TestTimeoutPolicy(() => TimeSpan.FromMinutes(2));

        (policy.Timeout).ShouldBe(TimeSpan.FromMinutes(2));
        (policy.HangThreshold).ShouldBe(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void WithoutATimeoutTheHangThresholdIsTheDefault()
    {
        var policy = new TestTimeoutPolicy(() => null);

        (policy.Timeout).ShouldBeNull();
        (policy.HangThreshold).ShouldBe(TestTimeoutPolicy.DefaultHangThreshold);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(90, 90)]
    public void AnExplicitHangThresholdWins(int seconds, int? expected)
    {
        var policy = new TestTimeoutPolicy(() => TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(seconds));

        (policy.HangThreshold).ShouldBe(expected is { } s ? TimeSpan.FromSeconds(s) : null);
    }

    [Fact]
    public void RefreshPicksUpChangesAndKeepsTheLastValueWhenTheProviderFails()
    {
        Func<TimeSpan?> current = () => TimeSpan.FromSeconds(30);
        var policy = new TestTimeoutPolicy(() => current());

        current = () => TimeSpan.FromSeconds(10);
        (policy.Timeout).ShouldBe(TimeSpan.FromSeconds(30));
        policy.Refresh();
        (policy.Timeout).ShouldBe(TimeSpan.FromSeconds(10));

        current = () => throw new IOException("locked");
        policy.Refresh();
        (policy.Timeout).ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void ProviderFailingOnTheFirstRead_UsesTheDefaultTimeout()
    {
        var policy = new TestTimeoutPolicy(() => throw new IOException("locked"));

        (policy.Timeout).ShouldBe(TestTimeoutPolicy.DefaultTimeout);
    }
}
