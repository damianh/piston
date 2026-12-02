// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine.Models;

namespace Piston.Engine.Verification;

/// <summary>One project's complete results contributing to a composed verification.</summary>
public sealed record ComposedProjectEvidence(
    string ProjectPath,
    TestRunRecord Run,
    TestRunProjectOutcome Project,
    IReadOnlyList<TestSuite> Suites);
