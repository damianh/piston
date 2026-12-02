# Piston

Piston keeps .NET test results current while you work. It watches a solution, runs affected tests, and shows results in a dashboard or to an AI coding agent over MCP.

## Requirements

- .NET 11 SDK and ASP.NET Core 11 runtime
- A `.sln`, `.slnx`, or `.slnf` solution, plus its required SDKs and test adapters
- Supported test frameworks include xUnit v2/v3, NUnit, MSTest and TUnit

## Install

When the first package release is available on NuGet.org:

```sh
dotnet tool install --global DamianH.Piston
```

Piston is a framework-dependent .NET tool. Pin a specific release with `--version <version>`.
Releases use calendar versions such as `2026.1101.2`; use `--prerelease` to
include automatically published `-dev` builds. Packages are validated locally
before publication; NuGet indexing can delay their availability after a release succeeds.

## Get started

From the directory containing your solution, run:

```sh
piston
```

Piston starts or attaches to the test daemon and opens the dashboard at <http://localhost:5199>. To choose a solution explicitly, run `piston path/to/solution.slnx`.

On Windows, ordinary drive/UNC paths and their extended (`\\?\`) forms identify the same worktree.
Piston normalizes paths before MSBuild evaluation and execution so relative project references work.
Paths beyond the legacy 260-character limit remain supported by modern .NET/MSBuild; namespace-dependent
names such as literal trailing dots or spaces retain their extended form.
Windows cannot start a process in a working directory longer than 258 characters. For long build paths,
Piston starts in a shorter ancestor with the same SDK selection; if that would skip a `global.json`,
it reports the limitation and requires a shorter checkout path.

To connect an MCP client, install Piston first, then run the matching setup command:

```sh
piston init copilot --scope repo --write
# or
piston init claude --write
```

The setup installs the MCP entry and Piston's agent instructions. The client starts a separate stdio server for each worktree. See the [agent setup guide](docs/agent-usage.md) for other clients and configuration.

Piston has no repository trust gate of its own: a session that starts `piston mcp` builds and tests the solution. Copilot CLI applies folder trust to project-scoped MCP configuration; user-scoped Piston configuration is global and can run in any repository. See the [security policy](SECURITY.md#running-repository-code).

## Coverage

Coverage is on by default for the daemon and MCP engine. On modern .NET targets with Portable PDBs, Piston
stages compiled test outputs into a sibling shadow directory after `dotnet build` and instruments solution
assemblies to record both aggregate line/branch coverage and per-test (`"impactBackfill": "test"` by default,
or `"class"` / `"off"`) impact attribution in a single parallel test run — with no collector NuGet package
required in user test projects and no separate idle reruns. Projects that cannot be shadow-instrumented
(for example `.NET Framework` strong-named assemblies or non-Portable Windows PDBs) automatically fall back
to run-level collector coverage (`Microsoft.Testing.Extensions.CodeCoverage` or `coverlet.collector`).
To opt out of coverage, set `"coverageEnabled": false` in `.piston.json`, or start an engine with:

```sh
piston daemon path/to/solution.slnx --no-coverage
```

See the [user guide](docs/user-guide.md#coverage-and-impact-selection).

## Upgrade safely

On Windows, `dotnet tool update` works while Piston runs: running MCP sessions and daemons keep their version, and new commands use the update. The first update from an older release still needs those processes stopped.

On Linux and macOS, stop Piston sessions and daemons before updating, because a live update can remove files still needed by the running process. Close MCP clients, stop each daemon with `piston stop`, then update and restart:

```sh
dotnet tool update --global DamianH.Piston
```

If you installed an earlier local build as `Piston`, uninstall that package
after stopping its processes, then install `DamianH.Piston` instead.
See the [platform-specific upgrade details](docs/user-guide.md#upgrading).

## More information

- [User guide](docs/user-guide.md): commands, dashboard, MCP tools, coverage and configuration
- [Agent setup](docs/agent-usage.md): Copilot, Claude Code and other MCP clients
- [Security policy](SECURITY.md)
- [Architecture](ARCHITECTURE.md)
