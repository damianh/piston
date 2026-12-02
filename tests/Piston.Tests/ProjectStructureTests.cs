// Copyright (c) Damian Hickey. All rights reserved.
// See LICENSE in the project root for license information.

using Piston.Engine;
using Piston.Engine.Models;
using Piston.Hosting;
using Piston.Mcp;
using Piston.Mcp.Tools;
using Piston.Protocol.JsonRpc;
using Xunit;

namespace Piston.Tests;

public sealed class ProjectStructureTests
{
    [Fact]
    public void HostAndMcp_ArePartOfTheToolAssembly()
    {
        var assembly = typeof(DaemonLauncher).Assembly;

        (assembly.GetName().Name).ShouldBe("Piston");
        (typeof(DaemonHost).Assembly).ShouldBeSameAs(assembly);
        (typeof(McpServiceRegistration).Assembly).ShouldBeSameAs(assembly);
        (typeof(TestTools).Assembly).ShouldBeSameAs(assembly);
        (assembly.GetReferencedAssemblies()).Any(a => a.Name is "Piston.Hosting" or "Piston.Mcp" or "Piston.Desktop").ShouldBeFalse();
    }

    [Fact]
    public void Engine_OwnsItsActivityContracts_WithoutWireDependencies()
    {
        var assembly = typeof(PistonEngine).Assembly;

        (typeof(EngineActivityEvent).Assembly).ShouldBeSameAs(assembly);
        (assembly.GetReferencedAssemblies()).Any(a => a.Name is "Piston" or "Piston.Protocol" or "Piston.Hosting" or "Piston.Mcp").ShouldBeFalse();
        (typeof(JsonRpcSerializer).Assembly.GetReferencedAssemblies()).Any(a => a.Name is "Piston" or "Piston.Engine").ShouldBeFalse();
    }
}
