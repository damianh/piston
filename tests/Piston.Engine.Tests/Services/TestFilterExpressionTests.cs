// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class TestFilterExpressionTests
{
    private static bool Matches(string filter, string fqn, string? category = null)
    {
        (TestFilterExpression.TryParse(filter, out var expression)).ShouldBeTrue();
        return expression!.Matches(property => property.ToUpperInvariant() switch
        {
            "FULLYQUALIFIEDNAME" => [fqn],
            "NAME" => [fqn[(fqn.LastIndexOf('.') + 1)..]],
            "CATEGORY" when category is not null => [category],
            _ => [],
        });
    }

    [Theory]
    [InlineData("FullyQualifiedName=A.B.Test", true)]
    [InlineData("fullyqualifiedname=a.b.test", true)]
    [InlineData("FullyQualifiedName=A.B", false)]
    [InlineData("FullyQualifiedName~B.Te", true)]
    [InlineData("FullyQualifiedName!=A.B.Test", false)]
    [InlineData("FullyQualifiedName!~Other", true)]
    [InlineData("B.Test", true)]
    [InlineData("Name=Test", true)]
    [InlineData("Name=Other|Name=Test", true)]
    [InlineData("Name=Test&FullyQualifiedName~Other", false)]
    [InlineData("(Name=Other|Name=Test)&FullyQualifiedName~A.", true)]
    [InlineData(" Name = Test ", true)]
    public void EvaluatesConditionsAndOperators(string filter, bool expected) =>
        (Matches(filter, "A.B.Test")).ShouldBe(expected);

    [Fact]
    public void MissingPropertyMatchesOnlyNegatedConditions()
    {
        (Matches("Category=Slow", "A.B.Test")).ShouldBeFalse();
        (Matches("Category!=Slow", "A.B.Test")).ShouldBeTrue();
        (Matches("Category=Slow", "A.B.Test", category: "slow")).ShouldBeTrue();
    }

    [Fact]
    public void EscapedAndParenthesizedValuesAreLiteral()
    {
        (Matches("FullyQualifiedName=A.T(x: a\\|b)", "A.T(x: a|b)")).ShouldBeTrue();
        (Matches("FullyQualifiedName=A.T(n: 1)", "A.T(n: 1)")).ShouldBeTrue();
        (Matches("(FullyQualifiedName=A.T(n: 1))|Name=Z", "A.T(n: 1)")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("Name=")]
    [InlineData("(Name=Test")]
    [InlineData("Name=Test)")]
    [InlineData("Name=Test|")]
    [InlineData("&Name=Test")]
    public void RejectsUnsupportedSyntax(string filter) =>
        (TestFilterExpression.TryParse(filter, out _)).ShouldBeFalse();
}
