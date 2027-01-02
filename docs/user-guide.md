# Piston

An MCP-based continuous test runner for .NET. Coding agents use it through MCP: a per-session stdio server (`piston mcp`) or the daemon's HTTP endpoint. People use the same engine through a web dashboard.

Piston watches a .NET solution and selects affected tests by project and, with coverage, by changed lines. It builds them, runs the test projects with bounded concurrency and keeps per-test history outside the checkout. Every result is tied to the source it ran against, so an agent can tell a current, full-scope pass from a stale or partial one (`verify`). It uses standard `dotnet build` and `dotnet test` in the watched checkout.

**Structure:** the `Piston` .NET tool owns CLI commands, daemon hosting and the MCP
tools. `Piston.Engine` is the MSBuild-loading and test-execution boundary,
`Piston.Protocol` provides shared wire contracts and transports, and `Piston.Web`
is the dashboard. See [ARCHITECTURE.md](../ARCHITECTURE.md) for details.

## Requirements

- .NET 11 SDK and ASP.NET Core 11 runtime
- A `.sln`, `.slnx`, or `.slnf` solution with compatible test projects (for example xUnit v2/v3, NUnit, MSTest or TUnit; [`samples/`](../samples/README.md) has one of each on Microsoft.Testing.Platform)
- The SDK and test adapters/extensions required by the target solution; MTP projects need the appropriate `global.json` test-runner configuration

## Delivery

<!-- mcp-name: io.github.damianh/piston -->

Piston ships as a framework-dependent .NET tool that provides the stdio MCP server, the daemon (HTTP MCP and the
dashboard) and the CLI.

Once a release is available on [NuGet.org](https://www.nuget.org/packages/DamianH.Piston), install it globally:

```sh
dotnet tool install --global DamianH.Piston
piston --help
```

Use `--version <version>` to pin a published version, or `--prerelease` for preview
releases. Published versions use `YYYY.MDD.R`, with UTC year, numeric month and
two-digit day, and the release workflow's run number; `-dev` identifies a
development package. For example, `2026.101.57-dev` is a January 1 development
version and `2026.1101.62` is a November 1 stable version. These are calendar versions,
not compatibility guarantees. Publication is not implied by the examples:
until the first release is published, build and install locally:

```sh
dotnet pack src/Piston/Piston.csproj -c Release -o packages
dotnet tool install DamianH.Piston --version 0.0.0-local --tool-path ./tools --source ./packages --no-cache
./tools/piston --help
./tools/piston daemon /path/to/solution.slnx
```

Use an actual solution path in the last command. On Windows, the command is
`.\tools\piston.cmd` (see [runtime copies](#runtime-copies)). Package ID is `DamianH.Piston`, command name is `piston`, and `0.0.0-local`
is the local development package version; use the built/released version when
it differs. The package is framework-dependent and requires the .NET 11 SDK
and ASP.NET Core 11 runtime, plus the target solution's own SDK requirements.
It bundles the web dashboard and remains a normal .NET tool; MCP discovery does
not replace its CLI or daemon.

### Run without permanent installation

`dnx` (included in the .NET 11 SDK) can acquire and run a specific published version:

```sh
dnx DamianH.Piston@<version> -- --help
dnx DamianH.Piston@<version> -- mcp /path/to/solution.slnx
```

Replace `<version>` with an actual release version. For local packages, add
`--source ./packages` before `--`. Arguments after `--` go to Piston. **Include
`mcp` for an MCP client**: bare `dnx DamianH.Piston` uses Piston's normal default command,
which starts/attaches to a daemon and opens a browser, not a stdio server.
The client's working directory must be the intended worktree. Pin versions in
MCP configuration so an agent restart does not unexpectedly acquire a new version.

Packages contain `.mcp/server.json`, validated against the pinned
[MCP server schema](https://static.modelcontextprotocol.io/schemas/2025-12-11/server.schema.json),
with the packed version, NuGet source, `dnx` runtime and explicit `mcp` argument.
They declare both `DotnetTool` and `McpServer` package types for NuGet MCP
discovery. This does **not** publish or claim a listing in the official MCP
Registry. The framework-dependent runtime requirements above still apply.

### Upgrading

On **Windows**, `dotnet tool update` works while Piston is running: MCP sessions
and daemons keep running the version they started with, and new commands use the
updated version. Reconnect MCP clients and restart daemons when you want them on
the new version.

On **Linux and macOS**, new releases also run from per-build copies, so existing
MCP sessions and daemons keep using their original files during an update. When
moving from a release that runs directly from the tool store, stop its Piston
processes before the first update to a runtime-copy release; later updates can
run while Piston is active. Use `piston status --all` to check for remaining
owners before that one-time migration. Do not use `--force` unless you intend
to terminate the identified process.

```sh
dotnet tool update --global DamianH.Piston
piston --version
```

Use `--version <version>` to pin the update. For an isolated installation,
replace `--global` with `--tool-path ./tools`; for a local feed, also add
`--source ./packages`. Reconnect MCP clients and restart any daemon with its
previous options (including `--no-coverage`, if used) after updating.

**Updating from a release without runtime copies:** earlier releases ran directly
from the tool store, so the first update to a release with runtime copies still
requires stopping their processes. Later updates do not.

If an earlier local build was installed under the `Piston` package ID, stop its
processes and uninstall it before installing the renamed package:

```sh
dotnet tool uninstall --global Piston
dotnet tool install --global DamianH.Piston
```

For an isolated installation, use the same `--tool-path` for both commands and
add `--source ./packages` when installing from a local feed. An update does not
rename the package, and both IDs provide the same `piston` command.

| Platform | Live update behavior and required procedure |
|---|---|
| Linux | Runtime-copy releases keep live MCP sessions and daemons working through updates. Stop processes for the one-time migration from a release that runs directly from the tool store. |
| macOS | Runtime-copy releases keep live MCP sessions and daemons working through updates. Stop processes for the one-time migration from a release that runs directly from the tool store. |
| Windows | Updating succeeds while MCP sessions and daemons run; they keep serving the dashboard and running tests on their original version. |

Update success does not mean an already-running process upgraded.

`dotnet run build.cs -- smoke-distribution` probes live stdio MCP and daemon
updates with two versions in disposable tool stores. On all platforms it
requires the update to succeed and the running MCP session and daemon to keep
working, as well as the replacement CLI/MCP/daemon. It does not update a user's
global installation. With `dnx`, disconnect the client, change its pinned package
version and reconnect; an already-running process never switches versions.

#### Runtime copies

On Windows the package installs a `piston.cmd` launcher instead of `piston.exe`.
On Linux and macOS, the portable package replaces its initial tool-store process
with one running from a per-build runtime copy. This releases the tool-store
files so an update can replace them without affecting the active process.

Runtime copies live under the platform's local application-data directory and
are named with the package version and payload hash. Copies unused for 7 days
are removed when another build starts, but an active process holds a lease so
cleanup preserves its files.

#### Windows launcher

Because the command is a batch file:

- `dotnet` must be on `PATH`.
- Quote arguments containing `&`, `|`, `<`, `>` or `^`.
- Pressing Ctrl+C in an interactive console may ask `Terminate batch job (Y/N)?`.
- Clients that launch MCP servers without a shell and cannot run `.cmd` files
  directly should use `cmd /c piston mcp` as the command.

## Usage

Examples below assume `piston` is on `PATH`; with the isolated install above,
substitute `./tools/piston` (or `.\tools\piston.cmd` on Windows).

```sh
# Start (or attach to) the daemon and open the web dashboard
piston [<solution>] [--pipe-name <name>] [--web-port <port>]

# Run the daemon in the foreground
piston daemon [<solution>] [options]

# Serve MCP over stdio for one agent session (cwd = the session's worktree)
piston mcp [<solution>] [--debounce <ms>] [--filter <pattern>] [--coverage|--no-coverage] [--parallelism <n>]

# Run one full verification without MCP
piston verify [<solution>] [--timeout <seconds>]

# Manage a running daemon / inspect worktree owners
piston stop [<solution>] [--force]
piston status [<solution>] [--all]

# Export the running daemon's coverage report (stdout unless -o is given)
piston coverage-export [<solution>] [--format lcov|cobertura] [-o <file>]

# Print (or, with --write, install) the MCP entry, skill and canvas for an agent harness
piston init copilot|claude [--write] [--scope user|repo] [--force]
```

`piston status --all` lists every live worktree owner (PID, `mcp` or `daemon`, solution, worktree and dashboard URL where available). Ownership enumeration automatically removes stale diagnostic records while holding their ownership locks; persistent lock files remain. This removes metadata, not processes: a released ownership lock alone does not prove that an older owner's descendants exited. Cleanup failures are reported rather than silently treated as success. The dashboard's **Machine** tab shows the same ownership overview and links to local dashboards. If a worktree's owner cannot be reached over the daemon pipe (for example a `piston mcp` process, or a daemon whose worktree was deleted), `piston stop` prints the owner's PID, solution and worktree and exits 1; `piston stop --force` sends SIGTERM and kills the process if it has not exited.

`piston status` prints the daemon's PID, solution, phase, web and MCP URLs, and its latest and active run. `piston stop` asks the daemon to shut down, then waits for its process to exit. It exits 0 only once the process has exited, so the ports are free; with no daemon running it prints `No daemon running` and also exits 0. Startup failures exit with code 1 and an `error:` message: a worktree that already has a daemon, or an occupied `--mcp-port`/`--web-port`. Endpoints bind after worktree ownership is taken and before the startup run, so a port conflict starts no build or test run.

`piston coverage-export` asks the running daemon for its coverage report and writes it as LCOV (default) or Cobertura XML, for editors, CI or ReportGenerator. Files changed since they were measured are left out. Large exports are transferred in bounded chunks from one snapshot, so they can exceed the pipe's per-message size limit without mixing measurements from different runs. It exits 1 when no daemon is running or coverage is disabled.

`piston verify` starts a one-shot engine in an owned worker and prints the same verdict as the MCP `verify` tool. It exits 0 only for a full pass and exits 1 for any other verdict or startup error. The timeout defaults to 600 seconds (maximum 3600); on timeout or cancellation the worker and its owned processes are terminated, including when MSBuild evaluation is stuck. Cleanup can take a short additional time. A running Piston owner of the same worktree prevents startup.

`piston init` sets up a coding agent harness without hand-editing files. It prints the MCP server entry and the files it would install. Only with `--write` does it merge the `piston` entry into the MCP config (keeping other servers) and install the `piston` skill and, for Copilot, the canvas extension. `--scope user` (default) targets `~/.copilot` or `~/.claude`; `--scope repo` targets the current directory. Copilot CLI only loads project-scoped MCP servers after folder trust; user-scoped Piston starts globally and does not get that project-level gate. Content that differs from the bundled assets is reported and left alone unless `--force` is given. See [Connect the agent](agent-usage.md#3-connect-the-agent).

`<solution>` is a path to a `.sln`, `.slnx`, or `.slnf` file. An explicit argument wins; otherwise Piston uses the `solution` field in the current directory's `.piston.json`, resolved relative to that file. Without a configured path, exactly one solution must exist in the current directory; multiple candidates require an explicit or configured path. A missing or invalid configured solution is an error, not a discovery fallback.

**`piston daemon` options:**

| Option | Description |
|---|---|
| `--debounce <ms>` | File-change debounce interval in milliseconds. |
| `--filter <pattern>` | Test filter passed to the selected test runner on startup; syntax depends on the runner. |
| `--coverage` | Enable coverage, overriding config. Coverage is on by default. |
| `--no-coverage` | Disable coverage, overriding config. Cannot be combined with `--coverage`. |
| `--parallelism <n>` | Normal concurrent build and test workers. `0` = auto; interactive work can also use express slots. |
| `--stdio` | Use stdin/stdout for engine JSON-RPC transport, not MCP. |
| `--no-stdio` | Force named-pipe transport, overriding `.piston.json`'s `stdio` setting. |
| `--pipe-name <name>` | Override the named pipe name (default: derived from solution path). |
| `--mcp-port <port>` | Port for the always-on HTTP MCP server (default: 5200). |
| `--web-port <port>` | Port for the web UI and WebSocket server (default: 5199). |

`piston mcp` accepts the same coverage overrides. The root `piston` command has no coverage flags:
when it starts a daemon, that daemon uses the selected config; when it attaches, it leaves the
running engine's startup settings unchanged. Restart the engine to change coverage settings.

**Examples:**

```sh
# Auto-discover solution, start daemon, open dashboard in browser
piston

# Explicit solution path
piston ./src/MyApp.slnx

# Foreground daemon with coverage, MCP on a non-default port
piston daemon --coverage --mcp-port 5300
```

## Web dashboard

### Copilot canvas

The packed tool carries the native canvas extension, whose source lives at
`src/Piston/Integration/Assets/canvas/`:
`piston init copilot --write` installs it into `~/.copilot/extensions/` for every
project (or, with `--scope repo`, into the current repository's
`.github/extensions/`). In a Copilot app/runtime with extension
canvas support, ask the agent to open the **Piston** canvas (canvas ID
`piston-dashboard`, for example instance ID `piston-panel`). The extension uses
the canvas-capable `piston` executable on PATH and the active session's working
directory, not the extension source directory.

The canvas stays scoped to the current worktree, with **Tests**, **Coverage**,
**Queue**, **Runs**, and **Timeline** tabs. It does not show **Machine** or cross-dashboard
links; open the standalone browser dashboard for the machine-wide overview.

The canvas attaches to an existing owner of that worktree. Daemon and stdio MCP
sessions serve the dashboard. MCP sessions use an OS-assigned `127.0.0.1` web
port; stdio remains the MCP transport.

`piston dashboard --json` only inspects the current worktree's live owner and
reports `connected`, `disconnected`, `disabled`, or `error`, including the
dashboard URL when available. It never starts a process, launches a browser,
or runs tests. The extension also checks the endpoint's worktree, PID and
ownership generation before attaching, rather than assuming port 5199.

Opening/reloading/resuming the canvas never starts an engine or requests a run.
When no owner is running, choose a solution in the disconnected panel and select
**Start Piston** to start a daemon. Canvas-started daemons use OS-assigned loopback
ports for both the dashboard and HTTP MCP, so different worktrees do not compete
for the CLI's default ports. `piston status` reports the assigned URLs.
The solution field suggests tracked and
untracked, non-ignored `.sln`, `.slnx`, and `.slnf` files in the current Git
worktree; type to filter or enter a path manually. Retry the connection to refresh
the list. This immediately builds and runs tests, then
watches for changes. The daemon owns the worktree, so separate stdio Piston MCP
sessions cannot use it while it runs; an agent can connect to its HTTP MCP endpoint
instead. The panel retries when the engine is absent and follows a replacement
owner of the same worktree. Closing the panel does not stop the owner. The existing
dashboard follows the Copilot theme in the canvas; standalone browsers retain their
saved/system theme preference.
Agent-facing actions are `refresh` (inspect only), `run`, and `run_failed`;
the latter reports an error when there are no failed tests.

Older runtimes without extension canvas support can still open the discovered
URL in a browser.

### Dashboard controls

The daemon serves a Blazor WebAssembly dashboard (default `http://localhost:5199`) connected over WebSocket. It shows test results, build errors, coverage, run history and a session timeline that includes agents' MCP tool calls. The Roslyn diagnostic view has been removed. The dashboard and the HTTP MCP endpoint accept only local host names and refuse cross-origin WebSocket and POST requests from web pages; see [SECURITY.md](../SECURITY.md).

The status bar at the bottom of every tab keeps a single quiet row split into three zones: phase and progress on the left, a single prioritized signal in the center, and test outcome counts on the right. During a run it shows the phase and progress; if a test is possibly hanging, clicking the warning jumps straight to that test in the **Tests** tab, and clicking a resource-wait alert opens the **Queue** tab (which also displays a live count badge in the header tab bar whenever work is running or waiting). When idle, the center slot shows the latest run's concise outcome — fixed or newly failing tests (click to open the first in the **Tests** tab) and elapsed time, with full trigger → build → scope provenance on hover and click-through to the **Runs** tab. On the **Tests** tab, previous/next failure chevrons attach directly to the failed count (matching `[` and `]`). Clicking any node in the tree shows its details; double-click or the chevron expands or collapses it. A test's details show its captured output (what the test wrote, e.g. via xUnit's `TestContext.Current.TestOutputHelper`) and link to its project. A failed test's stack trace lists its frames; frames in files under the solution directory are clickable and show a syntax-highlighted excerpt of the source around that line (the first such frame is shown by default), with a whole-file toggle and an **Open in editor** link (`vscode://`). The daemon serves only files inside the solution directory. A project, framework, namespace, class, status or pinned node shows its result counts, failures, slowest tests and (for status and pinned groups) the projects they come from. Every details pane has a **Run** button that queues a build of the affected projects and runs just those tests, even while another run is in progress. The build is skipped (status `Skipped`) when the last successful build covered those projects, its run finished `Current`, and since then the source fingerprint is unchanged, the watcher has seen no change and the test outputs still exist. A run selects tests by name, so a framework node or a multi-targeted test runs on every framework its project targets, and a theory runs all of its cases. Projects are named by file name, so test projects sharing one (e.g. `One/Tests.csproj` and `Two/Tests.csproj`) show as a single node and run together. A project's details also show the run log of its latest run across all target frameworks: the runner Piston chose (VSTest, MTP server or MTP `dotnet test`), commands, fallbacks, console output and exit code. Each log keeps the first 1,500 and last 500 lines of a run.
A test's standard output and standard error are shown separately. Test-produced files are copied to `.piston/artifacts/<runId>/` when within retention limits and appear as links, with image previews where supported; unretained files show the reason.

The MTP `dotnet test` fallback's artifact summary does not identify the producing framework. If a test name matches multiple results, Piston reports the ambiguous attachment in the project's execution log rather than assigning it to the wrong test.

Project, framework, namespace, class and pinned rows show how many tests they contain, with how many passed (✓) and failed (✗), and every group row shows its tests' summed duration. Ctrl+click (Cmd+click on macOS) adds or removes a row from the selection, and Shift+click selects a range. Press <kbd>R</kbd> to build and run the selected tests and groups. Right-click a row, or press <kbd>Shift</kbd>+<kbd>F10</kbd> or the Menu key, for an actions menu: run the selection, run only its failed tests, copy the names or fully qualified names (offered when they differ from the row names), and expand or collapse everything below.

The toolbar's pause button (⏸) pauses automatic processing: saved files no longer start runs, queued automatic work is held, and the idle coverage backfill stops; active test pipelines are not cancelled. While paused, the status bar shows **⏸ Paused** and how many files changed, and an automatic run waiting only on held work shows **Build held** or **Tests held** instead of a busy phase; manual runs (including selections), **Reset** and MCP runs still work, and a completed full run covers the files changed before it started. Resume (▶) releases held work and runs once, by impact, for every changed file queued while paused, waiting for active pipelines to drain first. Pausing applies to the running daemon and is not remembered after it restarts. Click the **Name** or **Duration** column header to sort the tree; click again to reverse direction. Duration starts slowest first and orders groups by summed test time. Pinned tests stay at the top, and status groups keep failures first. When a failure message has an expected and an actual value (xUnit, NUnit, MSTest or Shouldly), the test's details show them side by side with the difference highlighted. With [run history](#run-history-and-failure-classification), a test's details show its recorded results as squares (oldest first) with a duration sparkline and, when it is failing, whether the failure is new, pre-existing or flaky and why; tree rows mark new failures and flaky tests, and the toolbar's **new** and **flaky** toggles show only those tests. The browser tab's title and favicon show the run state (busy, passed or failed), so a background tab still tells you how the last run went, and screen readers announce when a run starts and finishes.

Selected and failed-test requests can be queued while another run or a reset is active. The Queue tab
shows them waiting for that pipeline or reset; use **Run next** to move one ahead or **Cancel** to remove it.

The **Coverage** tab (when the daemon runs with coverage enabled) shows line and branch totals, the measured files grouped by module, folder or as a flat list (filterable; click the *Name* or *Coverage* column header to sort, again to reverse) and the selected file's source with each line's hit count: covered lines green, partly covered branches yellow, uncovered lines red. A file is marked *stale* when it changed since it was measured and *partial* when only a selective run measured it. The tab also identifies projects whose coverage is missing or incomplete; totals then reflect only the available measurements. The line marks are aggregate coverage of the tests that ran. Below the source, a panel lists the tests the impact map records as executing the selected file, each with a badge for how precisely that was measured (`test`, `class` or `run`, see [Coverage and impact selection](#coverage-and-impact-selection)) and an *outdated* marker when the file or the measurement changed since; click a line number to narrow the list to that line, and click a test to open it in the **Tests** tab. After a selective run by changed lines, a test's details say why it ran, and the status bar's last-run tooltip shows the run's scope (click to open the **Runs** tab). To export the report as LCOV or Cobertura, use `piston coverage-export` or the `export_coverage` MCP tool.

The **Queue** tab shows the scheduler's running and waiting work, worker use and the latest 30 finished items. Ready items are numbered in dispatch order. Use the arrow keys, <kbd>J</kbd>/<kbd>K</kbd>, <kbd>Home</kbd> and <kbd>End</kbd> to move between rows; <kbd>Enter</kbd> or <kbd>Space</kbd> selects a row, and <kbd>Esc</kbd> closes its details. The details show its origin, waiting reason and timeline; **Run next** promotes waiting work and runs it even while automatic processing is paused. **Cancel** applies to the selected item. Once accepted, the queue shows **Cancelling** until the item stops and releases its resources. A separate queued request can still start after those resources are released.

The Coverage tab's **Changes** mode shows the git changes as a unified diff with each added line of a `.cs`, `.fs` or `.vb` file marked by its [changed-line verdict](agent-usage.md#changed-line-coverage-verdicts): ✓ covered by passing tests (green), ✗ run only by failing tests (coral), ○ uncovered (red), · not executable (gray) and ? unknown, with the reason (yellow). Context and removed lines are not marked. Choose the base: *Uncommitted changes* (the default), *Branch changes* (since the merge base with a ref, default the default branch) or a *Commit range*. The file list gives each file's counts; *Only unproven* hides the hunks with no unproven line, and <kbd>N</kbd>/<kbd>P</kbd> (or ‹ ›) step through the uncovered, failing-only and unknown lines. Click a line number to list the tests credited with running it, with their latest outcome and evidence granularity, then those measured on an older version of the file; click a test to open it in the **Tests** tab. The view refreshes after each run and file change. `?tab=coverage&mode=changes&base=branch&ref=main` links straight to it.

C# source in the coverage detail pane uses the same theme-aware syntax highlighting as test source excerpts: keywords, strings, comments and numbers are colored without changing the coverage backgrounds or line selection. Other file types are shown as plain text.

The **Runs** tab lists the runs kept in the [run history](#run-history-and-failure-classification), newest first, with each run's trigger, scope and passed, failed and skipped counts. Selecting a run shows its per-test results, failures first with their messages, and compares it with an earlier run (the previous one by default): new failures, fixed tests, tests that passed in both but became at least twice as slow and 100 ms slower, tests still failing, added tests and, for a run of all tests, tests that did not run. Click a test to open it in the **Tests** tab.

The **Timeline** tab tells the story of the daemon's session, newest first: each edit (the files that changed between runs), each run with its trigger, outcome and the tests it newly failed or fixed, and the MCP tool calls agents made in between. Identical consecutive calls collapse into one row; click a call for its parameters and result. **Agent calls** in the header shows or hides them. A run whose build failed lists its first 10 errors when you click *build failed*. Markers show when a solution was loaded and when the dashboard reconnected. The currently failing tests at the top link to the run and edit that introduced each failure; click a test to follow it through the timeline.

The standalone browser dashboard's **Machine** tab shows live worktree owners and reports ownership-read or stale-record cleanup failures. It refreshes while open and links to another owner's local dashboard when available; it does not infer whether an owner is running tests. This tab is not available in the Copilot canvas.

Keyboard shortcuts (press `?` in the dashboard for the list): `R` runs the selection, `[` and `]` move to the previous or next failure, `1`–`4` show or hide failed, passed, skipped and not-run tests, `G` cycles the grouping, `E` expands or collapses all, and `S` sorts by duration (press again to reverse).

Dashboard styles are bundled locally; no CDN access is needed. After changing
Tailwind classes in dashboard components, regenerate the checked-in stylesheet:

```sh
cd src/Piston.Web
npm ci
npm run build:css
```

Commit `wwwroot/css/tailwind.css` with the component changes. Normal .NET builds
and tool installations use this generated file and do not require Node.js.

## MCP server (AI agents)

For coding agents, use the stdio server. `piston init copilot --scope repo --write` installs a project-scoped entry, which Copilot CLI loads only after folder trust. `piston init copilot --write` installs a global user-scoped entry instead; this starts Piston for sessions in any repository. `piston init claude --write` installs the skill and prints a command to register the MCP server. Copilot CLI's user-scoped `~/.copilot/mcp-config.json` entry is:

```json
{ "mcpServers": { "piston": { "type": "local", "command": "piston", "args": ["mcp"], "tools": ["*"] } } }
```

The agent host starts one `piston mcp` process per session, with the working directory set to the session's worktree. That process:
- runs an in-process engine: a full startup run, then watcher-triggered runs;
- logs only to stderr;
- exits when the session ends (stdin EOF, SIGTERM, or parent death on Unix), killing build/test processes and releasing worktree ownership;
- exits if the worktree is deleted.

Piston has no trust prompt of its own. See [Running repository code](../SECURITY.md#running-repository-code).

If another Piston process already owns the worktree, or the engine cannot start, the server still answers and every tool reports the reason. Ask for explicit consent before running a separate test command as a fallback. To uninstall, run `dotnet tool uninstall -g DamianH.Piston` and remove the config entry.

The daemon always exposes an HTTP MCP endpoint backed by the running engine, on port 5200 unless `--mcp-port` (or `mcpPort` in `.piston.json`) says otherwise. Connect at `http://localhost:5200` (the root endpoint, not `/mcp`). The daemon retains current state. Runs launch `dotnet build` and fresh test processes, unless [warm test hosts](#warm-test-hosts) are enabled for MTP projects.

To set up a coding agent (Copilot CLI, Claude Code or another MCP client), follow [docs/agent-usage.md](agent-usage.md). It covers setup, the verification contract and a custom-instructions snippet.

| Tool | Description |
|---|---|
| `verify` | Get current full verification (optional `expectedSolution` guard; the reply names the `Solution:`). Reuses a current full run or composes complete unfiltered project results whose input closures match the current graph, provided a successful whole-solution build is current. Otherwise it awaits an active full run, or builds the solution and runs missing projects (falling back to a full run when no evidence can be reused). A full verification request waits in the bulk queue rather than cancelling an active selective run; cancelling that queued request returns `Cancelled`. It retries at most twice when the source changes mid-run, then reports `Stale`. Returns a compact verdict (`Passed`, `TestsFailed`, `BuildFailed`, `Incomplete`, `Stale`, `Cancelled`, `Faulted`, `TimedOut`, `NotFullScope`) with contributing run IDs, fingerprint, counts and capped failures. Only `Passed` is proof. |
| `run_tests` | Queue a full build + test run in the bulk lane without cancelling an active run; returns a textual summary plus a `Run:` line with the run ID, status, scope, freshness and source fingerprint. |
| `get_test_run` | Read one run's solution path, provenance, build diagnostics and per-test results as JSON (`piston.test-run/v1`): `runId` = an ID, `latest` (default) or `active`. |
| `get_test_result` | Read one test's stdout, stderr, failure details and attachment metadata as JSON (`piston.test-result/v1`): `test` is a fully-qualified name or method name; optional `runId` is an ID, `latest`, `active` or empty (newest retained match), and optional `project` disambiguates projects. |
| `get_test_history` | Recorded results of one test (`test`, optional `project`) across runs in this worktree, newest first, with run ID, time, status, duration, source fingerprint and retry attempt; a flaky test has an `Evidence:` line. Empty `test` lists flaky tests with their evidence. See [Run history and failure classification](#run-history-and-failure-classification). |
| `get_test_results` | Read current accumulated test results (may combine several runs; each suite shows its run ID). |
| `set_test_filter` | Apply a test name filter. |
| `stop_test` | Stop a hanging test: cancels the run of `project` (relative to the solution directory), or without one, the project with the longest-running test. The test fails as stopped and the project's unfinished tests are `NotRun`; see [Slow and hanging tests](#slow-and-hanging-tests). |
| `get_coverage` | Line and branch coverage as JSON (`piston.coverage/v1`). Without `file`: solution and per-module totals plus the files with the most uncovered lines (`maxFiles`, default 50); returns an error when no lines were measured. With `file`: its totals, uncovered and partly covered line ranges, and current-source lines without validated evidence (`staleLines`). Incomplete collection adds `measurementStatus` and `unmeasuredProjects`. Requires coverage. |
| `get_changed_line_coverage` | A verdict for each changed line (see [git bases](#git-bases)), as JSON (`piston.changed-line-coverage/v2`): covered by passing tests, covered only by failing tests, uncovered, non-executable, or unknown with a reason such as stale. Lines whose code changed since it was measured (or, for a range, in a file that differs from the working tree) are always unknown; lines in unchanged C# members keep their remapped coverage. See [verdicts](agent-usage.md#changed-line-coverage-verdicts). Requires coverage. |
| `export_coverage` | Write the coverage report as LCOV or Cobertura (`format`) to `outputPath`, which must be inside the solution directory (default `.piston/coverage/lcov.info` or `cobertura.xml`). Requires coverage. |
| `plan_affected_tests` | Preview what Piston would build and run for `files` (or git changes, see [git bases](#git-bases)) without running anything, as JSON (`piston.affected-plan/v1`): `scope` (`full`, `projects`, `tests` or `none`), an `explanation`, the projects, any `warnings`, and with coverage the selected tests with changed lines, optional member identities and the granularity of that evidence (`run`, `class` or `test`). |
| `run_affected_tests` | The result of testing those changes: the same JSON plus `reused` and `run` (ID, status, trigger, `freshness`, counts, failed tests with messages, `newlyFailing` and `fixed` counts, and the errors of a failed build; null when nothing is affected and no run is reused). It waits for a run in progress and reuses the latest run when that run tested the files on the present source; otherwise it runs the plan and waits for it. See [faster feedback](agent-usage.md#5-faster-feedback-while-iterating). For example, `base: "branch"` covers everything since the branch left `main`. |
| `get_mcp_operation` | Resume a pending affected-test or verification request using its `operationId`. If verification reports `Status: Finished`, call `verify` again for a current verdict. |
| `clear_results` | Clear current test suites, last-run timestamp, saved result snapshot, coverage state, persisted coverage, and retained artifacts in the current solution directory. Clearing waits for any attachment-retention and retry-publication transaction already in progress; a run still executing its initial tests may publish new results afterwards. |

`verify` and `run_affected_tests` return an operation ID when a request takes longer
than 20 seconds. The operation continues without the canvas; use
`get_mcp_operation` to wait for it. A pending status is not a result or a pass.
Completed operation IDs are retained for up to 15 minutes, subject to eviction
under load.

Piston provides no code intelligence (diagnostics, rename, semantic search); agents
can use Roslyn-based tools alongside it.

`run_tests` awaits the specific engine request with timeout/cancellation and
returns that run's record, rather than polling an aggregate phase or reading
results from an earlier run. `get_test_results` reads
accumulated state without starting a run; preserved results from unaffected
suites are not proof that every test ran after the latest edit. After a daemon
restart, saved results are available immediately but are marked as restored and
not re-verified; only a new run can make them current.

### Run provenance

Every run, including startup and file-change runs, gets a record in the
`piston.test-run/v1` JSON format that `get_test_run` returns. The record holds:

- a unique `runId` and a sequence number;
- the trigger (`Startup`, `Forced`, `FileChange` or `Targeted`) and, for a file-change run, the `changedFiles` it analysed: the files that triggered it and those left untested by earlier runs that did not complete;
- the status: `Completed`, `Incomplete`, `BuildFailed`, `Cancelled` or `Faulted` (`Queued` or `Running` while active);
- the scope (`Full` or `Selective`), `isFiltered` and the effective filter;
- the run context: solution, test projects, build targets, configuration, SDK, runtime and OS;
- run-local `build` output (status, raw MSBuild errors/warnings including diagnostic IDs and locations, duration), or null if the build did not return. A targeted run that reused the last build reports status `Skipped`;
- `fixedTests` (failed before the run, passed in it) and `newlyFailingTests` (failed in the run but not before it, including new tests; empty for the daemon's first run). Each entry carries a `project` suite name and a result `key`, so identically named tests in different projects remain distinct;
- per-project outcomes, duplicate test IDs, and every test's fully qualified name and status. A multi-targeted project reports each test once per framework, with a `targetFramework` field (e.g. `net8.0`); test names in failure lists then carry the framework, as in `Ns.Class.Method [net8.0]`. In MTP server mode, each data-driven case's name ends with a short hash of its test node UID, as in `Ns.Class.Method(x: 1) #3f9a1c0e`, so cases whose display names coincide (xUnit truncates long arguments) stay distinct; `get_test_result` also accepts the name without the hash.

When a project reports no tests, its outcome carries a `noTestsReason` and the run's status reason repeats it. Piston checks the project file first (an MTP project without `<OutputType>Exe</OutputType>`, no known test framework, a VSTest project missing `Microsoft.NET.Test.Sdk` or its framework adapter), then the runner output ("No test is available", exit code 8, testhost crashes), and otherwise points at `.piston/diagnostics.log`.

The source fingerprint is a SHA-256 over the solution's source inputs. These are also the files whose changes the watcher reacts to. Once the solution graph has been evaluated, the fingerprint is `piston-source-v3`. It covers:

- the solution file;
- every file in the directory of each project under the solution directory, except files git ignores;
- `.editorconfig`, `.gitignore`, `Directory.Build.*`, `Directory.Packages.props`, `Directory.Solution.*`, `global.json` and `NuGet.config` in the solution directory and in the directories between it and each project;
- every evaluated build input under the solution directory, whether git ignores it or not: imports, and `Compile`, `None`, `Content` and other declared file items.

Until the graph is available, or when it cannot be evaluated, the fingerprint is `piston-source-v2`, which covers every file under the solution directory. Both exclude `bin`, `obj`, `TestResults`, `.git`, `.vs`, `.idea`, `.piston` and `node_modules`. Both also cover the nearest ancestor `global.json`, `Directory.Build.*`, `Directory.Packages.props` and `NuGet.config`. Git-ignore rules come from `git ls-files`/`git check-ignore`. Without git, every file in a project directory counts.

Files tests write outside project directories (for example a cache under the repository root) do not trigger runs or change the fingerprint. Neither do git-ignored files inside them. Paths and contents are length-prefixed (unsigned 64-bit big-endian byte lengths), so embedded NUL bytes cannot collide with file boundaries. Capture is attempted before and after every started run, including cancellation and faults; unavailable fingerprints are reported as `Unknown`. Queued requests cancelled before starting have no fingerprints. A run is `Stale` if the fingerprint changed or the file watcher saw a change during the run. Once a coordinated build has finished, a file change supersedes affected project work while unaffected projects can finish; earlier or uncoordinated work uses a conservative cancellation fallback.

`isCurrentFullResult` is true only for a `Completed`, unfiltered, `Full`-scope, `Current` run with no duplicate IDs or unfinished (`NotRun`/`Running`) tests. Selective or filtered runs never qualify, and a filter can turn even a forced run into a filtered one.

A `BuildFailed` run can have `Current` build diagnostics but is never a current full
**test** result. Its `build` is captured from that run, not the aggregate `LastBuild`,
and is also available as `TestRunDto.Build` in protocol snapshots. Consumers must
check the requested run ID, solution path, before/after source fingerprints and
freshness before treating a diagnostic as evidence for their source generation.

Limits:

- Full run records (what `get_test_run` returns) are kept for the 16 most recent runs in memory. Across daemon restarts, only the latest run and aggregate result tree are restored; the remaining per-test outcomes persist separately in the [run history](#run-history-and-failure-classification). Execution logs are dropped from older run records; aggregate project suites retain the latest log per project.
- Each test result retains at most 64 Ki characters each for standard output, standard error, `ErrorMessage` and `StackTrace`. Output streams keep their beginning and end with a truncation marker; error messages and stack traces keep their beginning. This bounds those four fields to 256 Ki UTF-16 characters (about 512 KiB) per test result, independent of console-output volume.
- Test attachments are copied into `.piston/artifacts/<runId>/` before runner temp files are removed. Retention is capped at 16 MiB per file, 32 files per test and 256 MiB per run. The dashboard serves only retained artifacts referenced by current/restored results; orphaned files are pruned. These caps limit disk use but do not limit the number of artifact metadata entries reported for a test.
- A build retains at most 500 errors and 500 warnings, with each diagnostic limited to 2,000 characters. `OmittedErrors` and `OmittedWarnings` (also in the MCP `get_test_run` build object) report how many more there were; the dashboard and `verify` report indicate omissions.
- Each test-completion activity event retains at most 50 failures, with the test name and message each limited to 1,000 characters. Each build-completion event retains at most 50 errors of at most 1,000 characters. The event's `failed`/`errorCount` fields remain the total. A session timeline entry keeps at most 10 build errors of at most 1,000 characters, with the total, and the dashboard's Timeline tab shows how many were omitted.
- Each project execution log retains at most 2,000 entries of at most 4,000 characters. Older `RecentRuns` records drop their log copies; the latest run and aggregate project suites keep the logs needed by the dashboard.
- `.piston/diagnostics.log` rotates at 10 MiB to one previous file, `.piston/diagnostics.log.1`; log entries are limited to 4,000 characters. Starting the daemon clears both files. For logs that survive restarts, turn on [central diagnostics](#central-diagnostics).
- The fingerprint does not cover sources outside the solution directory, installed SDKs, the NuGet cache, or merged user/machine NuGet configuration.
- A `piston-source-v3` fingerprint does not cover undeclared files outside project directories, such as test data a test reads by path from the repository root. Declare them as `None` or `Content` items so they count. Files a test writes inside its project directory count unless git ignores them, so git-ignore them, or write them under `bin`, `obj`, `TestResults` or the system temp directory. A new project directory, or a git-ignored file newly matched by a project's item globs, counts once the solution graph refreshes, for example after the solution or project file is saved.
- `verify` reevaluates project inputs and returns `NotFullScope` for user projects, imports or declared files outside the fingerprint (including excluded directories). SDK/workload files, packages and generated restore imports remain toolchain/cache exclusions. Evaluation failure is `Faulted`; neither verdict is a pass or a hidden fallback.
- Full runs refresh the solution graph before selecting test projects. `verify` also rejects an otherwise current run if its selected projects omit a test project from the refreshed graph.
- The SDK version is recorded from `dotnet --version` run in the solution directory.
- `context.workingDirectory` is the build/SDK-probe directory: the solution directory. `context.testWorkingDirectories` records each test target's actual directory: the solution directory for MTP, the project directory for VSTest. Builds and test processes start there, so the watched solution's `global.json` (SDK and test runner) applies, not the daemon's.

### Worktree ownership and execution

Daemons for the same OS user coordinate through a per-user directory: `$PISTON_EXECUTION_DIRECTORY` if set (must be absolute), otherwise `Piston/execution` under the local application-data folder (`~/.local/share/Piston/execution` on Linux). It must be on a local filesystem. At startup the daemon creates or tightens its Unix coordination directories to mode 0700 and checks that file locks are enforced there. If they are not (for example `DOTNET_SYSTEM_IO_DISABLEFILELOCKING` is set), the daemon refuses to start.

- **One owner per worktree.** A daemon takes an exclusive lock for its solution's worktree: the nearest ancestor that contains `.git`, after resolving symlinks, or the solution directory if there is none. A second daemon for any solution in the same worktree exits with an error that names the owner's PID, solution and start time. The OS releases the lock when the owner exits or crashes, so a stale owner never blocks a restart.
- **Per-worktree execution.** The daemon schedules work in interactive, bulk and background lanes. Compatible foreground runs can overlap, but a build waits for the worktree's running tests and discovery to release their shared output barrier. Independent worktrees may build and test concurrently, without a machine-wide CPU, memory or container capacity queue. `parallelism` and `--parallelism` set normal worker capacity; `expressSlots` adds interactive-only capacity. Conflicting [test resources](#integration-test-resources) still wait for each other.

Graceful engine disposal waits for cancelled pipelines to finish before releasing worktree ownership. Build/test cancellation waits for the killed runner to exit.

**Migration:** Machine budgets have been removed. Before starting a new daemon or MCP process, remove `budget.json` from the coordination directory and remove `execution.memoryMb` from `.piston.json`; Piston reports the relevant path rather than silently ignoring either setting. `piston status` and `piston stop` remain available to find and stop old owners. Restart older daemon and MCP processes as well: old versions continue applying their own admission limits and do not account for runs started by the new version. The `admission` run field and machine budget, running and queue fields have been removed from the MCP and protocol responses.

Builds, test execution and discovery use a launcher that establishes a Unix process group or Windows job before starting the command. The launcher uses Piston's runtime installation, but resolves the target command in the original Piston process's context, preserving SDK selection. On Windows, commands remain windowless and inherit the redirected stdout/stderr handles; only the engine retains the job handle, so engine exit also terminates the job. On Unix, a guardian in the group watches a private owner-lifetime pipe and kills the group when the engine exits, including abruptly. It survives the command launcher exiting so orphaned descendants remain protected. After the command exits, redirected stdout/stderr get a five-second drain grace period. If descendants keep those streams open, Piston terminates the owned tree, bounds termination cleanup to ten seconds, and records that output was cut off in the run or diagnostic log. Build cleanup failures fail the build result. This containment does not cover deliberately detached processes or external resources such as containers. Restart older engines after upgrading to get these guarantees.

There is no OS-level CPU or memory cap; concurrent worktrees can increase machine resource pressure. Owner `.lock` files are left in place on purpose.

### Integration-test resources

Test projects that start containers or bind fixed ports collide when two worktrees run them at the same time. Piston schedules them through the same per-user coordination directory, so such runs queue instead of failing:

- **Inference.** A test project that directly references a container testing package (`Testcontainers`, `Testcontainers.*`, `DotNet.Testcontainers*`, `Aspire.Hosting.Testing`, `Docker.DotNet*`, `Ductus.FluentDocker*`, `Squadron.*`) uses containers. References across all target frameworks are combined, including framework-conditional references. By default it is isolated per repository: only one run of that project at a time across all worktrees of the repository (on this machine, for this user), because such tests often reuse fixed container names, volumes and ports. Projects without container packages run without coordination unless a rule declares resources.
- **Exclusive resources.** A run holds all of its resources at once, and a project waits, before taking a test-process slot, while another run holds or is queued ahead for any of them. Waiting is first-in, first-out per resource, so nothing starves or deadlocks. Resources are released when the project's test process ends, when the run is cancelled, or when the daemon exits or crashes.
- **Container projects.** There is no global container limit. Projects that use containers wait only for their inferred or declared exclusive resources.

Declare or relax resources in `.piston.json` with `testResources`. Every rule whose `projects` glob matches a test project applies, in order:

```json
{
  "testResources": [
    { "projects": "tests/Api.IntegrationTests/*.csproj", "exclusive": ["port:5432", "container:api-postgres"] },
    { "projects": "**/*.ContainerTests.csproj", "isolation": "none" },
    { "projects": "Legacy.Tests.csproj", "containers": true, "exclusive": ["resource:shared-sql-database"] }
  ]
}
```

| Property | Description |
|---|---|
| `projects` | Required. Glob matched, ignoring case, against the project path relative to the solution directory with `/` separators. `**` matches any number of directories, `*` and `?` stay within one. A pattern without `/` matches the file name in any directory. |
| `exclusive` | Resources the project's run holds exclusively, shared with any other project (in any worktree) that declares the same key: `port:<1-65535>`, `container:<name>`, or `resource:<any name>`. |
| `containers` | `true` or `false` overrides package inference: whether the project uses containers. |
| `isolation` | `"repository"` (default for container projects) runs the project once at a time across the repository's worktrees; `"none"` drops that default when the project's own resources are declared or it is safe to run in parallel. |

Configuration errors (unknown properties, an invalid key such as `port:70000`, an unknown isolation) fail daemon startup. Rules that match no test project are logged to the diagnostic log. Whole-solution runs, which pass the solution to the runner as one target, hold the union of all test projects' resources.

**Visibility.** A waiting project has status `WaitingForResources`. The protocol state snapshot's `ProjectResourceWaits` and the MCP `get_test_results` text list what it needs and which run holds or is queued ahead for it (resource, project, worktree and PID). The dashboard status bar shows the waiting count with the blockers as a tooltip, and the project's tree node a *waiting for resources* badge. In the **Queue**, select a blocked item to see its exclusive resources and the blockers. An uncontended resource check isn't recorded as a wait, and a `test-execution:` wait is a separate worktree-local claim, not the machine-wide gate. Afterwards, `get_test_run` (each project's `resources`: keys, reasons, `wait` with `waitedMs`, `warnings`) and the run's `ProjectResources` in the protocol record what the project held, and `verify` mentions waits of a second or more.

**Conflict hints.** After acquiring its resources, a run probes its declared `port:` keys and warns when a port is already bound by a process outside Piston. When a failed project's output contains a port or container name conflict (`address already in use`, `port is already allocated`, `container name "…" is already in use`, …), the project's `suspectedResourceConflict` (MCP `get_test_run`, `verify`, `get_test_results`) quotes the evidence and suggests declaring the resource in `testResources`.

Limits: only direct package references are inspected. Coordination covers Piston daemons of the same OS user on one machine; tests run outside Piston, or by another user, are only detected by the port probe and the conflict hints. Test discovery is not gated.

## Coverage and impact selection

Project ownership and transitive dependencies determine affected test projects (Tier 2). With coverage enabled, Tier 3 narrows the run to the tests whose recorded execution touches the **changed lines**:

- Each coverage run records an *impact map*: per test project, the line spans each source file executed, and a snapshot of the file's content. A full, cleanly passing run replaces the project's `run` unit; other runs add to it.
- On a change, Piston diffs the new content against the snapshot and selects the tests of every unit whose executed spans overlap the changed lines. A change outside every executed span (for example a new member) selects every test that executed the file.
- `run` evidence attributes the whole project's execution to all its tests, including skipped tests, so it over-selects rather than excluding a test that might become runnable. On supported modern `.NET` targets with Portable PDBs, Piston stages compiled test outputs after `dotnet build` into sibling `.piston-cov-*` shadow directories and instruments solution assemblies (cached by assembly MVID) so **one normal parallel test run** records both aggregate line/branch coverage and per-test (`impactBackfill`: `"test"` by default, `"class"`, or `"off"`) impact units directly — without requiring collector NuGet packages in user test projects or spawning $O(N)$ idle reruns. Test bodies are attributed per test method (`Ns.Class.Method`) via `AsyncLocal` scopes, while test-class constructors and setup/teardown lifecycle methods are credited across the class. Projects that cannot be shadow-instrumented (such as `.NET Framework` assemblies or non-Portable Windows PDBs) fall back automatically to run-level collector coverage (`Microsoft.Testing.Extensions.CodeCoverage` on MTP or `XPlat Code Coverage` on VSTest) without running $O(N)$ backfill. Current finer evidence overrides coarser evidence; an edit makes class/test units of the changed file outdated, so the `run` unit decides until the affected tests run again. A skipped or otherwise unexecuted test also invalidates its finer evidence. Ordinary comments and whitespace edits do not invalidate these measurements or run tests.
- Tier 3 abstains, and tests are selected by project, when an affected project's measurement is missing or untrustworthy, a test file changed (it may add tests no recording knows), a changed file cannot be read or has no recording, the impact map cannot safely narrow the change, or more than 100 tests are selected. Idle backfill skips unmeasured projects and resumes for them after a successful unfiltered measurement.

Selection by lines is a heuristic, not a proof: code reached through reflection, static state, configuration or data files can affect a test without appearing in its executed lines. Use `verify` for a current full-scope verdict. `plan_affected_tests` previews a selection with the changed lines and evidence granularity behind each test.

Coverage persists in `.piston/piston.db`: the merged line and branch report (what the dashboard, `get_coverage` and the exports read), the file-level test associations and the impact map used for selection. Project collection outcomes are kept for the current engine session; restored coverage is not assumed complete until projects are measured again. The latest aggregate test results, last run record, last build and run timing are also saved in `.piston/<solution>.results.json`. On restart, these are shown immediately with freshness `Unknown` and explicitly marked as not re-verified until a run completes; `verify` never reuses a restored run. The saved snapshot is atomic, clips test output and diagnostics, and is ignored with a diagnostic if it is corrupt, has an unsupported format or was written by a different Piston engine version. `clear_results` removes it. Disable this feature with `"persistResults": false`. The project graph does not persist; test-run history remains separately stored outside the checkout (see [Run history and failure classification](#run-history-and-failure-classification)). Only watched source inputs under the solution directory are recorded, excluding build outputs and code a test loads from elsewhere (such as fixture projects built in a temp directory). A full, unfiltered run replaces the report only when every test project produces a valid report; an incomplete or selective run merges available measurements. The VSTest runner requests `XPlat Code Coverage` (for example via `coverlet.collector`). The MTP runner passes `--coverage --coverage-output-format cobertura` when the test app was built with `Microsoft.Testing.Extensions.CodeCoverage`, still in server mode, so coverage runs keep live per-test progress (falling back to `dotnet test` like any other run, which reports each result only after the test finishes). Without the MTP extension, the project runs without coverage and says why. A VSTest run that produces no report is reported as unmeasured without guessing the cause. Piston does not install collectors or modify test projects.

For multi-targeted MTP projects, Piston checks that every target's test app includes the extension before requesting coverage; if a target is missing it or the outputs cannot all be verified, tests run without coverage. When collection is available, frameworks run separately with isolated result directories so their reports do not overwrite each other. A run is marked incomplete if any target fails to produce a report.

See the [MTP server-mode investigation](mtp-server-mode.md) for the original coverage probe and the controller-connection fix.

### Git bases

The git-based tools take `base` and `baseRef`:

| `base` | Changes |
| --- | --- |
| `working` (default) | Staged, unstaged and untracked changes against `HEAD`. |
| `branch` (default when `baseRef` is set) | Everything since the branch left `baseRef`, uncommitted and untracked changes included. Without `baseRef`, the base is `origin/HEAD`, else the first of `origin/main`, `origin/master`, `main` and `master` that exists. Without a merge base (a shallow clone), Piston compares with `baseRef` directly and warns. |
| `range` | `baseRef` is `A..B` (A against B), `A...B` (the merge base of A and B against B) or one commit (its own changes). An empty side means `HEAD`. |

### Selective builds

Piston builds the union of affected production and
test projects with one temporary solution-filter build, allowing restore and
MSBuild dependency scheduling before no-build test execution. It preserves
`.sln`/`.slnx` solution context and `.slnf` membership. Unsupported/unreadable
solution paths or non-member targets fall back to sequential per-project builds
with `--no-restore`; a selective run with no affected tests builds only. Full
runs still build the original solution.

## Configuration file

With an explicit solution argument, Piston reads the optional `.piston.json` in
that solution's directory. Without an argument, it reads `.piston.json` in the
current directory before resolving the solution and retains that config even
when `solution` points into another directory, including when the web command
auto-starts a daemon. Invalid config files are reported
as errors rather than silently ignored.
Supplied CLI values override corresponding config values. Coverage defaults to
on; `--coverage` or `--no-coverage` overrides `coverageEnabled`, and specifying
both is an error. The MCP dashboard is always enabled: the legacy `--dashboard`
flag and `dashboard` config value no longer control it. A `false` config value
produces a warning; remove the obsolete setting. Also, non-positive
debounce/parallelism values fall back to config/defaults. There is
no implemented `.piston/config.json` or user-global config hierarchy for daemon
options; dashboard preferences live in the separate [user settings file](#user-settings).

```json
{
  "debounceMs": 500,
  "testFilter": "MyNamespace",
  "coverageEnabled": true,
  "parallelism": 4,
  "mcpPort": 5200
}
```

| Field | Type | Description |
|---|---|---|
| `solution` | `string` | Default solution path, relative to the config file (or absolute). An explicit CLI solution argument overrides it. |
| `debounceMs` | `int` | File-change debounce interval in milliseconds. |
| `testFilter` | `string` | Default filter passed to the selected test runner. |
| `coverageEnabled` | `bool` | Request coverage collection (default `true`); set `false` to opt out. |
| `impactBackfill` | `string` | With coverage, how finely to attribute executed lines to tests: `"test"` (default), `"class"` or `"off"` (run-level only). Collected in-process during normal runs on supported `.NET` targets; see [Coverage and impact selection](#coverage-and-impact-selection). |
| `backfillParallelism` | `int` | Maximum concurrent impact-backfill workers when foreground work is idle. `0` = auto: `max(1, ProcessorCount - 1)`. |
| `hangThreshold` | `string` | How long a test runs before it is reported as possibly hanging (default: half the test timeout, or `60s` when the timeout is off). See [Slow and hanging tests](#slow-and-hanging-tests). |
| `history` | `bool` | Keep per-test run history and classify failures (default `true`). See [Run history and failure classification](#run-history-and-failure-classification). |
| `persistResults` | `bool` | Save and restore the latest aggregate test results across daemon restarts (default `true`). Restored results are unverified until a new run completes. |
| `retryFailures` | `int` | Re-run a run's failed tests up to this many times (`0` to `3`, default `0`: off). See [Retrying failed tests](#retrying-failed-tests). |
| `warmTestHosts` | `bool` | Keep MTP test apps running between runs to skip host start-up (default `false`). See [Warm test hosts](#warm-test-hosts). |
| `parallelism` | `int` | Normal concurrent build and test workers. `0` = auto: half the logical processor count, at least one. |
| `expressSlots` | `int` | Additional interactive-only workers (default 1; `0` disables them). |
| `processRecycleAfter` | `int` | Accepted for compatibility; ignored. |
| `pipeName` | `string` | Override the named pipe name. |
| `stdio` | `bool` | Use stdin/stdout JSON-RPC transport. |
| `mcpPort` | `int` | Port for the daemon's MCP server (default 5200). |
| `testExecutionMode` | `string` | `"Auto"` and `"Process"` currently both route between MTP and VSTest. `"InProcess"` is not implemented and throws at startup. |
| `testResources` | `array` | Exclusive resources of test projects and overrides of container inference. See [Integration-test resources](#integration-test-resources). |

### Slow and hanging tests

While tests run, the status bar shows the test that has been running longest and its elapsed time, and
`get_test_results` reports it as `Longest running:`. After `hangThreshold` the test is marked **possibly hanging**,
a warning goes to `.piston/diagnostics.log` once, and the run's `possiblyHangingTests` (in `get_test_run`) lists it.

The **test timeout** is a per-test limit, 1 minute by default. Change it in the dashboard's **Settings** (Off, 30 s,
1, 2, 5 or 10 minutes, or a custom number of seconds); it is stored with your [user settings](#user-settings) as
`tests.timeoutSeconds` (`0` turns it off) and applies from the next run. It is not a `.piston.json` key: a
`testTimeout` there is ignored with a warning. When a test runs longer, Piston:

1. reads the managed stacks of that project's .NET test processes with ClrMD and writes a full dump of the process
   running the test;
2. cancels that project's test process (other projects go on).

The test fails with "Timed out after 1 min: the test ran longer than the test timeout (1 min).". Its stack trace shows
the threads that reference the test, and it has two attachments: `hang-stacks.txt` (every thread of every inspected
process) and `hang-<pid>.dmp`. Open the dump in Visual Studio, WinDbg or `dotnet-dump analyze`. Dumps are kept in the
run's artifacts (`.piston/artifacts`) regardless of the per-file size limit, but only the newest 3 are kept. Capturing
diagnostics is limited to 60 seconds. The project's other unfinished tests are `NotRun`, its finished tests keep their
results, and its outcome is `TimedOut` with `timedOutTest`. The run ends `Incomplete`, its status reason names the
test, and coverage is published for the other projects (the timed-out project's is reported as not measured).

To end a hanging test sooner, right-click its running project row in the **Project tree** and choose
**Stop project run**. From the keyboard, select the project and press <kbd>Shift</kbd>+<kbd>F10</kbd> or the Menu key.
Unlike toolbar **Pause**, this stops only that project; other projects continue and automatic processing is unchanged.
You can also call the `stop_test` MCP tool (optional `project`; without one it stops the project with the longest-running test).
The project's run ends as for a timeout, with the same diagnostics, and the test fails with "Stopped after …: the run was
stopped on request." A project with no running test is cancelled without diagnostics.

`hangThreshold` durations are seconds (`90`) or a number with a unit (`500ms`, `30s`, `5m`, `1.5h`); `0` or `"off"`
turns the warning off. Tests are timed from when the runner reports them started, so only runners that report running
tests (MTP server mode and VSTest with Piston's live collector) can time them; elsewhere neither the warning nor the
timeout applies, but **Stop** still cancels the run.

### Central diagnostics

`.piston/diagnostics.log` is per worktree and cleared whenever the daemon starts. To keep diagnostics across restarts
and worktrees, for example to scan them for problems on a schedule, set `PISTON_LOG_DIRECTORY` to an absolute directory
outside your worktrees. Central diagnostics are off unless it is set.

Each engine process then writes to
`<PISTON_LOG_DIRECTORY>/<repository>-<hash>/<worktree>-<hash>/` (the same folders as run history):

- `<yyyyMMddTHHmmssfffZ>-<pid>.log`: everything `.piston/diagnostics.log` gets, with full UTC timestamps. It rotates at
  10 MiB into new files `<…>-<pid>.1.log`, `<…>-<pid>.2.log` and so on; each event's `log` names the file that was current when it was written.
- `<yyyyMMddTHHmmssfffZ>-<pid>.events.jsonl`: one JSON object per line for each problem or lifecycle event, with `ts`,
  `kind`, `severity` (`info`, `warning`, `error`), `message`, and where they apply `runId`, `project`, `test` and
  `durationMs` (the run's duration), plus `pid`, `solution`, `worktree` and `log` (the matching log file).
- `worktree.json`: the repository, worktree and solution the hashed folder names stand for.

Event kinds:

| Kind | Severity | When |
|---|---|---|
| `engine-started`, `engine-stopped` | info | The engine took ownership of the worktree, and shut down cleanly. A start without a stop means the process crashed or was killed. |
| `run-incomplete` | warning | A run finished without results from every selected project. |
| `run-faulted` | error | A run threw an unexpected exception. |
| `run-cancelled` | info | A run was cancelled or superseded. Build cancellations you request are excluded. |
| `build-failed` | info | A run's build failed. |
| `project-superseded` | info | A project's results were discarded because a newer run replaced them. |
| `project-crashed`, `project-failed` | error | A test host crashed, or a project produced no results because of a runner error. |
| `project-timed-out` | warning | A test ran past the test timeout (`test` names it). |
| `possibly-hanging-test` | warning | A test ran past the hang warning threshold. |
| `no-tests` | warning | A project reported no tests in an unfiltered run. |
| `runner-error` | error | The test runner reported an error. |
| `recheck-unavailable` | warning | Piston could not confirm a project's inputs were unchanged after its run. |
| `graph-load-failed` | warning | The solution graph failed to load; runs fall back to full scope. |
| `queued-run-failed` | error | A queued startup or file-change run threw. |
| `source-monitoring-failed` | error | The file watcher failed; restart the daemon. |
| `git-timed-out` | warning | A git command timed out. |
| `process-tree-kill-failed` | warning | Piston could not terminate a test process tree. |

When an engine starts it deletes this feature's files older than 14 days, then the oldest until the rest total at most
500 MB, and removes its folders left empty. It only touches `<name>-<hash>/<name>-<hash>` folders and its own file names, never other content in the directory. A directory inside the worktree, including through a link,
is refused, because writing there would change the source fingerprint. The logs contain command lines and test output,
so treat the directory like the logs themselves.

### Run history and failure classification

Piston records every finished run's per-test outcomes in a history file outside the checkout, so deleting a worktree
or running `clear_results` keeps it. The file is
`<base>/<repository>-<hash>/<worktree>-<hash>/<solution>.history.json`, where `<base>` is `PISTON_HISTORY_DIRECTORY`
(an absolute path outside the worktree) or `Piston/history` under the per-user local application data folder
(`~/.local/share` on Linux, `%LOCALAPPDATA%` on Windows). Worktrees of one repository share the repository folder and
keep separate files, because branches differ. It keeps the last 20 results of each test, the last 50 runs with their
per-test results and errors, and drops tests not run for 30 days. Only the daemon that owns the worktree writes it.

Each failed test in a run is classified against that worktree's earlier results:

- **new**: the test's previous recorded result was a pass;
- **pre-existing**: it was already failing (the evidence names the first failing run and the last pass, if any);
- **flaky**: within its recorded window it both passed and failed on the same source fingerprint, counting the
  results other worktrees of the same repository recorded on that fingerprint, or it both passed and failed across
  [retries](#retrying-failed-tests) within one run. Only `Current` runs carry a fingerprint, so an edit-break-fix loop
  is not mistaken for flakiness;
- **unknown**: there is no earlier pass or fail. Missing history is not proof that a failure is new.

Every flaky label carries its evidence: how many times the test passed and failed, on which source (or within which
run, for retries), how many of those outcomes came from retries, and which other worktrees contributed, with the
newest outcomes listed. Other worktrees' history files are read, never written.

`verify` lists failures with their class, new ones first, after a `Failure history:` count line; a flaky failure's
tag gives its evidence in brief. `get_test_run` includes `failureClassifications` (project, test, kind, evidence and,
for flaky tests, `flakiness`), and `get_test_history` prints an `Evidence:` line and the other worktrees' outcomes.
The dashboard's **Runs** tab browses and compares the kept runs, and the **Tests** tab marks and filters new failures
and flaky tests; the flaky badge's tooltip and the test's history strip show the evidence. Set `"history": false` to
turn this off.

### Retrying failed tests

With `"retryFailures": n` (1 to 3), a run re-runs its failed tests up to `n` times against the same build, without
coverage, before it finishes; each test stops being retried once it passes. A test that passes on a retry ends
`Passed`, so `verify` can pass, but it is never hidden:

- `verify` lists it under `Passed on retry`, with its last failure message and flakiness evidence, and a test that
  failed every attempt is tagged `(failed all n attempts)`;
- `get_test_run` gives each retried test's earlier `attempts`, the run's `retryLimit`, `summary.passedOnRetry` and
  `retriesSkippedReason`;
- the run history records every attempt (so a pass after a failure marks the test flaky), and `get_test_history`
  marks them `retry n`;
- the dashboard shows a **retried** badge, the attempts in the test's details, retry counts in the **Runs** tab and
  the retry in progress in the status bar.

Retries are skipped, with the reason reported, when more than 20 tests failed (likely a real breakage) and for the
tests of a project that timed out. A retry that crashes, times out, reports no results or fails a test that was not
being retried (such as another case of a parameterized test) is not used, and a retry that does not report a failed
test exactly once (for example without the framework it failed under) does not clear that failure; those tests keep
their failure and the reason is reported too. Retries are off by default.

### Warm test hosts

With `"warmTestHosts": true`, Piston keeps each Microsoft.Testing.Platform test app running in server mode after a
discovery or run, and sends later requests for that app over the same connection, so they skip process start-up and
initialization. Before any build, Piston stops its retained hosts and waits for them to exit, releasing loaded DLLs
so MSBuild can overwrite output on Windows. No-build requests can keep reusing a host. A host is also replaced
when anything in its app's output directory changes, when it exits,
and after a failed, timed-out or cancelled request; cancelling kills it. A host serves one request at a time, so a
second concurrent request for the same app gets its own process, and a reused host that fails before reporting any
test is retried once in a new process. Coverage runs always start a fresh process. Warm hosts
get the environment variable `PISTON_WARM_HOST=1`, so a test suite can tell when process-wide state may outlive a
run; state that a fresh process would reset (statics, environment changes) carries over between runs, which is why
this is off by default. Projects needing resource coordination always use fresh processes for discovery and execution,
even with warm hosts enabled, so process-lifetime resources cannot outlive their leases. Hosts are asked to exit when the daemon stops.

### User settings

Machine-wide preferences shared by every daemon and dashboard of the current user
live in `$PISTON_SETTINGS_FILE` if set (must be absolute), otherwise
`Piston/settings.json` under the roaming application-data folder
(`~/.config/Piston/settings.json` on Linux, `%APPDATA%\Piston\settings.json` on
Windows). Change them from the gear (Settings) button in the dashboard header,
which also shows the file path. The dashboard writes the file when a preference
changes and reads it each time it connects; you can also edit it by hand. The
color theme is a per-browser preference and is not stored in this file. A missing file, invalid JSON or
invalid values fall back to defaults. Unknown keys are preserved on write.

```json
{
  "dashboard": {
    "detailPane": "bottom"
  },
  "tests": {
    "timeoutSeconds": 120
  }
}
```

| Field | Type | Description |
|---|---|---|
| `dashboard.detailPane` | `string` | Where the test details pane docks when a dashboard opens: `"right"` (default) or `"bottom"`. |
| `tests.timeoutSeconds` | `number` | The [test timeout](#slow-and-hanging-tests) in seconds: `60` by default, `0` turns it off, at most `86400`. Read by every daemon at the start of each run. |

### Child process environment

Builds, test discovery and test hosts get the daemon's environment except for
variables that describe how the daemon itself was started, so that a test sees what `dotnet test`
in a terminal would:

- listen addresses: `ASPNETCORE_URLS`, `ASPNETCORE_HTTP(S)_PORTS`, `ASPNETCORE_HTTPS_PORT`, `DOTNET_URLS`, `DOTNET_HTTP(S)_PORTS`;
- `dotnet watch` and hot reload: `DOTNET_WATCH*`, `DOTNET_HOTRELOAD_*`, `DOTNET_MODIFIABLE_ASSEMBLIES`, and the hot reload entry of `DOTNET_STARTUP_HOOKS` (other hooks are kept);
- launch profiles and IDE debug sessions: `DOTNET_LAUNCH_PROFILE`, `DEBUG_SESSION_*`;
- an Aspire AppHost run: `ASPIRE_*`, `DCP_*`, `DOTNET_DASHBOARD_*` and `DOTNET_RESOURCE_SERVICE_*`. Aspire user settings such as `ASPIRE_CONTAINER_RUNTIME` are kept.

A test run's log lists the variables it did not inherit. To keep some, set
`PISTON_TEST_ENV_PASSTHROUGH` on the daemon to names or `PREFIX*` patterns separated
by `;` or `,` (for example `ASPNETCORE_URLS;ASPIRE_DASHBOARD_*`).

Child processes also get `DiffEngine_Disabled=true` unless it is already set, so snapshot
tests (Verify) do not open a diff tool for every failure while Piston runs in the background.
