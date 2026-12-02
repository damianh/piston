// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestSelectionFilterTests
{
    [Fact]
    public void NoTests_IsNoFilter()
    {
        (TestSelectionFilter.Build(null)).ShouldBeNull();
        (TestSelectionFilter.Build([])).ShouldBeNull();
    }

    [Fact]
    public void Methods_AreMatchedByName_OnceEach()
    {
        var filter = TestSelectionFilter.Build(["Ns.C.B", "Ns.C.A(x: 1)", "Ns.C.A(x: \"a.b\")", "Ns.C.B"]);

        (filter).ShouldBe("FullyQualifiedName=Ns.C.A|FullyQualifiedName=Ns.C.B");
    }

    [Fact]
    public void FilterSyntax_IsEscaped()
    {
        var filter = TestSelectionFilter.Build([@"Ns.C<T>.A!=B~C\D"]);

        (filter).ShouldBe(@"FullyQualifiedName=Ns.C<T>.A\!\=B\~C\\D");
    }

    [Fact]
    public void CustomDisplayName_IsMatchedByItsMethod()
    {
        static TestResult T(string identity, string? method) =>
            new(identity, identity, TestStatus.Passed, TimeSpan.Zero, null, null, null, null) { Method = method };

        var known = new[]
        {
            T("Ns.C.nice name", "Ns.C.M"),
            T("Ns.C.Theory(x: 1)", "Ns.C.Theory"),
            T("Ns.C.Other", null),
        };

        var filter = TestSelectionFilter.Build(["Ns.C.nice name", "Ns.C.Theory", "Ns.C.Unknown"], known);

        (filter).ShouldBe("FullyQualifiedName=Ns.C.M|FullyQualifiedName=Ns.C.Theory|FullyQualifiedName=Ns.C.Unknown");
    }

    [Fact]
    public void CustomDisplayNames_SharingAName_SelectOnlyTheirOwnMethod()
    {
        static TestResult T(string identity, string method) =>
            new(identity, identity, TestStatus.Passed, TimeSpan.Zero, null, null, null, null) { Method = method };

        var known = new[]
        {
            T("Ns.C.checkout (guest)", "Ns.C.GuestCheckout"),
            T("Ns.C.checkout (member)", "Ns.C.MemberCheckout"),
        };

        (TestSelectionFilter.Build(["Ns.C.checkout (guest)"], known)).ShouldBe("FullyQualifiedName=Ns.C.GuestCheckout");
        (TestSelectionFilter.Build(["Ns.C.checkout"], known)).ShouldBe("FullyQualifiedName=Ns.C.GuestCheckout|FullyQualifiedName=Ns.C.MemberCheckout");
    }

    [Theory]
    [InlineData("X\" --settings \"/tmp/extra.runsettings")]
    [InlineData("Ns.C.say \"hi\"")]
    public void DoubleQuote_IsRejected(string test)
    {
        var ex = (() => TestSelectionFilter.Build([test])).ShouldThrowExactly<ArgumentException>();

        (ex.Message).Contains("double quote", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public void DoubleQuoteInArguments_IsIgnoredWithThem() =>
        (TestSelectionFilter.Build(["Ns.C.M(s: \"a\")"])).ShouldBe("FullyQualifiedName=Ns.C.M");

    [Fact]
    public void ManyMethods_AreMatchedByClass()
    {
        var tests = Enumerable.Range(0, TestSelectionFilter.MaxConditions + 1)
            .Select(i => $"Ns.C{i % 2}.M{i}")
            .ToList();

        var filter = TestSelectionFilter.Build(tests);

        (filter).ShouldBe("FullyQualifiedName~Ns.C0.|FullyQualifiedName~Ns.C1.");
    }

    [Fact]
    public void ManyClasses_RunEverything()
    {
        var tests = Enumerable.Range(0, TestSelectionFilter.MaxConditions + 1)
            .Select(i => $"Ns.C{i}.M")
            .ToList();

        (TestSelectionFilter.Build(tests)).ShouldBeNull();
    }
}
