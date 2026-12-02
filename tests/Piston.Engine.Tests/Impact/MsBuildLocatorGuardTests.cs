// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.Diagnostics;
using Piston.Engine.Impact;
using Xunit;

namespace Piston.Engine.Tests.Impact;

public sealed class MsBuildLocatorGuardTests
{
    [Fact]
    public void RestoreOriginalEnvironment_RemovesLocatorExportsFromChildDotnet()
    {
        MsBuildLocatorGuard.EnsureRegistered();
        var original = (MsBuildLocatorGuard.OriginalEnvironment).ShouldBeAssignableTo<IReadOnlyDictionary<string, string?>>();
        // Registration exports the location of the SDK this process loaded.
        (Environment.GetEnvironmentVariable("MSBuildSDKsPath")).ShouldNotBeNull();

        var psi = new ProcessStartInfo("dotnet");
        MsBuildLocatorGuard.RestoreOriginalEnvironment(psi);

        foreach (var name in MsBuildLocatorGuard.LocatorEnvironmentVariables)
        {
            _ = psi.Environment.TryGetValue(name, out var value);
            (value).ShouldBe(original[name]);
        }
    }
}
