# Piston Architecture

## Scope and status

Piston is an MCP-based continuous test runner for .NET. Agents reach it through a
per-session stdio MCP server (`piston mcp`) or the daemon's HTTP MCP endpoint;
people use the same engine through the web dashboard. It builds in the watched
checkout using standard `dotnet build` commands (never shadow-copying sources or
rewriting MSBuild project files), and when coverage is enabled, stages compiled
test outputs into sibling shadow directories to collect per-test and aggregate
coverage in a single test run.

This document describes implemented behavior and its limits.

## Components

| Project | Responsibility |
|---|---|
| `Piston` | .NET tool: CLI launch/attach, browser, foreground daemon, stop/status, stdio MCP server (`piston mcp`); daemon composition, protocol routing, web hosting, configuration, MCP tools and call tracking. On Windows the packed tool starts through `piston.cmd`, which runs a per-build copy outside the .NET tool store (`RuntimeStaging`) so `dotnet tool update` never finds it in use. |
| `Piston.Engine` | Watcher, impact analysis, builds, test execution, current state, coverage processing. |
| `Piston.Protocol` | JSON-RPC contracts, DTOs, framing, named-pipe and stdio transports. |
| `Piston.Web` | Blazor WebAssembly dashboard connected over WebSocket. |
| `Piston.LiveCollector` | VSTest data collector, deployed with the engine, that streams per-test start/end events to the engine over loopback (`PISTON_LIVE_PORT`). |
| `Piston.CoverageRuntime` | Zero-dependency `netstandard2.0` probe runtime deployed into shadow-staged test directories to track `AsyncLocal`/`[ThreadStatic]` test and class scopes and flush `.pistoncov` hit bitmaps on exit. |
| `Piston.ProcessHost` | Launcher that puts a build or test command in its own Unix session or Windows job, so the engine can terminate the command and its descendants together (`OwnedProcess`). |

Hosting and MCP source live in `src/Piston/Hosting` and `src/Piston/Mcp`.
Their `Piston.Hosting` and `Piston.Mcp` namespaces remain, but they are not
separate projects or assemblies.

The production dependency shape is:

```text
Piston (CLI + host + MCP) ------> Piston.Engine ------> Piston.ProcessHost
         |                                |
         |                                +---- deploys Piston.LiveCollector (not loaded in-process)
         |                                +---- deploys Piston.CoverageRuntime (injected into shadow test dirs)
         |
         +---------------------> Piston.Protocol <----- Piston.Web
         |
         +---- publishes/copies Piston.Web static assets (not an assembly reference)
```

`Piston.Engine` remains the MSBuild-loading and test-execution boundary and has
no reference to `Piston.Protocol`. Its typed `EngineActivityEvent` records carry
engine activity without JSON payloads. The host's `DtoMapper` converts them to
the existing wire `ActivityEvent` and data DTOs, preserving discriminators,
timestamps, camel-case fields, null omission, and protocol source generation.
MCP call-log data remains a host/protocol concern.

`Piston.Tests` combines tool/hosting, protocol, and MCP tests.
`Piston.Engine.Tests` retains `Piston.TestProcessHost` and
`Piston.ExecutionLeaseHolder` for process-tree cleanup and cross-process lease
coverage. `tests/fixtures/` holds the small solution the opt-in dogfood and stdio
MCP smoke tests copy. `samples/` holds one sample project per test framework,
outside `Piston.slnx`, for the packed-tool smoke tests that `build.cs` runs.

The CLI runs the daemon in a separate process; `piston daemon` hosts `DaemonHost`
in that process. `piston mcp` (`McpStdioHost`) instead runs an in-process engine
for one agent session, selecting the worktree from its working directory and
holding that worktree's ownership lock until the session ends.

Piston has no repository trust gate: both hosts start the orchestrator and the
startup run as soon as they own the worktree, relying on the agent host's folder
trust before `piston mcp` is launched (see [SECURITY.md](SECURITY.md)).

## Transports and clients

The daemon routes JSON-RPC requests and notifications over named pipes, stdio,
and WebSocket. The browser uses `/ws`. HTTP MCP is a separate, always-on agent
endpoint on port 5200, overridable with `--mcp-port` or `mcpPort` in `.piston.json`.
Its URL is the root, `http://localhost:5200`, not `/mcp`.

Implemented protocol operations include stop, force run, set filter, clear
results, state retrieval, and MCP call-log retrieval. `engine/start` is rejected
by the headless dispatcher because the solution is configured at launch.
Coverage requests return the solution's coverage summary, one file's line
coverage (optionally with its source), and LCOV or Cobertura exports.
`coverage/getCoveringTests` returns the tests the impact map records as executing
a file, with their evidence granularity and executed line ranges.
`coverage/getChangedLines` returns the verdicts for the changed lines of the git
changes (`base`, `baseRef`), as `get_changed_line_coverage` does (see
[MCP behavior and limitations](#mcp-behavior-and-limitations)): per file, line
ranges per verdict, unknown ranges per reason, partial-branch lines and up to 20
failing tests. File detail is bounded to half the message size limit: files
past it give only their totals (`detailOmitted`), then are counted in
`filesOmitted`, with a warning. The overall totals always count every changed line.
`coverage/getChangeDiff` (`base`, `baseRef`, `context` of 1 to 20 lines, default 3)
returns the same changes as unified-diff hunks for the dashboard's Changes view:
every changed file, including deleted, binary and non-code files, each line with
its old and new numbers, and each added code line with its verdict, unknown
reason, hit count and branches. The hunks and the verdicts come from one
`git diff`, so they agree. It is bounded the same way: past half the message
size limit a file keeps only its totals (`hunksOmitted`), then files are
counted in `filesOmitted`. `coverage/getCoveringTests` gives each test's latest
`outcome` (`passed`, `failed`, `skipped` or `noResult`).
`source/get` returns a source file's lines for the dashboard's stack-trace view;
it refuses paths that resolve (following symlinks) outside the solution
directory, files over 1 MB and binary files.
Clients receive state, test progress, build errors, and activity notifications.
`machine/getOverview` reads machine-wide worktree owners for the dashboard. The dashboard presents current test/build state,
run history and comparison, aggregate coverage with covering tests, a coverage-aware diff of the changes, activity,
MCP call history and, in standalone browsers, a Machine tab for the workspace overview.

See [README.md](README.md) for executable commands and the actual configuration
shape. The daemon's `--stdio` JSON-RPC transport is not MCP; the stdio MCP server
is the separate `piston mcp` command.

## Native Copilot canvas and dashboard hosting

The installable `piston-dashboard` extension renders the existing `Piston.Web`
dashboard, not a second UI. Its source lives in
`src/Piston/Integration/Assets/canvas/`. `DashboardHost` shares static
file serving, CSP, request guards and WebSocket routing between `DaemonHost` and
`McpStdioHost`. The latter opts in with `--dashboard` or `.piston.json`'s
`dashboard: true`, binding `127.0.0.1:0` and publishing the assigned address.
Default stdio sessions continue to open no web ports.

**Decision:** expose an opt-in loopback web endpoint in the existing stdio
owner, rather than attaching that session to a daemon. This preserves one engine
per owning process, stdio lifetime/availability behavior and exclusive worktree
ownership. No second owner is launched for a canvas.

The ownership sidecar carries an optional `dashboardUrl`, atomically replaced
without changing the ownership lock or acquisition timestamp. `piston dashboard
--json` discovers a live lock for the canonical current worktree and returns an
explicit connected/disconnected/disabled/error state. Records without an endpoint
remain compatible. Unheld locks and non-loopback URLs are not attachment targets.
The read-only `/api/dashboard` endpoint reports the owner's worktree, PID and
acquisition timestamp; the extension checks them before using the endpoint.

The extension keeps a small loopback connection shell independent of the engine.
It proxies HTTP assets and WebSockets to only that verified owner, validates its
own Host/Origin, and translates same-origin headers only after validation.
It does not accept a caller-supplied upstream URL or disable the upstream guards.
The shell forwards documented canvas theme tokens into the same-origin dashboard.
Standalone theme storage remains separate from the canvas's host-following mode.
The existing `pistonCanvas=1` query marker also scopes navigation before the first
render: only Tests, Coverage, Queue, Runs and Timeline are offered. Machine deep links
fall back to Tests, and the Machine component is never mounted or polled in the
canvas. Standalone dashboards retain Machine and its cross-dashboard links.
This is a presentation boundary, not API authorization.

The shell inspects periodically and on refresh, shows actionable disconnected
states even when the engine was absent at first load, and replaces the embedded
document when ownership changes. Rehydration resolves the active worktree again;
instance IDs identify panels, not durable engine state. Closing a panel tears
down its server/connections, not the engine. Open, refresh and reconnect issue no
run commands. Only explicit `run`/`run_failed` actions or existing dashboard
controls request tests; failed-test selection is shared in `RunTestsCommand`.
Execution controls are inert while the shared dashboard is disconnected.

The packed tool embeds a copy of the extension (without its tests) and the
`piston` skill in `Piston.dll`. It installs them only on request:
`piston init copilot --write` writes them under `$COPILOT_HOME` (or the current
repository with `--scope repo`). An existing file whose content differs is kept
unless `--force` is given. The extension requires a runtime with extension canvas
support and a canvas-capable `piston` on PATH. The SDK canvas API is experimental.

## Engine pipeline

```text
Startup or manual run ------> Full-run analysis
Debounced file changes -----> Impact analysis
                                     |
                                     v
                               dotnet build
                                     |
                              successful build
                                     |
                                     v
                         bounded dotnet test processes
                                     |
                                     v
                       merge results / process coverage
                                     |
                                     v
                              Watching phase
```

Startup initializes the solution graph and, when coverage is enabled, the SQLite
coverage store, starts watching, and triggers an initial build/test run. The
pipeline awaits graph initialization before choosing per-project test targets. Startup graph
loading is visible as bulk `LoadGraph` control work. Cancelling it cancels that run;
the next run retries graph loading.
The orchestrator carries each run through analysis, build, test, retry and publication
stages using a per-run context. Test-phase progress is tracked separately and disposed
when the pipeline ends.
`PistonState` publishes versioned snapshots; the dashboard maps one captured snapshot
per notification. A terminal run's record and phase are published together; successful
test publication also includes the test tree, timings and project coverage in that
snapshot. Concurrent runs retain individual progress views; the newest active run is
the focus, while running project overlays are combined. Late completions cannot overwrite
newer results for the same tests or newer complete project results. Recent records are ordered by request sequence even if completions arrive
out of order. Engine and orchestrator state writes update the versioned snapshot
atomically via `UpdateSnapshot`. Reset advances the scheduler epoch and
supersedes its existing work. With coordinated build and test services it fences old progress
and results, clears state without waiting for old test processes, and waits only for graph
and storage operations that could otherwise overlap the clear. Output claims prevent the
replacement build from starting until older processes release those outputs. Uncoordinated
services retain the serialized fallback. The replacement full run has a cancellable bulk
queue coordinator; equivalent full requests can attach to it. During graph reload, monitoring broadens
to the solution directory; a change observed during loading causes another reload. Full
run requests attach to the reset run. Selected requests wait as interactive queue items
for the graph and a compatible build, and can then overlap its tests; they can be cancelled
or reordered. Identical pending selections received
during the same barrier share a request, and a later reset supersedes them. A second reset during the
barrier is ignored. The reset graph reload is visible
as interactive `LoadGraph` control work; cancelling it aborts the reset and its deferred requests.

The watcher batches changes to every source-fingerprint input (`SourceInputScope`).
Until the solution graph is evaluated, that is any file under the solution directory
except build outputs and directories such as `.git` and `node_modules`. Afterwards
the impact analyzer publishes a project scope: the solution file, project directories
(minus git-ignored files), build-configuration files on the way to them and every
evaluated build input. The watcher then stops watching other directories, so files
tests write elsewhere cannot trigger runs. Both scopes include the nearest ancestor
`global.json`, `Directory.Build.*`, `Directory.Packages.props` and `NuGet.config`.
Watcher callbacks never throw; a watcher failing because its directory was deleted
is dropped rather than latched as a monitoring error. Changes to `.sln`, `.slnx`, `.slnf`,
`.csproj`, `.props` or `.targets` refresh the solution graph; solution, `.props`
and `.targets` changes trigger a full run.

When build and test services share the scheduler's output barrier, an interactive
selection may overlap an existing run after a full build has completed, provided
its input fingerprint and generation still match and no changes are pending.
Selections needing a build wait for active pipelines; uncoordinated services retain
the legacy foreground semaphore. Once startup's project scope has completed, a file-change
run may analyze while established coordinated runs are still testing. Its interactive build
waits for the workspace output barrier and reserves it ahead of later bulk readers, so it
cannot overwrite outputs still in use. File changes enter the interactive scheduler lane,
including when the engine is idle; a change during
an uncoordinated or earlier pipeline stage cancels that pipeline. A cancelled run's
changed files are not lost: the orchestrator
keeps every changed file pending until a `Completed` run has analysed it, or a full
run that started after the change has completed. A file-change run analyses its own
batch plus the pending files, and records the union as `TestRunRecord.ChangedFiles`.
Explicit queued demand waits for an already queued file-change run before admission;
pausing releases that wait so manual requests can still run while automatic work is held.
Until startup's project scope has completed, a file-change run also includes unfinished
startup projects. Completed projects with known unchanged inputs are retained; projects
without known inputs are rerun, and global or unknown changes use a full-run fallback.
Cancelled, faulted, build-failed and incomplete runs leave their files pending.
Independent worktrees can build and run tests concurrently.
Build/test subprocesses are terminated on cancellation. This is not a guarantee
that partial or previously displayed results reflect the newest source. Selective
runs retain results from untouched suites, so consumers must distinguish current
run results from preserved state.

Build failure prevents test execution and puts the engine in `Error`. Successful
pipeline completion returns to `Watching`, including when tests fail; individual
test statuses and runner errors must be inspected as well as the engine phase.

## Impact analysis

### Project-level selection (implemented)

`ImpactAnalyzer` first uses directory walking to find an owning `.csproj`, with
the in-memory MSBuild solution graph as another ownership lookup. A test-project
source change selects that test project. A production-project change follows
transitive dependents and selects affected test projects.

Unknown ownership, unavailable graph data, a project file that no longer exists,
and broad build-input changes can
fall back to a full run. Project/build-input changes can require graph
reinitialization. The graph is held in memory; there is no implemented
`.piston/project-graph.json` cache or persisted graph recovery.

### Changed-line selection (implemented)

With coverage enabled, Tier 3 selects tests from the **impact map**
(`IImpactMapStore`, implemented by `SqliteCoverageStore`). Each recorded *unit*
belongs to a test project, has a granularity (`run`, `class` or `test`) and lists
the tests it measured and, per source file, the line spans those tests executed
plus a content-addressed snapshot of the file as measured. It also stores
per-line branch counts for each unit. Cobertura provides counts such as
`1/2` outcomes on a line, but does not identify which outcome was taken; these
counts are not additive across tests.

- **Recording.** After a coverage run, the orchestrator records one `run` unit per
  test project from that project's reports. A full run in which all the project's
  tests ran cleanly replaces the unit; other runs merge it by C# member identity.
  Each executed member is keyed by its containing namespace/type, signature and
  token hash. Earlier spans are carried forward only through unchanged members;
  evidence that cannot be validated becomes file-level rather than being shifted
  by an unvalidated line diff. Branch counts are carried forward only on
  unambiguously mapped lines in unchanged members. The nullable SQLite `branches`
  column is added to existing member-aware databases without invalidating selection:
  null means unknown, and an empty value means measured with no branch lines.
  Zero-hit branch observations do not make a test an executor of a file: rows
  without executed spans are excluded from selection, invalidation and executor
  lookup. Ambiguous line splits or joins discard old branch counts.
- **In-process shadow attribution and fallback.** On supported modern `.NET` targets
  with Portable PDBs, `ShadowCoverageStager` stages each compiled test output directory
  into a sibling `.piston-cov-<leaf>-<slot>` directory (preserving `AppContext.BaseDirectory`
  parent-walk depth while leaving `bin/` untouched), rewrites solution-owned assemblies
  via `AssemblyCoverageInstrumenter` (`Mono.Cecil`, cached by MVID under `.piston/instrumented-cache/`),
  and injects `Piston.CoverageRuntime.dll` into the shadow `.deps.json`. One normal parallel
  test run (MTP `--server` without `--coverage` relaunches, or `dotnet vstest <shadow.dll>`)
  emits `.pistoncov` binary hit bitmaps paired with static `ModuleCoverageManifest`s
  (`ShadowCoverageBundle`), recording aggregate line/branch coverage, the project's
  conservative `run` unit, and finer `test` (`"impactBackfill": "test"` default) or `class`
  units in a single SQLite commit — without spawning $O(N)$ idle backfill runs. Non-instrumentable
  targets (for example `.NET Framework` assemblies or Windows PDBs) fall back automatically
  to run-level collector coverage (`--coverage` / `XPlat Code Coverage`) without triggering
  $O(N)$ backfill. The orchestrator retains `ImpactBackfill` invalidation (`InvalidateOutdatedAsync`)
  so changed or unexecuted test identities invalidate stale finer units before new results
  are published, and retains the background `BackfillAsync` machinery for explicit/embedded
  configurations.
- **Selection.** `SelectTests` compares member keys and body hashes against each
  unit's snapshot. A changed or removed executed member selects its tests and
  includes the member identity and recorded branch counts in its `TestSelectionReason`; edits outside
  recorded members conservatively select every test that executed the file.
  Current finer evidence about a test overrides coarser evidence. A line insertion
  that leaves member identities and bodies unchanged remaps its spans without
  dirtying the class/test units. Analyzing a change dirties units when their
  executed member or non-member syntax changes, or declarations are added or
  removed: even unchanged callers can bind differently after an overload is added.
  Branch counts enrich reasons only and do not alter selection.
- **Abstaining.** Missing or untrustworthy coverage for any affected test project,
  a changed test file, a changed file with no recording, or more
  than `ImpactAnalysisResult.MaxFilteredTests` (100) selected tests falls back to
  project selection, and the run records why (`SelectionExplanation`). Without an
  impact-map hit, the older file-level path (`coverage_set_*`) may still narrow by
  whole files.

This is a heuristic: code reached by reflection, static state or data files can
affect a test without appearing in its spans, and a full or forced run remains
authoritative. The changed-line coverage report includes aggregate branch totals
and, when current impact-map evidence exists, per-unit taken/total counts for each
changed branch line, identified by test name and solution-relative project path.
It does not claim an outcome identity, and users should not
sum the per-unit counts as an aggregate. Selective runs filter by method, so a
merge that completed without a crash or runner error also removes recorded cases
of the methods it ran that no longer exist (theory display names that change
between runs).

### Test-level backfill measurement

On 2026-10-25, a Release daemon on Linux/Nix ran `Piston.slnx` with test-level
backfill and `parallelism=1`. The initial run reported 1,335 tests: 837 in
`Piston.Engine.Tests` (35 failed) and 498 in `Piston.Tests` (all passed). The
backfill planned 993 test units and took 3,478.3 seconds (about 58 minutes).
991 test units were stored; two were skipped because not every planned test ran
in the filtered execution. The initial failures were in verification-input
assertions and orchestrator graph-refresh timeouts.

The resulting impact-map payload was approximately 13,898,341 bytes: 138,020
span bytes, 12,743,700 branch bytes and 1,016,621 snapshot bytes. The physical
`.piston/piston.db` file was 123,924,480 bytes (about 118.1 MiB), including
ordinary line-coverage data. These timings and sizes are a single-worktree
measurement, not a general performance guarantee.

## Builds and execution

Builds use standard `dotnet build`. Full runs target the original solution and
allow restore. The selective build target set is the union of affected
non-test projects and affected test projects. A test-only edit targets that test
project, rather than accidentally building the whole solution.

For solution-member targets, Piston issues one
`dotnet build <temporary-filter>.slnf`, with restore enabled. The filter is written
outside the watched tree and removed afterwards. MSBuild handles parallel
scheduling and ProjectReferences; Piston does not launch independent concurrent
build commands. This refreshes referenced libraries in the affected test outputs
before `--no-build` test execution, while retaining the real solution's
`SolutionDir` and `SolutionPath`.

The filter uses the user's `.sln` or `.slnx` as its base. For a user `.slnf`, it
resolves the underlying solution and respects membership in the user's filter.
Non-member targets reached through ProjectReferences, or an unreadable/unsupported
solution path, fall back to sequential per-project
`dotnet build <project> --no-restore`. This fallback is not a restore guarantee.

A selective run with no affected test projects builds only and skips tests.
Startup/manual runs and full-run fallbacks use the original solution, then all
test projects available from the graph. Selective result merging uses
test FQN rather than timestamp-dependent TRX suite names, avoiding stale
duplicates from that merge path.

Both execution backends start a new process per test project and run (unless
warm hosts are enabled for MTP), each under `Piston.ProcessHost`:

| Backend | Current mechanism |
|---|---|
| VSTest | `dotnet test` on the project/solution target, `--no-build`, normal verbosity, TRX results. The `PistonLive` data collector streams per-test start/end events; stdout is parsed for progress as well. TRX standard output and standard error are retained separately, and per-test result files are copied before the temporary results directory is removed. |
| Microsoft.Testing.Platform (MTP) | Runs the built test app in MTP server mode (JSON-RPC), which reports each test as it starts and finishes. Test identities combine the test class and display name; data-driven cases (whose `location.method` declares parameters) also carry ` #` and the first 8 hex digits of the SHA-256 of their node UID, because distinct cases can share a display name. Such identities are only as stable as the adapter's UIDs, and the `dotnet test` fallback reports them without the suffix. Standard output, standard error and attachment metadata are mapped from test nodes. Falls back to `dotnet test --project <csproj> --no-build` with stdout parsing when the app is not found or server mode fails; the parser separates output streams and associates the detailed-output attachment summary with matching tests. Coverage runs stay in server mode: the coverage extension's test host controller connects first as a passive node (`multipleConnectionProvider`) and the test host it relaunches connects next and serves the run. The fallback needs the MTP runner configured in the solution's `global.json`. |

Test attachments are copied into `.piston/artifacts/<runId>/` with limits of 16 MiB
per file, 32 retained files per test and 256 MiB per run. The store resolves
downloads only through retained result metadata and checks the path beneath the
solution's artifact directory; unreferenced run directories and files are pruned
after restoration and run completion.
Runners return their owned temporary directories with project results; cleanup
uses that ownership metadata rather than inferring directories from report paths.

See the [MTP server-mode investigation](docs/mtp-server-mode.md) for identity and coverage findings.

When the graph identifies an MTP output path, the composite strategy selects
MTP; otherwise it selects VSTest. `Auto` and the currently named `Process` mode
both use this routing. `InProcess` is accepted as a configuration enum value but
throws `NotSupportedException` during engine construction. There is no implemented
in-process MTP execution mode.

With `warmTestHosts`, `MtpWarmHostPool` keeps one MTP server-mode host per
test app alive: `MtpServerSession.Connection` initializes once and then serves
any number of `testing/discoverTests` and `testing/runTests` requests, one at a
time. The pool replaces a host when a fingerprint of its output directory (file
names, sizes and write times) changes, when it has exited, and after a failed,
timed-out or cancelled request. A request for a busy host, and a retry after a
reused host fails before reporting a test, run in a cold process. Coverage runs
use `dotnet test` and never a warm host. The engine disposes the pool on
shutdown, sending `exit` before killing.

The engine schedules impact analysis, builds, test-project execution and discovery as work items. Normal
worker capacity defaults to `Math.Max(1, Environment.ProcessorCount / 2)`;
`expressSlots` adds interactive-only capacity (one by default), which interactive work uses before
shared workers. When foreground work is idle, `backfillParallelism` (default `Math.Max(1, Environment.ProcessorCount - 1)`)
adds background-only worker slots that are immediately vacated and preempted when any foreground work arrives.
Running work is reassigned between available slots as demand changes without
interrupting its executor. Analysis and machine-wide
test-resource waits do not occupy a worker. Builds claim a workspace-wide output barrier
exclusively; scheduled discovery and test execution claim it shared, so a waiting build
also prevents lower-priority readers from starting. Foreground test executions claim their
canonical project identity exclusively (`ResourceMode.Exclusive`), while dynamic MTP backfill
units on Windows claim `TestExecution` with `ResourceMode.AlternateShared` so multiple backfill
units for the same project can run concurrently with isolated result directories while still
mutually excluding foreground test executions of that project. `BackfillInstrumentation` classifies
each project as `Dynamic` (Windows MTP without static-instrumentation overrides in `testconfig.json`),
`Static` (serialized per output group, collapsing on shared physical identity or hardlinks without
blocking dynamic projects), or `Unknown` (serialized against other projects via an `UnknownBackfillOutputs`
barrier). Backfill submits every planned mapping unit to the scheduler; the scheduler enforces
the backfill concurrency limit without counting machine-resource waits. Completed backfill units
parse Cobertura XML and C# member outlines (`SourceMembers.ParseCached`) in parallel outside the
coverage lock and coalesce their SQLite writes through `BackfillCommitBatcher`, pruning unused
snapshots once per batch.
An explicit full-run request can attach to an already-running startup run when its source stamp,
generation and filter match and no file changes are pending. A full-scope affected request can
also attach to a matching unfiltered startup or forced full run. An interactive attachment promotes
the coordinator's build, discovery, test, retry and publication work; withdrawing it restores
the highest priority still requested. Cancelling that affected request or its wait withdraws its demand
without cancelling the original run.
When a current full build is available, verification can share an active unfiltered project
execution and compose its result with current evidence from other projects. Cancelling verification
withdraws its demand without cancelling an execution still needed by another run. A filtered project
run cannot supply complete project evidence, but its skipped build does not invalidate a previously
verified full build.
Unknown or unsafe outputs still
force a serial pass. Result publication is scheduled as control work under an exclusive
coverage-store claim. When build and test services share the scheduler's output barrier,
backfill measurements no longer hold the pipeline lock; a new build waits for measurements
to release their output claims, but can proceed while completed measurements publish.
The run lock remains for uncoordinated foreground services and the unscheduled backfill
fallback; startup and reset graph loading are scheduled.
Startup and file-change admissions are automatic scheduler work. With coordinated services,
pause holds their builds, discovery, test projects and retries individually; completed projects are
retained and only interrupted work is requeued. The coordinator stays alive, and explicit
requests can promote shared work or run independently while paused. The uncoordinated fallback
requeues an interrupted pipeline. Interrupted file changes coalesce with later changes, and
the idle coverage backfill also pauses. Held work can be cancelled or run next; on resume the
scheduler admits it as output constraints allow. A full run that already covered queued
startup or file-change work removes the redundant demand.
Shutdown also waits for cancelled, not-yet-started automatic admissions to publish their
terminal run records; failures from those admissions are logged rather than escaping a drain.
Within a test run, discovery and test projects with previously failing tests are submitted
first; results remain in the requested project order. Scheduled test items carry their run origin and
retry attempt for queue inspection. Planning, build and publication items carry the run's
captured solution fingerprint and change generation; discovery, test and retry items carry
their project's closure fingerprint and generation when known, as do coverage-mapping items.
The scheduler rejects a completed source-work item whose recorded inputs changed, even when
invalidation was deferred while it was running.
Equivalent discovery requests with the same project, filter and known inputs share one
item; an explicit requester promotes it, and withdrawing one requester does not cancel
work still needed by another. Each requester receives live discovery snapshots; a later
requester receives the latest snapshot when its inputs are still current. Callback failures
are isolated to their requester. Its lane and pause behavior follow the remaining requesters;
queue cancellation cancels the shared item for everyone.
Equivalent initial test-project executions also share an item when their project, filter,
coverage mode, discovery mode and input stamp match. Interactive demand promotes the
shared item; each requester receives progress and its own completion, and cancelling a
request does not cancel other requesters. Temporary reports and attachments remain
available until every requester has finished consuming them. Different selections or
coverage modes remain separate and use the exclusive project execution claim.
These are before-work stamps, not proof the inputs are still current. A scheduled discovery, test
or coverage-mapping item with a known stamp rechecks its fingerprint before execution
and before accepting the result; discovery also checks before streaming partial results.
Changed or unreadable inputs supersede that item.
The scheduler also records source-change generations and supersedes affected discovery,
test and mapping items, including stale late submissions. During pause or reset it records
changes without immediately superseding live items. Project, solution and build
configuration changes or changes of unknown ownership invalidate all source work.
Unstamped work with a known generation is conservatively superseded by any later change.
Full-run requests with the same captured
solution inputs share a queued request, or an active full pipeline once its input stamp
and test filter are known to match. Identical selected-test requests also share queued or
active work when their inputs and actual test scope match; interactive requests share their
result and cancellation, while attached selective affected requests have independent
cancellation. Full-scope affected runs, reset replacement runs, and verification can also
share matching active or queued unfiltered work. If a scheduled project is cancelled
or superseded, its partial results and coverage
are discarded, its outcome is `Cancelled` or `Superseded`, and the run is incomplete; results from unaffected projects
remain available. Before coverage and result publication, completed projects with known input
closures are rechecked against their fingerprints and change history; a project changed after
it finished is also superseded, even if its source was subsequently restored. Once a
coordinated foreground build has finished, a file change supersedes only affected scheduled
source work and can plan its coalesced interactive follow-up while unaffected projects continue.
During startup this requires verified graph input coverage and complete, unfiltered project-input
stamps; otherwise the follow-up waits for the startup scope. Its build still waits for the
workspace output barrier. Changes during earlier stages still cancel the pipeline as a whole.
Completed projects with unknown closures are conservatively superseded when inputs changed or
the captured inputs can no longer be read. Changes queued while scheduling is paused are
rechecked on resume. The follow-up reanalyses pending changes and any unfinished startup
projects not already covered by a newer current run.
Live test progress is published only while its run owns the active overlay, so a late
callback or cleanup from an older run cannot overwrite a newer run's progress.
Cancelling discovery or an individual retry also leaves the run incomplete without
discarding test results already obtained or cancelling unrelated project work.
Coverage mapping can run in parallel across isolated outputs, but all scheduled test and
discovery work waits until in-place instrumentation has been removed, including when a
targeted run reuses an existing build.
`processRecycleAfter` is accepted for compatibility but is ignored.
There is no per-test or per-class process-isolation option. Test-framework
parallelism inside each process is separate from Piston's project concurrency.

Slow tests are timed from live progress: a test is timed from the first snapshot
that reports it `Running`. The orchestrator checks running tests every second,
publishes the longest one in the state snapshot (`LongestRunningTest`) and, past
`hangThreshold`, flags it as possibly hanging, logs it once and records it in the
run's `PossiblyHangingTests`. `TestTimeoutPolicy` supplies the threshold: the
configured `hangThreshold`, else half the test timeout. The test timeout comes
from the user settings (`tests.timeoutSeconds`, 1 minute by default) and is
re-read when each run's test phase starts. `PistonEngine` always wraps the
execution strategy in `TimeoutTestExecutionStrategy`, which reads the timeout
for each project's run. Past the limit, or on `StopTest` (the running project
row's **Stop project run** action, `engine/stopTest`, the `stop_test` MCP tool), it captures hang
diagnostics and then cancels a linked token for that project only.
`OwnedProcessScope` (an `AsyncLocal`) records the processes started for the
run, including a reused warm host. `ClrMdHangDiagnostics` inspects .NET
processes in their job object or process group: it reads managed stacks with
ClrMD, picks the stacks that reference the hung test's class, and writes a
heap dump of the process running it through the diagnostics IPC channel. Both
are staged in `.piston/hang-diagnostics` and become attachments that
`TestArtifactStore` moves into the run's artifacts, keeping the newest three
dumps. Without a running test there is nothing to diagnose, and the run is
cancelled anyway when capture takes over 60 s or fails. The runners kill the
process and return an
empty result, and the decorator rebuilds the result from the last live
snapshot: the slow test `Failed` with a timed-out (or stopped) message and the
relevant stacks as its stack trace, other `Running` tests `NotRun`. The
project's outcome is `TimedOut`, which makes the run `Incomplete`; its coverage
counts as unmeasured.

## Worktree ownership and test resources

`src/Piston.Engine/Execution` coordinates daemon processes of one OS user through
OS file locks in a per-user directory (`ExecutionCoordinationDirectory`):
`$PISTON_EXECUTION_DIRECTORY` (absolute), or `Piston/execution` under
LocalApplicationData. State lives in `v1/` (`owners/`, `resource-queue/`,
`resource-leases/` and `resources.lock`). On Unix,
.NET implements `FileShare.None` with `flock(LOCK_EX|LOCK_NB)` per open file
description. On Windows it uses share modes. Either way the OS drops the lock
when the process exits or is killed, which is how stale owners are recovered. No
PID liveness checks or heartbeats are involved. `EnsureReady` creates the
directories, tightens existing Unix directories to mode 0700, and opens a probe file twice. If the second open
does not conflict (`DOTNET_SYSTEM_IO_DISABLEFILELOCKING`), it throws instead of
continuing without enforcement.

**Ownership** is separate from the orchestrator's per-daemon run semaphore.
`PistonEngine.StartAsync` rejects an obsolete `budget.json`, then takes
`WorktreeOwnership`. That is an exclusive lock on
`owners/<sha256(canonical worktree)>.lock`, plus a JSON sidecar with PID, solution,
worktree, acquisition time, host kind and (for daemons) local dashboard URL used in
conflict messages and the machine overview. Dashboard URLs are accepted only when
they use HTTP on localhost or a loopback address with no path, query or credentials.
The canonical worktree is
the solution path with symlinks resolved, walked up to the first `.git` directory
or file, including solution-file symlinks. Without one, it is the solution directory.
Windows paths are case-folded; macOS uses `F_GETPATH` to preserve actual directory
spelling on both case-sensitive and case-insensitive volumes. A conflict raises `WorktreeOwnershipConflictException`. The CLI
prints it and exits 1, and the launcher reports the daemon's early exit instead of
waiting for its pipe. Engine disposal cancels and drains every tracked pipeline before
disposing shared services and releasing ownership. Both `DisposeAsync` and synchronous
`Dispose` wait for this drain. The OS releases ownership on crash.
Lock files are never deleted, so a deleted-and-recreated file can never let two
holders coexist.

There is no machine-wide run admission, CPU/memory reservation, or container
capacity budget. The per-worktree scheduler bounds concurrent test processes,
while the OS schedules builds and tests across worktrees. A newer
trigger cancels its predecessor; disposal drains pipelines before releasing
ownership. Concurrent worktrees can therefore increase CPU and memory pressure.
Legacy `budget.json` and `.piston.json` `execution.memoryMb` settings cause an
actionable startup error. The files are not changed automatically. Old daemon
and MCP processes must be restarted: they continue enforcing their own budget
and do not account for new-version runs.

`MachineExecutionOverviewReader` reads live owners and automatically prunes stale
JSON sidecars without examining legacy admission files or inferring whether an owner is running. Pruning
holds the existing ownership lock continuously through deletion so it cannot delete a new
owner's details. Lock files remain, and malformed stale sidecars are removed too. The dashboard
polls `machine/getOverview` while the Machine tab is open; `piston status --all`
uses the same reader. Unreadable owner directories or locks produce a visible
error and unknown ownership, not an empty-success list. Pruning failures are also visible;
best-effort readers retain a stale record and log the failure. A released ownership lock
does not establish descendant liveness. Filesystem probes
distinguish missing directories from access and I/O failures.

**Test resources** (`MachineResourceCoordinator`, behind the internal
`ITestResourceGate`) schedule test projects, not runs. `TestResourceInference`
resolves a project's `TestResourceNeeds` from its direct package references
(`ImpactAnalyzer.GetTestProjectFacts`) and the ordered `testResources` rules:
container packages imply `UsesContainers` and, unless `isolation` is `none`, the
key `project:<repo label>-<sha256(repository)[..12]>/<path relative to the
worktree root>`, which is identical in every worktree of the repository (the
repository is the git common directory, or the worktree root outside git).
`TestResourceKey` normalises `port:`, `container:` and `resource:` keys.
`TestResourceResolver` combines all test projects' needs for a whole-solution
target. The scheduler acquires a project's external resources before a worker,
so a waiting project does not occupy a slot, and releases them before
`OnProjectCompleted`; discovery is not gated. A lease may be released and
reacquired if worker availability changes while it is being acquired.

The coordinator uses `v1/resource-queue/*.ticket`, `v1/resource-leases/*.lease`
and its own `resources.lock`. Entries are named `<seq>_<pid>_<guid>` and held
open exclusively. Because held files cannot be read by other processes, each has a
`<name>.json` sidecar (keys, containers, PID, worktree, project, times) written
before the entry is created and deleted after it is closed, both under the lock;
a held entry without a readable sidecar is ignored. On each 100 ms poll it deletes
unheld entries and orphan sidecars, then grants the ticket when no lease shares a
key and no earlier ticket shares a key. Container projects without exclusive keys
do not wait. Runs take all resources at once and conflicting
tickets are ordered by sequence, so there is no deadlock and no starvation.
Grants create the lease and release the ticket. Blockers (held or queued, with
PID, worktree and project) are reported through `TestRunCallbacks.OnProjectWaiting`
into `PistonState.ProjectResourceWaits` and `ProjectRunStatus.WaitingForResources`.
After the grant, declared `port:` keys are probed by binding a listener; a bound
port is a warning on `TestProjectResources`, not a failure.
`ResourceConflictScanner` matches failed projects' runner errors, failure
messages, output and log against port/container-name conflict signatures and
records `SuspectedResourceConflict` on the `TestRunProjectOutcome`.

Limits: a hung daemon can keep its resource lease; orphaned children of a crashed
daemon are not coordinated. Coordination is per OS user and needs a local
filesystem. CI runs the test suite on Linux and Windows, and the packed-tool
samples smoke on macOS as well.

## Coverage and persistence

Coverage is on by default, with startup-only config and CLI opt-outs. The dashboard
launcher uses config when starting an engine and does not change an existing one.
The VSTest path requests `XPlat Code Coverage`, so the target
test project needs a compatible collector (such as `coverlet.collector`). The MTP
path passes `--coverage --coverage-output-format cobertura` when each target's
test app includes `Microsoft.Testing.Extensions.CodeCoverage`, using server mode
when available. Multi-targeted MTP projects run their verified framework outputs
separately with isolated result directories, retaining framework-qualified results.
Unknown or mixed multi-target availability skips coverage without preventing tests
from running. Both produce Cobertura XML, which
`CoverageProcessor` parses and merges across reports, dropping files outside the
watched solution sources, including build outputs. Tests still run when a collector is unavailable. The engine
tracks each project's measurement outcome and run provenance in memory, reports
missing or invalid data, and treats restored outcomes as unknown until remeasured.
Storage errors are reported without preventing test execution.

When enabled, `SqliteCoverageStore` creates `<solution-directory>/.piston/piston.db`
and uses WAL mode. Its tables are:

| Table | Stored data |
|---|---|
| `coverage_files` | Per-file line/branch totals, module, content and snapshot hashes, stale and partial flags. |
| `coverage_lines` | Per-line hits and branch counts: the merged report. |
| `coverage_sets` | One row per file-level attribution set: run ID and granularity (always `run`). |
| `coverage_set_tests` | The tests credited with a set. |
| `coverage_set_lines` | The lines a set covers, with stale flag. |
| `coverage_summary` | File path, last run ID, last-updated timestamp. |
| `impact_units` | One row per impact unit: test project, granularity, unit key, run ID, dirty flag, framework-qualified result identities. |
| `impact_unit_tests` | The tests a unit measured. |
| `impact_unit_files` | Per unit and file: executed member keys, fallback spans and the snapshot they were measured against. |
| `impact_snapshots` | Deduplicated file content by hash, shared by the report and impact map. |

The report tables answer the dashboard, `get_coverage`, changed-line coverage and
exports. A full, unfiltered run replaces them only when every test project produced
valid coverage. An incomplete or selective run merges its hits
into files whose source is unchanged, or remaps earlier hits through unchanged
C# members when source has moved, provided non-member syntax is unchanged. Only
one-to-one line mappings preserve counts; ambiguous split or joined lines remain
stale until remeasured. Hits from edited members are dropped. Unvalidated
current lines are returned as stale ranges; changed-line coverage can still report
lines whose member identity and body are unchanged. Exports continue to omit stale
files.

The set tables hold coarse file-level attribution: each project's covered lines are credited to its own tests, including skipped tests for conservative selection. Tests that share one
line list share one set, so a run stores its covered lines once rather than once
per test. Processing replaces old associations for files present in new coverage
data and prunes sets left without lines. Hit counts are association values, not
independently measured per-test execution counts. Databases from older versions
held a per-test `coverage_map` table; it is dropped on startup and refilled by the
next coverage run. A schema-version change drops these derived coverage caches;
the next coverage run and idle backfill rebuild them. The store serializes access
from the orchestrator and impact analyzer, opening its unpooled connection only
for each operation so an idle worktree can be removed. After initialization it
opens the existing database without recreating one that has been removed.

Foreground report, impact and test-attribution writes commit in one transaction.
When the solution changes, reports from unaffected completed projects can still
commit as a partial update if every contributing project's closure and watcher
history remain current. Otherwise the commit is rejected if the captured source
fingerprint, watcher generation, or a known completed project's closure has
changed, or the run was cancelled.
Backfill impact measurements use the same transactional guard against their build
baseline and, when available, their project's captured closure. Changes observed after
a commit are handled by the normal invalidation and subsequent run.

Clearing results deletes every coverage table's rows transactionally using a
separate connection, including when collection is currently disabled. No database
is created just to clear results. The storage boundary is the solution directory:
solutions in the same directory share this database and its reset scope; other
solution directories are unaffected.
Within an engine, coverage processing and its availability-state publication
are serialized with clearing, so a cleared commit cannot later publish a stale
coverage indicator.

The engine keeps most controller state in memory. Coverage run
IDs are seeded from the database, but they do not constitute test-run history.

Run history (`RunHistoryStore`) is the durable test-result record. It is a JSON
file outside the checkout, resolved by `HistoryLocation` as
`<base>/<repository>-<hash>/<worktree>-<hash>/<solution>.history.json`. The
repository is the git common directory, so linked worktrees share a folder but not
a file. `<base>` is `PISTON_HISTORY_DIRECTORY` or `Piston/history` under local
application data; a location inside the worktree is refused, because its writes
would change the source fingerprint. The engine opens it after acquiring worktree
ownership and holds an exclusive `.lock`; a second opener is read-only and never
saves. `CompleteRun` records every finished run with passed, failed or skipped
tests, classifies each failure against the earlier entries (`New`,
`PreExisting`, `Flaky` or `Unknown`) and attaches the result to the
`TestRunRecord` as `FailureClassifications`. A test is flaky only when it passed
and failed on the same `SourceAfter` fingerprint, and only `Current` runs record a
fingerprint. Outcomes on that fingerprint recorded by other worktrees of the
repository count too: `SiblingHistories` reads the sibling history files in the
repository folder (read-only, shared, cached by write time) outside the store's
lock. A test that both passed and failed across in-run retries is flaky even
without a fingerprint, since every attempt used the same build. Each flaky
classification carries `FlakinessEvidence` (counts, source, retry outcomes, other
worktrees and the newest outcomes). With `retryFailures` set, the orchestrator
re-runs a run's failed tests (`PistonOrchestrator.Retries.cs`) after test
execution and before coverage processing and the post-run fingerprint, filtered
to those tests and without coverage. Retry coordination is visible as cancellable
control work; cancelling it cancels the run. Retry groups are submitted together as
test-project work and share scheduler workers and resource gates. `RetryPolicy`
plans and assesses attempts independently of execution and state publication.
Each project's next
attempt is queued as soon as its previous one finishes, without waiting for other projects;
cancelled or superseded retry work leaves its project and run incomplete without cancelling
other projects' retries. The final attempt is the result and the
earlier ones are `TestResult.Attempts`. The store writes one entry per attempt,
and per-test entry limits count attempts. Saves are debounced and atomic (temp file then rename); each test
keeps 20 entries, the file keeps 50 runs with per-test results and clipped errors,
and tests unseen for 30 days are pruned. The file stores each project and test
name once and runs in columns. A history failure is logged and never fails a run.
`clear_results` does not clear history. The dashboard reads the kept runs with
`history/getRuns` and `history/getRun`, and compares two runs in the browser
(`RunComparison`). `history/getTestMarks` gives each test whose latest recorded
result failed its classification (`GetLatestFailures`) plus the flaky tests, for
the Tests tab's badges and filters; `history/getTestHistory` gives one test's
entries for its history strip.

The latest aggregate test tree, last terminal run record, build result and run
timings are also persisted to `.piston/<solution>.results.json` by
`SavedResultsStore`. Saves are debounced and atomically replaced. Saved test
output and errors are clipped, build diagnostics are capped, and run logs,
`RecentRuns` history and the project graph are not included. The
`persistResults` setting defaults to true. On startup, the saved suites and last
run are restored with `Restored = true` and `Freshness = Unknown`; consumers
must not treat them as verified. A later selective run can leave untouched suites
marked restored, while a full startup run replaces them. A changed engine
informational version, unsupported file format, different solution path or
corrupt file is diagnosed and ignored without blocking startup. `clear_results`
deletes the saved result file even when persistence is disabled.

There is no run-metadata table, preferences table, or graph cache. Coverage persistence alone is not full
controller-state recovery. `.piston.json` is the actual optional configuration
file; `.piston/config.json` and a user-global configuration hierarchy are not
implemented. The engine also writes a diagnostic log under `.piston`.

`DiagnosticLog` buffers entries until the engine owns the worktree, then writes
`.piston/diagnostics.log` (truncated on open). When `PISTON_LOG_DIRECTORY` (or
`PistonOptions.LogDirectory`) is set, it also opens a `CentralDiagnosticLog` at the
`DiagnosticLogLocation` `<base>/<repository>-<hash>/<worktree>-<hash>/`, reusing
`HistoryLocation`'s folders: a per-process `<yyyyMMddTHHmmssfffZ>-<pid>.log` with full
UTC timestamps and a `.events.jsonl` of `DiagnosticEvent`s. Components record
problems with `DiagnosticLog.Event`, which writes the message to both logs and the
event to the JSON-lines file; `CompleteRun` derives a finished run's events with
`RunProblemEvents`. Opening prunes this feature's files by age and total size
(`RetentionLimits`) and refuses a directory inside the worktree. Central
diagnostics are off by default and never fail the engine.

CLI solution resolution uses an explicit argument first, then `solution` from
the current directory's `.piston.json` (relative to that config), then unique
solution discovery in the current directory. The selecting config is retained
when it points to a solution elsewhere; web auto-start forwards that config
directory to its daemon through an internal CLI option. With an explicit argument, config is
loaded from the explicit solution's directory instead. Invalid config or a
missing/invalid configured solution is reported rather than silently falling
back. Config is read as a JSON stream so hidden `.piston.json` files are not
excluded by a physical file provider.

## MCP behavior and limitations

The same tools are served over stdio (`piston mcp`) and the daemon's HTTP endpoint.
Test tools (`TestTools`): `verify`, `run_tests`, `get_test_run`, `get_test_results`,
`get_test_history`, `set_test_filter`, `stop_test` and `clear_results`. Coverage and selection
tools (`CoverageTools`): `get_coverage`, `get_changed_line_coverage`,
`export_coverage`, `plan_affected_tests` and `run_affected_tests`. They use the same
engine state and pipeline as other clients; MCP does not bypass builds.
`get_changed_line_coverage` (`ChangedLineVerdicts`) classifies each changed line
from the coverage report, the impact map and the latest test results. Stale lines
and outdated impact evidence never count as covered; in a changed C# file, only
lines outside the store's stale ranges (unchanged members, remapped) get verdicts.
Because the impact map records executed methods, a line is covered by passing tests
only when every current test credited with it passed. A credited test's result is
looked up in its own project's suite by solution-relative project ID. A run stores its coverage before it replaces
`TestSuites`, and marks that window with `PistonState.BeginResultsUpdate`/`EndResultsUpdate`.
The classifier rereads when `ResultsVersion` changes during a read, or when the changed
lines or the changed files' content differ after it (line numbers must describe the content
coverage was judged against). Coverage is read off-thread with a bounded, cancellable wait,
since the store's lock is held while a run stores coverage. If the state does not settle,
every changed line is `unknown` (`resultsUpdating`, or `stale` while files keep changing)
rather than combine two runs or two versions of a file. Test
processes are fresh unless `warmTestHosts` is enabled (see
[Builds and execution](#builds-and-execution)).

`run_tests` requests a full run, awaits that specific engine request with
timeout/cancellation, and returns a textual summary and its run ID. Completion
does not depend on polling the aggregate phase or prior results. `get_test_results` reads
current accumulated state without initiating a run.

`run_affected_tests` calls `IEngine.RunAffectedAsync` (`PistonOrchestrator.Affected.cs`).
It queues an interactive, cancellable planning request while waiting for pending watcher
changes, then reuses the engine's latest run when that run is
`Completed` or `BuildFailed`, `Current`, bound to
the present source fingerprint, not narrowed by the user's filter, and either full scope
or a file-change run whose `ChangedFiles` include every requested file (paths compare
case-insensitively only on Windows). Reuse also requires stable run history, reliable
monitoring, and no pending or newly observed changes. If a change arrives during
planning, the request falls back to a full run; unreliable monitoring is reported as an error.
Reuse is decided before the plan's scope, because
the plan for a file that a run has already measured selects nothing. Otherwise it
queues the planned run in the interactive lane: a forced full run for a full-scope plan,
else a `Targeted` run. A matching active, unfiltered startup or forced full run can satisfy a
full-scope plan; an equivalent selected run can satisfy a selective plan. Both are reported as
reused. An attached affected request has its own queue item, so cancelling it does not cancel
the selected run. Run-next priority carries from planning to the queued run.
Neither supersedes another run, so if one started meanwhile the operation
waits again; it also waits again, for at most
three runs, when its own run is cancelled by a newer change or finishes `Stale`.
An explicit queue cancellation is returned instead of retried.
Selected dashboard runs enter the interactive scheduler queue. They can overlap a
compatible already-built run; otherwise they wait for active pipelines to drain.
Their queued items can be cancelled or moved to the front. Equivalent selections can
attach when their input stamps and scopes match.

The server sends `McpServiceRegistration.ServerInstructions` in its `initialize`
response over both transports.

Run provenance: `PistonOrchestrator` creates a `TestRunRecord` for every
run request. `PistonState.CurrentRun` focuses the newest active run; active runs can
also be found by ID. Terminal records are kept in a bounded in-memory `RecentRuns`
list, with the newest requested terminal run as `LastRun`. Each record holds:

- the run context;
- `SourceFingerprinter` fingerprints from before and after the run;
- watcher-observed changes;
- its own build result (copied errors/warnings, status and duration), never borrowed from `LastBuild`;
- per-project outcomes;
- its own suites. Aggregate suites carry their originating `RunId`.

When a project's evaluated input closure is available, its outcome records before- and after-run closure
fingerprints and the watcher generation captured at the start. A completed project is `Current` when its
closure remained unchanged, even if an unrelated project changed during the run. Unknown scopes or
unreadable inputs remain `Unknown`. Closure fingerprints include evaluated project directories, declared inputs, and the graph's global
project and build-configuration files, even when a declared file is absent.
`verify` can combine complete, unfiltered project results from recent runs when every freshly evaluated
project closure matches its run's fingerprints, each run established input coverage, and a successful
whole-solution build is bound to the present source. The engine also checks its bounded watcher history
against each closure, so changing and restoring a file cannot reuse an old pass. Global or unknown changes,
and history older than the retained window, invalidate the proof conservatively. Newer ambiguous project
or build evidence prevents reuse of an older pass. A completed project from an otherwise incomplete run can contribute evidence
when another project was cancelled or superseded; the interrupted project must still be rerun.
When some projects lack evidence, `verify` builds the
solution and runs those projects; when none can be reused it queues a full run in the bulk
lane without cancelling an active selective pipeline. Explicit `run_tests` requests also queue
full runs without cancelling the active pipeline. Freshness describes the end of the run, not whether the
present source still matches; a filtered project run is not proof of full test coverage. Verification
does not reuse a result while observed changes remain unprocessed, even if the source contents
have reverted to the same fingerprint.

`run_tests` returns the new run ID. `get_test_run` serializes a record as
`piston.test-run/v1`. The protocol `StateSnapshotNotification` carries optional
`LastRun`/`ActiveRun` (`TestRunDto`, test counts plus run-local `Build`), and
`TestSuiteDto` carries an optional `RunId`; older clients can ignore all of them.
MCP adds `build` (null before a build result is captured) to the existing v1
document. Raw diagnostic lines retain MSBuild's ID and file/line/column location.
A build failure uses the same source-freshness computation as test completion;
`Current` build diagnostics do not make `isCurrentFullResult` true.

Every test suite also carries its short display `Name` and a `ProjectId`: the
project path relative to the solution directory, with `/` separators and the
project-file extension (for example, `tests/One/Tests.csproj`). The ID is the
key for `engine/runTests`, `tests/getRunLog`, history, and dashboard selection;
short names are not accepted for targeted requests. The dashboard displays the
short name unless another project shares it, in which case it adds the relative
path; labels normalize daemon path separators regardless of the browser's platform.
Duplicate test IDs are detected within each project, not across projects. When
the runner falls back to a solution target without project IDs, suite names remain
the fallback identities for logs and flattened test results.
Run history format v2 stores project IDs, and retained history remains queryable
by ID after a project is renamed or removed. On loading v1 history, a short
name is migrated only when it identifies exactly one current test project,
after a successful build and post-restore graph refresh. While project discovery
is incomplete, legacy data is left unchanged and new runs are not recorded in
history, with a diagnostic explaining why. Ambiguous or removed projects are dropped only once
the complete project list is available.

`set_test_filter` changes the active filter but does not itself run tests.
`clear_results` clears in-memory suites, the last-run timestamp, coverage state,
and persisted coverage in the current solution directory. It does not cancel an
active pipeline; a subsequent completion can publish fresh results. It does not
clear [run history](#coverage-and-persistence), which `get_test_history` and
`verify`'s failure classification read.

## Build processes and engine test setup

Engine builds, test execution and discovery share `OwnedProcess` and bounded
`RedirectedProcessDrain` cleanup. The Windows launcher closes its temporary job
handle after joining the job, leaving the engine as its sole handle owner.
Kill-on-job-close therefore also covers an engine crash. On Unix, the launcher
establishes a session and starts a guardian in the same process group before
launching the command. A private, current-user-only pipe connects the guardian
to the engine; connection setup is bounded, and EOF or a broken connection
kills the group. The guardian has separate standard streams and stays alive
after the command launcher exits, protecting orphaned output-holding descendants
and keeping the group identity from being reused until cleanup. Cancellation
and normal completion still explicitly terminate and drain the tree. Build
cleanup errors are logged and included in a failed build result.

Engine-test setup process helpers drain both stdout and stderr and enforce a
90-second deadline. A small test-only process host establishes a Unix session or
Windows kill-on-close job before starting the command. Timeout cleanup terminates
the session/job even if the command has exited but a descendant still owns an
output pipe. A bounded cleanup wait reports command, host PID, working directory,
and the latest 50 lines from each stream (not a globally ordered transcript).
The helpers also reject unsuccessful setup commands instead of
discarding their exit codes (the optional MTP availability probe retains its
nonzero-exit handling, but no longer swallows timeouts).

A concurrent engine-suite reproduction found setup restores and an engine build
waiting in `Process.WaitForExitAsync`'s output-EOF drain after the child had exited,
not in MSBuild solution evaluation. Both setup commands and engine builds set
`MSBUILDDISABLENODEREUSE=1` in the child environment to prevent persistent MSBuild
nodes retaining those redirected pipes. This trades cross-build MSBuild node
reuse for reliable process completion; it does not shut down shared build servers
or disable concurrency within a build. Each engine build also supplies a distinct
`SharedCompilationId` to avoid sharing its owned compiler server with other builds.
A project can override that environment-provided property. The timeout remains a guard for other
setup stalls, including restore/network or filesystem locking.

## Non-goals and direction

Piston is a test runner that agents combine with independent code-intelligence
tools; it is not a replacement IDE or a Roslyn service. Each worktree has one
owning process (a `piston mcp` session or a daemon); there is no shared per-user
hub. Machine-wide coordination is limited to worktree ownership and exclusive
test resources described above.

Aspire is one possible integration-test example for the generic runner. There
is no Aspire-specific lifecycle, service orchestration, or dedicated
integration contract.
