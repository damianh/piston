// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Coverage;
using Xunit;

namespace Piston.Engine.Tests.Coverage;

public sealed class CoverageExporterTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("piston-export-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CoverageFileSummary Summary(string path, string module, bool stale = false) =>
        new(path, module, 0, 0, 0, 0, stale, IsPartial: false, "hash", 1, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

    private (CoverageReportSnapshot Report, Dictionary<string, FileCoverageSnapshot> Files) Sample()
    {
        var a = Path.Combine(_root, "src", "A.cs");
        var b = Path.Combine(_root, "src", "B.cs");
        var stale = Path.Combine(_root, "src", "Stale.cs");
        var files = new Dictionary<string, FileCoverageSnapshot>
        {
            [a] = new(Summary(a, "Lib"), [new(1, 3), new(2, 0), new(4, 1, 1, 2)]),
            [b] = new(Summary(b, "Other"), [new(7, 2)]),
            [stale] = new(Summary(stale, "Lib", stale: true), [new(1, 1)]),
        };
        return (new CoverageReportSnapshot(files.Values.Select(f => f.File).ToList()), files);
    }

    [Theory]
    [InlineData("lcov", CoverageExportFormat.Lcov)]
    [InlineData("LCOV", CoverageExportFormat.Lcov)]
    [InlineData("cobertura", CoverageExportFormat.Cobertura)]
    [InlineData("xml", CoverageExportFormat.Cobertura)]
    public void TryParseFormat_AcceptsKnownNames(string value, CoverageExportFormat expected)
    {
        (CoverageExporter.TryParseFormat(value, out var format)).ShouldBeTrue();
        (format).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("html")]
    public void TryParseFormat_RejectsOthers(string? value) =>
        (CoverageExporter.TryParseFormat(value, out _)).ShouldBeFalse();

    [Fact]
    public void Lcov_WritesRecordsForFreshFiles()
    {
        var (report, files) = Sample();

        var export = CoverageExporter.Export(CoverageExportFormat.Lcov, report, p => files.GetValueOrDefault(p), _root);

        (export.FileCount).ShouldBe(2);
        (export.StaleFilesSkipped).ShouldBe(1);
        var expected = $"""
            TN:
            SF:{Path.Combine(_root, "src", "A.cs")}
            BRDA:4,0,0,1
            BRDA:4,0,1,0
            BRF:2
            BRH:1
            DA:1,3
            DA:2,0
            DA:4,1
            LF:3
            LH:2
            end_of_record
            TN:
            SF:{Path.Combine(_root, "src", "B.cs")}
            DA:7,2
            LF:1
            LH:1
            end_of_record

            """.ReplaceLineEndings("\n");
        (export.Content).ShouldBe(expected);
    }

    [Fact]
    public void Cobertura_RoundTripsThroughTheParser()
    {
        var (report, files) = Sample();

        var export = CoverageExporter.Export(CoverageExportFormat.Cobertura, report, p => files.GetValueOrDefault(p), _root);
        var path = Path.Combine(_root, "coverage.cobertura.xml");
        File.WriteAllText(path, export.Content);
        var parsed = new CoberturaParser().Parse(path);

        (export.Content).StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", StringComparison.Ordinal).ShouldBeTrue();
        (export.Content).Contains("lines-valid=\"4\"", StringComparison.Ordinal).ShouldBeTrue();
        (export.Content).Contains("filename=\"src/A.cs\"", StringComparison.Ordinal).ShouldBeTrue();
        (parsed.Files.Count).ShouldBe(2);
        var a = (parsed.Files).Where(f => f.FilePath == Path.Combine(_root, "src", "A.cs")).ShouldHaveSingleItem();
        (a.Module).ShouldBe("Lib");
        (a.Lines).ShouldBe(files[a.FilePath].Lines);
        (parsed.Files).Any(f => f.FilePath.EndsWith("Stale.cs", StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Fact]
    public void Export_EmptyReport_IsValid()
    {
        var export = CoverageExporter.Export(CoverageExportFormat.Cobertura, new([]), _ => null, _root);

        (export.FileCount).ShouldBe(0);
        (export.Content).Contains("lines-valid=\"0\"", StringComparison.Ordinal).ShouldBeTrue();
    }
}
