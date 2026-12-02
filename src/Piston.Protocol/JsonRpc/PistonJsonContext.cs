// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Piston.Protocol.Dtos;
using Piston.Protocol.Messages;

namespace Piston.Protocol.JsonRpc;

/// <summary>
/// Compile-time STJ source-generation context for all types that cross the JSON-RPC wire.
/// Replaces reflection-based serialization to eliminate JIT overhead on first use.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString,
    WriteIndented = false,
    UseStringEnumConverter = true)]

// ── Envelope types (nested in JsonRpcSerializer) ──────────────────────────
[JsonSerializable(typeof(JsonRpcSerializer.RequestEnvelope))]
[JsonSerializable(typeof(JsonRpcSerializer.ResponseEnvelope))]
[JsonSerializable(typeof(JsonRpcSerializer.NotificationEnvelope))]
[JsonSerializable(typeof(JsonRpcSerializer.ErrorEnvelope))]

// ── JsonNode for envelope Params/Result/Data ─────────────────────────────
[JsonSerializable(typeof(JsonNode))]

// ── DTO records ───────────────────────────────────────────────────────────
[JsonSerializable(typeof(TestResultDto))]
[JsonSerializable(typeof(TestSuiteDto))]
[JsonSerializable(typeof(TestRunProjectOutcomeDto))]
[JsonSerializable(typeof(BuildResultDto))]
[JsonSerializable(typeof(BuildStatusDto))]
[JsonSerializable(typeof(PistonPhaseDto))]
[JsonSerializable(typeof(TestStatusDto))]
[JsonSerializable(typeof(CoverageLineDto))]
[JsonSerializable(typeof(FileCoverageDto))]
[JsonSerializable(typeof(SourceFileDto))]
[JsonSerializable(typeof(CoverageSummaryDto))]
[JsonSerializable(typeof(CoverageFileSummaryDto))]
[JsonSerializable(typeof(CoverageExportDto))]
[JsonSerializable(typeof(CoveringTestsDto))]
[JsonSerializable(typeof(ChangedLineCoverageDto))]
[JsonSerializable(typeof(ChangedLineTotalsDto))]
[JsonSerializable(typeof(ChangedLineFileDto))]
[JsonSerializable(typeof(ChangedLineUnknownDto))]
[JsonSerializable(typeof(ChangedLineBranchesDto))]
[JsonSerializable(typeof(ChangeDiffDto))]
[JsonSerializable(typeof(ChangeDiffFileDto))]
[JsonSerializable(typeof(DiffHunkDto))]
[JsonSerializable(typeof(DiffLineDto))]
[JsonSerializable(typeof(ProjectRunStatusDto))]
[JsonSerializable(typeof(ProjectCoverageDto))]
[JsonSerializable(typeof(TestRunDto))]
[JsonSerializable(typeof(ImpactBackfillDto))]
[JsonSerializable(typeof(RunningTestDto))]
[JsonSerializable(typeof(TestResourceBlockerDto))]
[JsonSerializable(typeof(TestResourceWaitDto))]
[JsonSerializable(typeof(TestProjectResourcesDto))]
[JsonSerializable(typeof(SourceFingerprintDto))]
[JsonSerializable(typeof(ExecutionLogDto))]
[JsonSerializable(typeof(ExecutionLogEntryDto))]
[JsonSerializable(typeof(StoredRunSummaryDto))]
[JsonSerializable(typeof(StoredRunsDto))]
[JsonSerializable(typeof(StoredTestResultDto))]
[JsonSerializable(typeof(StoredRunDto))]
[JsonSerializable(typeof(TestMarkDto))]
[JsonSerializable(typeof(FlakyEvidenceDto))]
[JsonSerializable(typeof(FlakyOutcomeDto))]
[JsonSerializable(typeof(TestAttemptDto))]
[JsonSerializable(typeof(TestAttachmentDto))]
[JsonSerializable(typeof(StoredAttemptDto))]
[JsonSerializable(typeof(TestMarksDto))]
[JsonSerializable(typeof(TestHistoryEntryDto))]
[JsonSerializable(typeof(TestHistoryDto))]
[JsonSerializable(typeof(TestHistoriesDto))]
[JsonSerializable(typeof(MachineOverviewDto))]
[JsonSerializable(typeof(MachineWorktreeDto))]
[JsonSerializable(typeof(FailureClassificationDto))]
[JsonSerializable(typeof(SessionTimelineEntryDto))]
[JsonSerializable(typeof(SessionTimelineDto))]
[JsonSerializable(typeof(QueueDto))]
[JsonSerializable(typeof(List<QueueItemDto>))]
[JsonSerializable(typeof(List<QueueEventDto>))]

// ── Message records ───────────────────────────────────────────────────────
[JsonSerializable(typeof(StateSnapshotNotification))]
[JsonSerializable(typeof(PhaseChangedNotification))]
[JsonSerializable(typeof(TestProgressNotification))]
[JsonSerializable(typeof(BuildErrorNotification))]
[JsonSerializable(typeof(FileCoverageUpdatedNotification))]
[JsonSerializable(typeof(ActivityEvent))]
[JsonSerializable(typeof(SolutionLoadedData))]
[JsonSerializable(typeof(FileChangesDetectedData))]
[JsonSerializable(typeof(BuildCompletedData))]
[JsonSerializable(typeof(TestRunCompletedData))]
[JsonSerializable(typeof(TestFailureData))]
[JsonSerializable(typeof(McpToolCallData))]
[JsonSerializable(typeof(StartCommand))]
[JsonSerializable(typeof(ForceRunCommand))]
[JsonSerializable(typeof(StopCommand))]
[JsonSerializable(typeof(SetFilterCommand))]
[JsonSerializable(typeof(ClearResultsCommand))]
[JsonSerializable(typeof(GetFileCoverageCommand))]
[JsonSerializable(typeof(GetSourceCommand))]
[JsonSerializable(typeof(ExportCoverageCommand))]
[JsonSerializable(typeof(GetCoveringTestsCommand))]
[JsonSerializable(typeof(GetChangedLineCoverageCommand))]
[JsonSerializable(typeof(GetChangeDiffCommand))]
[JsonSerializable(typeof(GetStoredRunCommand))]
[JsonSerializable(typeof(GetStoredRunPairCommand))]
[JsonSerializable(typeof(StoredRunPairDto))]
[JsonSerializable(typeof(GetSessionTimelineCommand))]
[JsonSerializable(typeof(GetTestHistoryCommand))]
[JsonSerializable(typeof(McpCallLogResponse))]
[JsonSerializable(typeof(ActivityLogResponse))]
[JsonSerializable(typeof(GetRunLogCommand))]
[JsonSerializable(typeof(RunTestsCommand))]
[JsonSerializable(typeof(RunLogResponse))]
[JsonSerializable(typeof(DaemonInfoResponse))]
[JsonSerializable(typeof(UserSettings))]
[JsonSerializable(typeof(UserSettingsResponse))]
[JsonSerializable(typeof(DashboardSettings))]
[JsonSerializable(typeof(DetailPanePosition))]
[JsonSerializable(typeof(TestSettings))]
[JsonSerializable(typeof(StopTestCommand))]
[JsonSerializable(typeof(StopTestResponse))]
[JsonSerializable(typeof(QueueItemCommand))]
[JsonSerializable(typeof(QueueActionResponse))]

// ── Named param records (used by RemoteEngineClient) ─────────────────────
[JsonSerializable(typeof(StartCommandParams))]
[JsonSerializable(typeof(SetFilterCommandParams))]

// ── Concrete collection registrations for IReadOnlyList<T>/IReadOnlyDictionary<K,V> ──
// STJ source generators cannot resolve interface-typed collection properties automatically.
[JsonSerializable(typeof(List<TestSuiteDto>))]
[JsonSerializable(typeof(List<TestRunProjectOutcomeDto>))]
[JsonSerializable(typeof(List<ProjectCoverageDto>))]
[JsonSerializable(typeof(List<TestResultDto>))]
[JsonSerializable(typeof(List<TestAttachmentDto>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<CoverageLineDto>))]
[JsonSerializable(typeof(List<CoveringTestDto>))]
[JsonSerializable(typeof(List<LineRangeDto>))]
[JsonSerializable(typeof(List<BranchLineDto>))]
[JsonSerializable(typeof(List<ChangedLineFileDto>))]
[JsonSerializable(typeof(List<ChangedLineUnknownDto>))]
[JsonSerializable(typeof(List<ChangedLineBranchesDto>))]
[JsonSerializable(typeof(List<ChangeDiffFileDto>))]
[JsonSerializable(typeof(List<DiffHunkDto>))]
[JsonSerializable(typeof(List<DiffLineDto>))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(Dictionary<string, IReadOnlyList<TestSelectionReasonDto>>))]
[JsonSerializable(typeof(Dictionary<string, ProjectRunStatusDto>))]
[JsonSerializable(typeof(Dictionary<string, TestResourceWaitDto>))]
[JsonSerializable(typeof(List<TestFailureData>))]
[JsonSerializable(typeof(List<ExecutionLogEntryDto>))]
[JsonSerializable(typeof(List<StoredRunSummaryDto>))]
[JsonSerializable(typeof(List<StoredTestResultDto>))]
[JsonSerializable(typeof(List<TestMarkDto>))]
[JsonSerializable(typeof(List<TestHistoryEntryDto>))]
[JsonSerializable(typeof(List<TestHistoryDto>))]
[JsonSerializable(typeof(List<MachineWorktreeDto>))]
[JsonSerializable(typeof(List<TestOutcomeReferenceDto>))]
[JsonSerializable(typeof(List<FailureClassificationDto>))]
[JsonSerializable(typeof(List<SessionTimelineEntryDto>))]

internal sealed partial class PistonJsonContext : JsonSerializerContext
{
}
