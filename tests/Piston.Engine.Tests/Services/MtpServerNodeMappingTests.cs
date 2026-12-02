// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json;
using Piston.Engine.Models;
using Piston.Engine.Services;
using Xunit;

namespace Piston.Engine.Tests.Services;

public sealed class MtpServerNodeMappingTests
{
    // Shape of a node reported by xunit.v3 in Microsoft.Testing.Platform server mode.
    private static JsonElement Node(string extra = "") => JsonDocument.Parse($$"""
        {
          "uid": "abc",
          "display-name": "Mt.Deep.A.Th(n: 1)",
          "location.type": "Mt.Deep.A",
          "location.method": "Th(System.Int32)",
          "node-type": "action",
          "execution-state": "discovered",
          "traits": [ { "key": "Category", "value": "Slow" }, { "Owner": "damian" } ]
          {{extra}}
        }
        """).RootElement;

    [Theory]
    [InlineData("FullyQualifiedName", new[] { "Mt.Deep.A.Th(n: 1)", "Mt.Deep.A.Th(n: 1) #ba7816bf", "Mt.Deep.A.Th" })]
    [InlineData("Name", new[] { "Mt.Deep.A.Th(n: 1)", "Th" })]
    [InlineData("ClassName", new[] { "Mt.Deep.A" })]
    [InlineData("Category", new[] { "Slow" })]
    [InlineData("TestCategory", new[] { "Slow" })]
    [InlineData("owner", new[] { "damian" })]
    [InlineData("Priority", new string[0])]
    public void FilterValues_MapVsTestPropertiesToNodeFields(string property, string[] expected) =>
        (MtpTestProcessRunner.FilterValues(Node(), property)).ShouldBe(expected);

    [Fact]
    public void FilterExpression_MatchesNodesLikeDotnetTest()
    {
        bool Matches(string filter)
        {
            (TestFilterExpression.TryParse(filter, out var expression)).ShouldBeTrue();
            return expression!.Matches(p => MtpTestProcessRunner.FilterValues(Node(), p));
        }

        (Matches("FullyQualifiedName=Mt.Deep.A.Th")).ShouldBeTrue();
        (Matches("FullyQualifiedName=Mt.Deep.A.Th\\(n: 1\\) #ba7816bf")).ShouldBeTrue();
        (Matches("FullyQualifiedName=Mt.Deep.A.Th\\(n: 1\\) #00000000")).ShouldBeFalse();
        (Matches("Mt.Deep.A")).ShouldBeTrue();
        (Matches("Category=Slow&ClassName=Mt.Deep.A")).ShouldBeTrue();
        (Matches("Category!=Slow")).ShouldBeFalse();
    }

    [Theory]
    [InlineData("in-progress", TestStatus.Running)]
    [InlineData("passed", TestStatus.Passed)]
    [InlineData("skipped", TestStatus.Skipped)]
    [InlineData("failed", TestStatus.Failed)]
    [InlineData("timed-out", TestStatus.Failed)]
    [InlineData("error", TestStatus.Failed)]
    [InlineData("discovered", TestStatus.NotRun)]
    [InlineData(null, TestStatus.NotRun)]
    public void MapState_MapsExecutionStates(string? state, TestStatus expected) =>
        (MtpTestProcessRunner.MapState(state)).ShouldBe(expected);

    [Fact]
    public void ToTestResult_CarriesDurationErrorAndOutput()
    {
        var node = Node("""
            , "time.duration-ms": 12.5,
            "error.message": "Assert.Equal() Failure",
            "assert.expected": "1",
            "assert.actual": "2",
            "error.stacktrace": "at Mt.Deep.A.Th()",
            "standardOutput": "hello",
            "standardError": "stderr",
            "attachments.0.uri": "file:///tmp/report.txt",
            "attachments.0.display-name": "report.txt",
            "attachments.0.description": "test report"
            """);

        var result = MtpTestProcessRunner.ToTestResult(node, "/bin/Mt.dll", TestStatus.Failed);

        (result.FullyQualifiedName).ShouldBe("Mt.Deep.A.Th(n: 1) #ba7816bf");
        (result.DisplayName).ShouldBe("Th(n: 1)");
        (result.Method).ShouldBe("Mt.Deep.A.Th");
        (result.Status).ShouldBe(TestStatus.Failed);
        (result.Duration).ShouldBe(TimeSpan.FromMilliseconds(12.5));
        (result.ErrorMessage).StartsWith("Assert.Equal() Failure", StringComparison.Ordinal).ShouldBeTrue();
        (result.ErrorMessage).Contains("Expected: 1", StringComparison.Ordinal).ShouldBeTrue();
        (result.ErrorMessage).Contains("Actual:   2", StringComparison.Ordinal).ShouldBeTrue();
        (result.StackTrace).ShouldBe("at Mt.Deep.A.Th()");
        (result.Output).ShouldBe("hello");
        (result.ErrorOutput).ShouldBe("stderr");
        var attachment = (result.Attachments).ShouldHaveSingleItem();
        (attachment.Path).EndsWith("report.txt", StringComparison.Ordinal).ShouldBeTrue();
        (attachment.DisplayName).ShouldBe("report.txt");
        (attachment.Description).ShouldBe("test report");
        (result.Source).ShouldBe("/bin/Mt.dll");
    }

    [Fact]
    public void ToTestResult_QualifiesBareDisplayNamesWithTheirClass()
    {
        var first = TestResultFor(ClassNode("FirstTests", "Passes", "Passes()"));
        var second = TestResultFor(ClassNode("SecondTests", "Passes", "Passes()"));

        (first.FullyQualifiedName).ShouldBe("Mt.FirstTests.Passes");
        (second.FullyQualifiedName).ShouldBe("Mt.SecondTests.Passes");
        (second.ResultKey).ShouldNotBe(first.ResultKey);
        (first.DisplayName).ShouldBe("Passes");
    }

    [Fact]
    public void FilterValues_IncludesClassQualifiedParameterizedDisplayName()
    {
        var node = ClassNode("DataTests", "Add (1, 2)", "Add(System.Int32, System.Int32)");

        (MtpTestProcessRunner.FilterValues(node, "FullyQualifiedName")).ShouldBe(["Add (1, 2)", "Mt.DataTests.Add (1, 2)", "Mt.DataTests.Add"]);
    }

    [Fact]
    public void ToTestResult_KeepsParameterizedDisplayNamesDistinct()
    {
        var first = TestResultFor(ClassNode("DataTests", "Add (1, 2)", "Add(System.Int32, System.Int32)"));
        var second = TestResultFor(ClassNode("DataTests", "Add (3, 4)", "Add(System.Int32, System.Int32)"));

        (first.FullyQualifiedName).ShouldBe("Mt.DataTests.Add (1, 2)");
        (second.FullyQualifiedName).ShouldBe("Mt.DataTests.Add (3, 4)");
        (second.ResultKey).ShouldNotBe(first.ResultKey);
    }

    [Fact]
    public void ToTestResult_FallsBackToDisplayNameWhenClassIsMissing()
    {
        var node = JsonDocument.Parse("""{ "display-name": "Passes", "node-type": "action" }""").RootElement;

        var result = MtpTestProcessRunner.ToTestResult(node, "/bin/Mt.dll", TestStatus.NotRun);

        (result.FullyQualifiedName).ShouldBe("Passes");
        (result.DisplayName).ShouldBe("Passes");
    }

    private static TestResult TestResultFor(JsonElement node) =>
        MtpTestProcessRunner.ToTestResult(node, "/bin/Mt.dll", TestStatus.NotRun);

    private static JsonElement ClassNode(string type, string displayName, string method) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["display-name"] = displayName,
            ["location.type"] = $"Mt.{type}",
            ["location.method"] = method,
            ["node-type"] = "action",
        })).RootElement;

    [Fact]
    public void ToTestResult_TruncatesLargeTextFields()
    {
        var limit = RetentionLimits.MaxTestTextLength;
        var node = Node($$"""
            , "standardOutput": "{{new string('a', limit)}}{{new string('z', limit)}}",
              "error.message": "{{new string('e', limit + 100)}}",
              "error.stacktrace": "{{new string('s', limit + 100)}}"
            """);

        var result = MtpTestProcessRunner.ToTestResult(node, "/bin/Mt.dll", TestStatus.Failed);

        (result.Output!.Length).ShouldBeInRange(1, limit);
        (result.Output).StartsWith(new string('a', 100), StringComparison.Ordinal).ShouldBeTrue();
        (result.Output).EndsWith(new string('z', 100), StringComparison.Ordinal).ShouldBeTrue();
        (result.Output).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        (result.ErrorMessage!.Length).ShouldBeInRange(1, limit);
        (result.ErrorMessage).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
        (result.StackTrace!.Length).ShouldBeInRange(1, limit);
        (result.StackTrace).Contains("characters truncated", StringComparison.Ordinal).ShouldBeTrue();
    }

    private static JsonElement Named(string uid, string state) => JsonDocument.Parse($$"""
        { "uid": "{{uid}}", "display-name": "Mt.A.Same", "node-type": "action", "execution-state": "{{state}}" }
        """).RootElement;

    // xUnit truncates long theory arguments, so distinct cases can report the same display name.
    private static JsonElement TruncatedCase(string uid, string state, string method = "Th(System.String)") =>
        JsonSerializer.SerializeToElement(new Dictionary<string, string>
        {
            ["uid"] = uid,
            ["display-name"] = "Mt.A.Th(s: \"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"···)",
            ["location.type"] = "Mt.A",
            ["location.method"] = method,
            ["node-type"] = "action",
            ["execution-state"] = state,
        });

    [Fact]
    public void ApplyRunUpdates_GivesCasesSharingATruncatedDisplayNameDistinctStableIdentities()
    {
        var live = new Dictionary<string, TestResult>(StringComparer.Ordinal);
        var discovered = new List<TestResult>();
        (MtpTestProcessRunner.AddDiscovered(
            discovered, new HashSet<string>(StringComparer.Ordinal), [TruncatedCase("1", "discovered"), TruncatedCase("2", "discovered")], null, "/bin/Mt.dll")).ShouldBeTrue();

        MtpTestProcessRunner.ApplyRunUpdates(live, [TruncatedCase("1", "failed"), TruncatedCase("2", "passed")], "/bin/Mt.dll");

        var results = live.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();
        (results.Select(t => t.Status)).ShouldBe([TestStatus.Failed, TestStatus.Passed]);
        (results.Select(t => t.ResultKey).Distinct(StringComparer.Ordinal).Count()).ShouldBe(2);
        (results.Select(t => t.FullyQualifiedName)).ShouldBe(discovered.Select(t => t.FullyQualifiedName));
        foreach (var t in results)
{
    {
            (t.FullyQualifiedName).ShouldMatchRegex("^Mt\\.A\\.Th\\(s: \".*\"···\\) #[0-9a-f]{8}$");
            (t.DisplayName).StartsWith("Th(s: ", StringComparison.Ordinal).ShouldBeTrue();
            (t.Method).ShouldBe("Mt.A.Th");
        }
};
    }

    [Theory]
    [InlineData("Th")]
    [InlineData("Th()")]
    public void ToTestResult_DoesNotSuffixTestsWithoutParameters(string method)
    {
        var result = TestResultFor(TruncatedCase("1", "passed", method));

        (result.FullyQualifiedName).Contains(" #", StringComparison.Ordinal).ShouldBeFalse();
    }

    [Fact]
    public void AddDiscovered_KeepsDistinctNodesSharingADisplayName_AndDropsRepeatedUpdates()
    {
        var tests = new List<TestResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        (MtpTestProcessRunner.AddDiscovered(tests, seen, [Named("1", "discovered"), Named("2", "discovered")], null, "/bin/Mt.dll")).ShouldBeTrue();
        (MtpTestProcessRunner.AddDiscovered(tests, seen, [Named("1", "discovered")], null, "/bin/Mt.dll")).ShouldBeFalse();

        (tests.Count).ShouldBe(2);
        foreach (var t in tests)
{
    (t.FullyQualifiedName).ShouldBe("Mt.A.Same");
};
    }

    [Fact]
    public void ApplyRunUpdates_KeepsOppositeOutcomesOfNodesSharingADisplayName()
    {
        var live = new Dictionary<string, TestResult>(StringComparer.Ordinal);

        MtpTestProcessRunner.ApplyRunUpdates(live, [Named("1", "in-progress"), Named("2", "in-progress")], "/bin/Mt.dll");
        MtpTestProcessRunner.ApplyRunUpdates(live, [Named("1", "failed")], "/bin/Mt.dll");
        MtpTestProcessRunner.ApplyRunUpdates(live, [Named("2", "passed")], "/bin/Mt.dll");

        (live.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value.Status)).ShouldBe([TestStatus.Failed, TestStatus.Passed]);
        foreach (var t in live.Values)
{
    (t.FullyQualifiedName).ShouldBe("Mt.A.Same");
};
    }
}
