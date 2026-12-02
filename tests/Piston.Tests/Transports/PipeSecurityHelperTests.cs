// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Piston.Protocol.Transports;
using Xunit;

namespace Piston.Tests.Transports;

public sealed class PipeSecurityHelperTests
{
    [Fact]
    public void CreateCurrentUserOnly_OnNonWindows_ReturnsNull()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Skip on Windows — tested by Windows-specific tests below
        }

        var result = PipeSecurityHelper.CreateCurrentUserOnly();

        (result).ShouldBeNull();
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void CreateCurrentUserOnly_OnWindows_ReturnsNonNull()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Skip on non-Windows
        }

        var result = PipeSecurityHelper.CreateCurrentUserOnly();

        (result).ShouldNotBeNull();
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void CreateCurrentUserOnly_OnWindows_ContainsCurrentUserAllowRule()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Skip on non-Windows
        }

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var security = PipeSecurityHelper.CreateCurrentUserOnly();

        (security).ShouldNotBeNull();

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier));
        var userAllowRule = rules
            .Cast<PipeAccessRule>()
            .FirstOrDefault(r =>
                r.IdentityReference.Equals(currentUser) &&
                r.AccessControlType == AccessControlType.Allow &&
                r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));

        (userAllowRule).ShouldNotBeNull();
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void CreateCurrentUserOnly_OnWindows_OnlyCurrentUserHasAccess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Skip on non-Windows
        }

        var currentUser = WindowsIdentity.GetCurrent().User!;
        var security = PipeSecurityHelper.CreateCurrentUserOnly();

        (security).ShouldNotBeNull();

        // Only the current user rule should be present — no other allow rules
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, targetType: typeof(SecurityIdentifier));
        var allowRules = rules.Cast<PipeAccessRule>().Where(r => r.AccessControlType == AccessControlType.Allow).ToList();

        _ = (allowRules).ShouldHaveSingleItem();
        (allowRules[0].IdentityReference).ShouldBe(currentUser);
    }
}
