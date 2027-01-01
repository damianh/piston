// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Globalization;
using Piston.Protocol.Dtos;

namespace Piston.Web.Models;

public static class QueueView
{
    public static bool IsTerminal(QueueItemDto item) =>
        item.State is "Done" or "Failed" or "Cancelled" or "Superseded";

    public static bool IsBackgroundMapping(QueueItemDto item) =>
        item is { Kind: "MapCoverage", Lane: "Background" };

    public static string Kind(string kind) => kind switch
    {
        "LoadGraph" => "Load solution",
        "TestProject" => "Test",
        "MapCoverage" => "Map coverage",
        _ => kind,
    };

    public static string State(string state) => state switch
    {
        "WaitingForDependency" => "Waiting for a dependency",
        "WaitingForResource" => "Waiting for a resource",
        "Held" => "Held while paused",
        _ => state,
    };

    public static string State(QueueItemDto item) => item switch
    {
        { IsCancelling: true } => "Cancelling",
        { State: "Ready", Position: > 0 } => $"Ready, queue position {item.Position.ToString(CultureInfo.InvariantCulture)}",
        _ => State(item.State),
    };

    public static string Symbol(QueueItemDto item) =>
        item is { State: "Ready", Position: > 0 }
            ? item.Position.ToString(CultureInfo.InvariantCulture)
            : Symbol(item.State);

    public static string Symbol(string state) => state switch
    {
        "Running" => "◌",
        "Ready" => "○",
        "WaitingForDependency" => "◌",
        "WaitingForResource" => "◆",
        "Held" => "Ⅱ",
        "Done" => "✓",
        "Failed" => "✗",
        "Cancelled" => "⊘",
        "Superseded" => "⊕",
        _ => "?",
    };

    public static string Worker(int? worker) => worker switch
    {
        > 0 => $"W{worker}",
        < 0 => worker == -1 ? "Express" : $"Express {-worker}",
        0 => "Control",
        _ => "Waiting",
    };

    public static string Name(QueueItemDto item) =>
        item.Project is { Length: > 0 } project ? Path.GetFileNameWithoutExtension(project.Replace('\\', '/'))
        : item is { Kind: "Plan", Origin: { Trigger: "Backfill" } } ? "Impact backfill"
        : item is { Kind: "Plan", Origin: { Trigger: "Retry failed tests" } } ? "Retry failed tests"
        : item is { Kind: "Plan", Origin: { Trigger: "Targeted", RunId: null } } ? "Selected tests"
        : item is { Kind: "Plan", Origin: { Trigger: "Affected", RunId: null } } ? "Affected tests"
        : item is { Kind: "Plan", Origin: { Trigger: "Verify", RunId: null } } ? "Verify"
        : item is { Kind: "Plan", Origin: { Trigger: "Run tests", RunId: null } } ? "Run tests"
        : item is { Kind: "Plan", Origin: { Trigger: "File change", RunId: null } } ? "File changes"
        : Kind(item.Kind);

    public static string Why(QueueItemDto item) =>
        item.IsCancelling ? State(item) : item.WaitingFor?.Text ?? item.Reason ?? item.Origin.Trigger ?? State(item.State);

    public static string InputStamp(QueueInputStampDto? stamp) => stamp is null
        ? "Not captured"
        : $"Generation {stamp.Generation} · {stamp.Fingerprint.Value[..Math.Min(12, stamp.Fingerprint.Value.Length)]}";

    public static string Duration(DateTimeOffset from, DateTimeOffset to) =>
        TestNode.FormatDuration(Math.Max(0, (to - from).TotalMilliseconds));
}
