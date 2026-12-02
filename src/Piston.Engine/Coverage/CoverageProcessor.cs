// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Impact;
using Piston.Engine.Services;

namespace Piston.Engine.Coverage;

/// <summary>
/// Bridges Cobertura XML coverage reports into the <see cref="ICoverageStore"/>.
/// Records the merged report and attributes each project's covered lines only to its own tests.
/// </summary>
internal sealed class CoverageProcessor(ICoberturaParser parser) : ICoverageProcessor
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public async Task<CoverageProcessingResult> ProcessCoverageAsync(
        long runId,
        IReadOnlyList<string> coberturaXmlPaths,
        IReadOnlyList<string> testFqns,
        ICoverageStore store,
        bool isFullRun = false,
        string? sourceRoot = null,
        CoverageImpactOptions? impact = null,
        Func<Action, bool>? commit = null)
    {
        // Aggregate all file→line coverage from all Cobertura reports
        // Key: filePath, Value: set of line numbers with hits > 0
        var coveredLines = new Dictionary<string, HashSet<int>>(PathComparer);
        var reportFiles = new Dictionary<string, FileCoverage>(PathComparer);
        var (parsed, shadowBundles, result) = Parse(coberturaXmlPaths, sourceRoot);
        var parsedAny = parsed.Count > 0;
        foreach (var fileCoverage in parsed.Values.SelectMany(f => f))
        {
            reportFiles[fileCoverage.FilePath] = reportFiles.TryGetValue(fileCoverage.FilePath, out var seen)
                ? MergeFile(seen, fileCoverage)
                : fileCoverage;

            if (!coveredLines.TryGetValue(fileCoverage.FilePath, out var lineSet))
            {
                lineSet = [];
                coveredLines[fileCoverage.FilePath] = lineSet;
            }

            foreach (var line in fileCoverage.Lines)
            {
                if (line.HitCount > 0)
                {
                    _ = lineSet.Add(line.LineNumber);
                }
            }
        }

        var unstableFiles = new HashSet<string>(PathComparer);
        IReadOnlyList<CoverageReportFile>? reportFilesToStore = null;
        var replaceReport = false;
        if (parsedAny)
        {
            var files = new List<CoverageReportFile>();
            foreach (var file in reportFiles.Values)
            {
                if (impact is not null && ModifiedSince(file.FilePath, impact.StartedUtc))
                {
                    _ = unstableFiles.Add(file.FilePath);
                    continue;
                }

                var content = ImpactContent.TryRead(file.FilePath);
                if (impact is not null && (content is null || ModifiedSince(file.FilePath, impact.StartedUtc)))
                {
                    _ = unstableFiles.Add(file.FilePath);
                    continue;
                }

                files.Add(new CoverageReportFile(file, content is null ? null : ImpactContent.Hash(content), content));
            }

            if (unstableFiles.Count > 0)
            {
                result = new CoverageProcessingResult(result.Reports.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value with
                    {
                        SourceChanged = parsed.TryGetValue(pair.Key, out var report)
                            && report.Any(file => unstableFiles.Contains(file.FilePath)),
                    },
                    StringComparer.Ordinal));
                foreach (var file in unstableFiles)
                {
                    _ = coveredLines.Remove(file);
                    DiagnosticLog.Instance?.Write("Coverage", $"Skipped {file}: source changed or could not be read during the run.");
                }
            }

            var completeReports = result.Reports.Values.All(report =>
                report.Error is null && report.FileCount > 0 && !report.SourceChanged);
            reportFilesToStore = files;
            replaceReport = isFullRun && completeReports;
        }

        IReadOnlyList<ImpactRecording> recordings = [];
        if (impact is not null && store is IImpactMapStore)
        {
            var (unverifiedReports, collected) = CollectImpact(runId, impact, parsed, shadowBundles, sourceRoot);
            recordings = collected;
            result = MarkUnverified(result, unverifiedReports);
        }

        Dictionary<string, IReadOnlyList<TestLineCoverage>>? testCoverageMap = null;
        if (coveredLines.Count > 0 && testFqns.Count > 0)
        {
            testCoverageMap = new Dictionary<string, IReadOnlyList<TestLineCoverage>>(StringComparer.Ordinal);
            if (impact is null)
            {
                IReadOnlyList<TestLineCoverage> entries =
                    [.. coveredLines.SelectMany(file => file.Value.Select(line => new TestLineCoverage(file.Key, line, 1)))];
                foreach (var testFqn in testFqns)
                {
                    testCoverageMap[testFqn] = entries;
                }
            }
            else
            {
                foreach (var unit in impact.Units)
                {
                    IReadOnlyList<TestLineCoverage> entries = unit.ReportPaths.Where(parsed.ContainsKey)
                        .SelectMany(path => parsed[path])
                        .Where(file => !unstableFiles.Contains(file.FilePath))
                        .SelectMany(file => file.Lines.Where(line => line.HitCount > 0)
                            .Select(line => new TestLineCoverage(file.FilePath, line.LineNumber, 1)))
                        .Distinct()
                        .ToList();
                    foreach (var testFqn in unit.TestFqns)
                    {
                        testCoverageMap[testFqn] = testCoverageMap.TryGetValue(testFqn, out var earlier)
                            ? [.. earlier.Concat(entries).Distinct()]
                            : entries;
                    }
                }
            }
        }

        var stored = await store.StorePublicationAsync(
            new CoveragePublication(runId, reportFilesToStore, replaceReport, recordings, testCoverageMap), commit)
            .ConfigureAwait(false);
        return result with { PublicationRejected = !stored };
    }

    public bool SupportsPreparedImpact => true;

    public PreparedImpact PrepareImpact(long runId, CoverageImpactOptions impact, string? sourceRoot = null)
    {
        var (parsed, shadowBundles, result) = Parse([.. impact.Units.SelectMany(u => u.ReportPaths).Distinct(StringComparer.Ordinal)], sourceRoot);
        var (unverifiedReports, recordings) = CollectImpact(runId, impact, parsed, shadowBundles, sourceRoot);
        return new PreparedImpact(MarkUnverified(result, unverifiedReports), recordings);
    }

    public async Task<CoverageProcessingResult> RecordImpactAsync(
        long runId, CoverageImpactOptions impact, IImpactMapStore store, string? sourceRoot = null,
        Func<Action, bool>? commit = null)
    {
        var prepared = PrepareImpact(runId, impact, sourceRoot);
        var stored = await store.StoreImpactAsync(prepared.Recordings, commit).ConfigureAwait(false);
        return prepared.Result with { PublicationRejected = !stored };
    }

    private static CoverageProcessingResult MarkUnverified(CoverageProcessingResult result, IReadOnlySet<string> reports) =>
        reports.Count == 0 ? result : new CoverageProcessingResult(result.Reports.ToDictionary(
            pair => pair.Key,
            pair => reports.Contains(pair.Key) ? pair.Value with { SourceChanged = true } : pair.Value,
            StringComparer.Ordinal));

    private (
        Dictionary<string, IReadOnlyList<FileCoverage>> Parsed,
        Dictionary<string, (IReadOnlyList<ModuleCoverageManifest> Manifests, IReadOnlyList<CoveragePayload> Payloads)> ShadowBundles,
        CoverageProcessingResult Result) Parse(
        IReadOnlyList<string> reportPaths, string? sourceRoot)
    {
        var parsed = new Dictionary<string, IReadOnlyList<FileCoverage>>(StringComparer.Ordinal);
        var shadowBundles = new Dictionary<string, (IReadOnlyList<ModuleCoverageManifest> Manifests, IReadOnlyList<CoveragePayload> Payloads)>(StringComparer.Ordinal);
        var results = new Dictionary<string, CoverageReportResult>(StringComparer.Ordinal);
        foreach (var xmlPath in reportPaths)
        {
            try
            {
                IReadOnlyList<FileCoverage> rawFiles;
                if (ShadowCoverageBundle.IsBundlePath(xmlPath))
                {
                    var bundle = ShadowCoverageBundle.Load(xmlPath);
                    var payloads = bundle.PayloadPaths.Select(CoveragePayloadReader.ReadFile).ToList();
                    rawFiles = ShadowCoverageBundle.BuildAggregateFiles(bundle.Manifests, payloads);
                    shadowBundles[xmlPath] = (bundle.Manifests, payloads);
                }
                else
                {
                    rawFiles = parser.Parse(xmlPath).Files;
                }

                var files = rawFiles.Where(f => f.Lines.Count > 0 && (sourceRoot is null
                    || SourceFingerprinter.CoversPath(sourceRoot, f.FilePath))).ToList();
                parsed[xmlPath] = files;
                results[xmlPath] = new CoverageReportResult(files.Count, null);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Xml.XmlException or System.Text.Json.JsonException
                or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                var error = $"Cannot read coverage report {xmlPath}: {ex.Message}";
                results[xmlPath] = new CoverageReportResult(0, error);
                DiagnosticLog.Instance?.Write("Coverage", error);
            }
        }

        return (parsed, shadowBundles, new CoverageProcessingResult(results));
    }

    private static (IReadOnlySet<string> UnverifiedReports, IReadOnlyList<ImpactRecording> Recordings) CollectImpact(
        long runId,
        CoverageImpactOptions impact,
        Dictionary<string, IReadOnlyList<FileCoverage>> parsed,
        Dictionary<string, (IReadOnlyList<ModuleCoverageManifest> Manifests, IReadOnlyList<CoveragePayload> Payloads)> shadowBundles,
        string? sourceRoot)
    {
        var contents = new Dictionary<string, string?>(PathComparer);
        var unverifiedReports = new HashSet<string>(StringComparer.Ordinal);
        var recordings = new List<ImpactRecording>();
        foreach (var unit in impact.Units)
        {
            if (unit.TestFqns.Count == 0 || unit.ReportPaths.Count == 0
                || unit.ReportPaths.Any(path => !parsed.TryGetValue(path, out var files) || files.Count == 0))
            {
                continue;
            }

            var spansByFile = new Dictionary<string, List<LineSpan>>(PathComparer);
            var branchesByFile = new Dictionary<string, List<BranchLine>>(PathComparer);
            var measured = false;
            foreach (var reportPath in unit.ReportPaths)
            {
                if (!parsed.TryGetValue(reportPath, out var reportFiles))
                {
                    continue;
                }

                measured = true;
                foreach (var file in reportFiles)
                {
                    if (!spansByFile.TryGetValue(file.FilePath, out var allSpans))
                    {
                        spansByFile[file.FilePath] = allSpans = [];
                    }

                    var spans = file.GetExecutedSpans();
                    allSpans.AddRange(spans);

                    if (!branchesByFile.TryGetValue(file.FilePath, out var branchLines))
                    {
                        branchesByFile[file.FilePath] = branchLines = [];
                    }

                    branchLines.AddRange(file.Lines
                        .Where(line => line.BranchesTotal > 0)
                        .Select(line => new BranchLine(line.LineNumber, line.BranchesCovered, line.BranchesTotal)));
                }
            }

            if (!measured)
            {
                continue;
            }

            var files = new List<ImpactFile>();
            var sourceUnverified = false;
            foreach (var path in spansByFile.Keys.Concat(branchesByFile.Keys).Distinct(PathComparer))
            {
                if (!contents.TryGetValue(path, out var content))
                {
                    // A file edited after the build started may not be what ran; leave it unmapped so a
                    // change to it is not judged against the wrong snapshot.
                    contents[path] = content = ModifiedSince(path, impact.StartedUtc) ? null : ImpactContent.TryRead(path);
                    if (content is not null && ModifiedSince(path, impact.StartedUtc))
                    {
                        contents[path] = content = null;
                    }
                }

                if (content is not null)
                {
                    var contentHash = ImpactContent.Hash(content);
                    _ = SourceMembers.ParseCached(contentHash, content);
                    files.Add(new ImpactFile(
                        path,
                        LineSpan.Normalize(spansByFile.GetValueOrDefault(path) ?? []),
                        content,
                        branchesByFile.TryGetValue(path, out var branches) ? BranchLine.Merge(branches) : [])
                    {
                        ContentHash = contentHash,
                    });
                }
                else
                {
                    sourceUnverified = true;
                }
            }

            if (sourceUnverified)
            {
                unverifiedReports.UnionWith(unit.ReportPaths);
                continue;
            }

            recordings.Add(new ImpactRecording(
                unit.ProjectPath, impact.Granularity, unit.UnitKey, runId, unit.TestFqns, files, unit.Merge, unit.MethodsComplete)
            {
                TestResultKeys = unit.TestResultKeys,
            });

            if (impact.AttributionGranularity is { } finerGranularity && shadowBundles.Count > 0)
            {
                var scoped = ShadowCoverageBundle.BuildScopedRecordings(
                    runId, unit, finerGranularity, shadowBundles, sourceRoot, impact.StartedUtc, contents, unverifiedReports);
                if (!unit.ReportPaths.Any(unverifiedReports.Contains))
                {
                    recordings.AddRange(scoped);
                }
            }
        }

        return (unverifiedReports, recordings);
    }

    private static bool ModifiedSince(string path, DateTime utc)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path) > utc;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Combines two test projects' coverage of the same file: hits add up, branches take the best.</summary>
    private static FileCoverage MergeFile(FileCoverage a, FileCoverage b)
    {
        var lines = a.Lines.ToDictionary(l => l.LineNumber);
        foreach (var line in b.Lines)
        {
            lines[line.LineNumber] = lines.TryGetValue(line.LineNumber, out var old)
                ? new LineCoverage(
                    line.LineNumber,
                    old.HitCount + line.HitCount,
                    Math.Max(old.BranchesCovered, line.BranchesCovered),
                    Math.Max(old.BranchesTotal, line.BranchesTotal))
                : line;
        }

        return new FileCoverage(a.FilePath, [.. lines.Values.OrderBy(l => l.LineNumber)], a.Module ?? b.Module)
        {
            ExecutedSpans = a.ExecutedSpans is null && b.ExecutedSpans is null
                ? null
                : LineSpan.Normalize([.. a.GetExecutedSpans(), .. b.GetExecutedSpans()]),
        };
    }
}
