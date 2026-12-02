# Engine scheduler design

## Decision

**Replace the orchestrator's ad-hoc run serialisation with one scheduler: a priority queue of work items, a fixed set
of workers, and a single loop that is the only writer of scheduling state and of the published snapshot.**

This is the design document for the phased scheduler migration (phases 0–8 have landed).
[`ARCHITECTURE.md`](../ARCHITECTURE.md) describes the implemented behaviour. The signed-off
Queue tab mock is [`mocks/queue-tab.html`](mocks/queue-tab.html).

The gain is simplicity, correctness and not redoing unaffected work. Raw throughput changes little, because Piston
builds in the watched checkout: a build overwrites the outputs that running tests load, so builds and tests of the
same projects cannot overlap in-place.

## Why

### The orchestrator is one object doing everything

- `PistonOrchestrator` is about 4,400 lines across six partial files, and the most-changed file in the repository.
- `RunPipelineAsync` is one method of about 1,100 lines with roughly 15 local functions closing over about 20 mutable
  locals.

### Concurrency is shared mutable state guarded by ad-hoc locks

- Fields: four semaphores (`_runLock`, `_resetLock`, `_coverageLock`, `_artifactPublicationLock`) and three locks
  (`_lifecycleLock`, `_runRecordsLock`, `_pendingChangesLock`).
- Per run: `liveResultsLock`, `buildProgressLock`, and in the backfill `progressGate`, `slots` and one gate per
  output directory.
- Lifetime: an active-pipeline counter with a completion source, a swapped `_cts`, a separate `_backfillCts`, and a
  dictionary of cancellation sources that pause cancelled.
- Lock ordering is by comment. The file-change generation counter is referenced 29 times and there are 24
  cancellation checks or cancelled exits; each is a place where a stale result is rejected by hand.

### Scheduling policy is implicit

"The newest trigger cancels the previous run and a semaphore serialises" is a queue of depth one. Every other case is
a special mechanism:

| Trigger | Rule today | Where |
|---|---|---|
| File change, forced, startup | Cancel the active run, then wait for the run lock | `RegisterRunLocked` |
| Targeted run, `run_affected_tests` | Refuse if any pipeline is active; the caller loops | `TryTriggerRun(supersede: false)`, `RunAffectedAsync` |
| `verify` | Reuse, await or force; retry up to three times | `VerifyAsync` |
| Retries | Run inline inside the pipeline | `PistonOrchestrator.Retries.cs` |
| Backfill | Own cancellation source, chunking, slots and gates; takes the run lock per chunk | `PistonOrchestrator.Backfill.cs` |
| Pause | Cancel, then rebuild "what was left" from six fields | `PistonOrchestrator.Pause.cs` |

### Superseding a run loses its unfinished scope

A file change during the startup run cancels it and starts a selective run for the changed project. The projects the
startup run had not finished are not rescheduled: `_startupRunPending` is only read by `Pause`. They stay untested
until something forces a full run.

### State is an unsynchronised property bag

- `PistonState` has plain setters written from many threads (about 107 write sites in the orchestrator) and 38
  separate `NotifyChanged` calls, raised synchronously on whichever thread wrote.
- Related properties are not updated together, so a reader can see the new phase with the previous run's project
  statuses.
- Readers that combine coverage with test results hand-roll a version check (`ResultsVersion`,
  `IsPublishingResults`) in four places: `CoverageTools` twice, `ChangedLineVerdicts` and `CoverageExporter`.

### Concurrency limits are spread over five places

`TestProcessPool` (a semaphore), `_soloSlot` in `TestRunnerService` (three near-duplicate paths with different
cancellation behaviour), the backfill's own slots and output gates, `MachineResourceCoordinator` across processes,
and `MtpWarmHostPool`, where a busy host falls back to a cold process.

### Tests depend on timing

The 23 orchestrator test files hold 192 tests, with 34 delay or polling sites. There is no seam for driving the
scheduler deterministically.

### What is sound and stays

- Process ownership (`OwnedProcess`, `Piston.ProcessHost`) and worktree ownership through OS file locks.
- `MachineResourceCoordinator`'s all-at-once acquisition ordered by sequence.
- The provenance model: run records, source fingerprints, freshness.
- The pure policies: `VerificationPolicy`, `ImpactBackfill.Create`, `MergeTestSuites`, `ComposeTestOverlay`.
- The engine having no reference to the protocol project.

## Target design

```text
watcher, MCP, dashboard, startup, idle timer
        |
        v   events
  EngineLoop            one reader of a channel; the only writer of scheduling state and the snapshot
        |
        v
  Planner (pure)        trigger + changes + graph + known tests  ->  work items with dependencies
        |
        v
  WorkQueue             priority, dependencies, required resources, input stamp
        |
        v   dispatch when dependencies are done and resources are free
  Workers 1..N          build / discover / test project / map coverage / publish, each in a workspace
        |
        v   progress and completion events back to the loop
  Reducer               folds events into run records and the snapshot;
                        accepts a result only if the item's input stamp is still valid
        |
        v
  EngineSnapshot        immutable, versioned; hosts subscribe as they do today
```

### Work items

`LoadGraph`, `Plan` (impact analysis), `Build(targets)`, `Discover(project)`,
`TestProject(project, selection, coverage, attempt)`, `MapCoverage(backfill unit)` and `Publish(run)`.
A run is a set of work items sharing a run ID, not a method call.

`MapCoverage` is today's impact backfill: it runs a test project under coverage to record which lines each test
executes, so that a later change runs only the tests that executed it. The status bar calls this "Mapping coverage".
The Queue tab shows `LoadGraph` as "Load solution".

The unit of test work is one project per request with an optional test selection. A selection is needed already by
selective runs, retries, targeted runs and backfill units. Splitting one project's tests across processes is a
non-goal.

### Priority, lanes and preemption

Priority is a priority queue with three lanes. The lane is chosen by what the work is for, not by who asked for it.

| Lane | Work | Dispatch |
|---|---|---|
| Interactive | A run caused by a file change; explicit run selected, run failed and affected runs; the builds and discovery those runs need | Strict priority. May use the express slot |
| Bulk | Startup, forced full runs, `verify`, the full run after Reset, and their retries | Strict priority below interactive |
| Background | Impact backfill (`MapCoverage` items) | Only on workers nothing else wants; preempted when other work is ready |

Dispatch rules:

1. Strict priority between lanes. Inside a lane, projects that failed last time go first, then request order; builds
   go in dependency order.
2. A dependency inherits the lane of the request that needs it, and an item wanted by several requests takes the
   highest of their lanes. A request for work that is already queued or running on the same input stamp attaches to it
   instead of running it twice. So "run these tests" for a project whose test item is waiting in the bulk lane
   promotes that item. Attachment is also isolated by work kind and workspace identity, output identity and
   generation; a matching generation alone is not a trustworthy input stamp. Work being cancelled is not attachable.
3. Workers are not preempted, with one exception: when no worker is free and a higher-lane item is ready, one
   background item is cancelled and requeued.
4. A blocked item reserves its resources in queue order, so later items that need the same resource cannot overtake
   it. Items that do not conflict still can.
5. Items that spawn no process (`LoadGraph`, `Plan`, `Publish`) take no worker slot, so publishing a run never waits
   behind a long test project. Waiting for machine-wide test resources holds no slot either.
6. A build never waits behind tests its change invalidates, because closure stamps cancel those first. Tests the
   change does not touch do not read the outputs it rewrites.
7. No aging in the first version. The Queue tab shows what each waiting item is behind, so starvation is visible.
   Revisit if bulk work starves in practice.

### Resources

One table replaces the scattered limits. An item acquires everything it needs at once or waits, which rules out
deadlock.

| Resource | Mode | Replaces |
|---|---|---|
| Worker slot (N = `ProcessPoolSize`, default half the cores), plus express slots usable only by interactive items | Counted | `TestProcessPool`, `_soloSlot`, backfill `slots` |
| Outputs of a project | Shared for tests, exclusive for a build of that project and for coverage runs whose collector instruments in place | `_runLock`, backfill output gates |
| Coverage and impact store | Exclusive | `_coverageLock`, `_artifactPublicationLock` |
| Machine-wide test resources | External wait that holds no slot | Unchanged `MachineResourceCoordinator` |

### Reserved capacity: the express slot

Invalidating only affected work means an unaffected long item, such as a three-minute integration project, keeps its
worker. Workers are not preemptive and items are whole projects, so with every worker on such items a saved file
waits minutes. Today's cancel-everything model never has this problem. A dedicated fast lane
reserved for interactive or short items addresses this directly.

| Model | Interactive latency | Bulk throughput | Needs duration estimates |
|---|---|---|---|
| A. One express slot on top of N (chosen) | Starts at once | Unchanged | No |
| B. Carve-out from N | Starts at once, if the lane is limited to short items | Loses 1/N of capacity while idle; poor at N of 1 or 2 | Yes |
| C. Priority and background preemption only | Waits for a free worker | Unchanged | No |
| D. Preempt running bulk items | Starts at once | Wastes work; unsafe for items with side effects | No |

`ProcessPoolSize` keeps meaning N. A new `ExpressSlots` option defaults to 1, and 0 gives model C. The cost is at
most one extra concurrent process while interactive work runs. Once per-project durations are known, short bulk items
may use an idle express slot; no duration history is kept today.
Interactive work takes available express capacity before a shared worker, so an interactive item that starts first
does not strand the express slot while bulk work waits. Running work is reassigned between slots when capacity or
shared demand changes, without preempting its executor.

### Input stamps

Each item records the engine epoch, the source generation and the project closures it depends on. A file change
bumps the generation, and the loop cancels or requeues only items whose closure contains a changed file. Changes to
solution, project, `.props` or `.targets` files, and files with no known owner, invalidate everything. This is the
single place stale work is rejected.

### Reset, pause and run-these-tests

- **Reset** is a loop command, not a queue item. It bumps an epoch: queued items of the old epoch are dropped,
  in-flight ones are cancelled, and a late result is rejected by the stamp check, so Reset does not wait for the run
  to unwind. It clears results and run state in one snapshot update, makes `LoadGraph` a barrier, and then plans the
  full run in the bulk lane.
  Requests that arrive while it runs are accepted, not refused. Each bumps the generation at once and waits in a
  deferred list, one entry per key (file, agent or project) with a repeat count. After the barrier a save is absorbed
  by the full run, an agent run attaches to that run, and run-these-tests requests are replayed in the interactive
  lane. A deferred change to a solution or project file makes the planner load the graph again first. A second Reset
  during a Reset is ignored.
- **Pause** is a dispatcher gate on automatic items. In-flight automatic items are cancelled and put back. Explicit
  requests still run, as today.
- **Run selected and run failed** become interactive items and are never refused because something is running. They
  return their run handle at once. Today they fail with "A test run is already in progress"; this is a behaviour
  change that lands in phase 7.
- The MCP `run_tests` tool stays a forced full run, in the bulk lane. From phase 6 it attaches to items already queued
  or running on the same input instead of restarting them.
- **Cancel** stops one queued or running item and the items that depend on it. The run it belonged to is incomplete,
  so it cannot satisfy `verify`. **Run next** moves a queued item to the front of the interactive lane.

### Workspace seam

Executors receive an `IWorkspace` (root, solution path, output identity, generation) instead of reading orchestrator
fields. `InPlaceWorkspace` is the only implementation. Resource keys include the workspace, so a second workspace
later gets independent output locks. Shadow workspaces are not implemented.

### Testing

The loop takes a `TimeProvider` and executor interfaces, so scheduling policy is tested with fake executors and no
delays. The policy tests cover:

- strict priority and in-lane order; promotion when a request attaches;
- the express slot serving only interactive items, and falling back at zero;
- background preemption;
- no overtaking on a blocked resource, while non-conflicting items still overtake;
- control items taking no slot;
- results from a stale epoch being rejected;
- retention, Reset replay and coalescing, and Cancel semantics.

## Invariants

1. **Single writer.** Only the engine loop changes scheduling state and publishes the snapshot. Executors report
   events; they never mutate shared state.
2. **Stamp check.** A result is accepted only if its item's epoch, generation and closure stamp are still valid.
3. **No hold-and-wait.** An item acquires all its resources at once, so there is no deadlock. A blocked item reserves
   its resources in queue order.
4. **Strict lanes.** A lower lane never runs while a higher lane has a ready item that could use the worker. Only
   background items are preempted.
5. **One terminal state.** Every item ends exactly once as done, failed, cancelled or superseded.
6. **Immutable snapshots.** Readers see a versioned snapshot in which related properties change together.
7. **Bounded memory.** Nothing the scheduler keeps grows without limit (see Bounds).
8. **`verify` contract.** It reports `Verdict: Passed` only for a complete, unfiltered result on the present source.
   Until phase 7 that is one full run; afterwards it may be composed from several runs, each project's result matching
   its closure fingerprint.
9. **Process ownership and the protocol boundary are unchanged.** The engine still does not reference the protocol
   project.

## Bounds

| What | Bound | Mechanism |
|---|---|---|
| Live items (waiting or running) | One Test, Discover or MapCoverage item per project, builds over disjoint targets, at most one Publish and one LoadGraph | A request for work already queued or running on the same input stamp attaches instead of adding an item, and a newer stamp supersedes older items |
| Finished items | The latest 30, oldest evicted first; the snapshot carries a `FinishedDropped` count | A constant now, possibly an option later |
| One item's timeline | About 20 entries: the first "Enqueued" entry plus the latest 19, with an `EventsDropped` count | A constant now |
| Requests deferred during a Reset | One entry per key, with a repeat count | Coalescing in the loop |
| Run history | 16 runs in memory (`PistonState.MaxRecentRuns`), 50 stored (`RunHistoryStore.MaxStoredRuns`) | Existing limits. The Queue tab points to the Runs tab for older runs |

There is no time-based expiry in the first version. The Queue tab badge counts running and waiting items only.

## Queue tab

The Queue tab shows every item in the queue: a state symbol, the kind, the lane while running, the scope, the reason
and progress or queue time, on one row per item. Sections are Running, Waiting (split by lane, with held items), the
aggregated "Map coverage" row, and Finished. A detail pane explains why an item is queued and offers Cancel and
Run next. The tab sits after Coverage (Tests, Coverage, Queue, Runs, Timeline) and ships with the scheduler in
phase 4. The signed-off interactive mock, which simulates the scheduling rules, is
[`mocks/queue-tab.html`](mocks/queue-tab.html). It is one self-contained file and opens in any browser.

Data contract: a `QueueDto` in `Piston.Protocol` (additive), produced from the scheduler's queue snapshot (phase 3)
and published as a notification (phase 4). Cancel and Run next call two additive protocol methods.

```text
QueueDto      { Workers { Total, Busy, Express }, Paused, Generation, Items[], FinishedDropped, Deferred[] }
QueueItemDto  { Id, Kind, Project, Framework, State, Position, Worker, Lane, Origin { Trigger, ChangedFiles, RunId },
                Scope, Attempt, Progress { Done, Total }, EnqueuedAt, StartedAt, FinishedAt, WaitingFor,
                SupersededBy, Events[], EventsDropped }
State         Running | Ready | WaitingForDependency | WaitingForResource | Held | Done | Failed | Cancelled | Superseded
Deferred      [{ Kind, Text, Count }]    requests that arrived during a Reset
```

Open: whether `Events` travels inline in every snapshot or is fetched for the selected item on demand. Inline is
bounded by (live items + 30) times 20 entries.

Notes for the real tab, found while checking the mock against the dashboard's compiled CSS:

- Amber and violet are not themed colours, so `text-amber-400` and `text-violet-300` fail contrast in the light
  theme. Add themed variables and use them for the queue chips.
- The compiled CSS does not generate opacity modifiers on the themed colours, so tinted chip backgrounds need
  explicit rules.
- The 10px kind and lane chips need a darker text mix in the light theme to reach 4.5:1.
- Rows need `scroll-margin-top` of at least the sticky group header height, or keyboard focus scrolls them under it.
- The list is keyed, with live-patched counters (elapsed, progress, queue time), so focus and selection survive
  updates.
- The "Map coverage" label comes from the status bar's "Mapping coverage" wording; keep the two in step.

## Phases

Each phase is several commits. Phases 1 to 5 leave existing tests passing with no change to their assertions, except
where noted. Stopping after phase 5 still leaves a simpler engine with today's behaviour; phases 6 and 7 are separable.

0. **Design doc** (this document) and the committed mock.
1. **Carve the pipeline into stages, with no behaviour change.** `RunContext` (the per-run accumulator),
   `TestPhaseProgress` (the live overlay now held in closures under `liveResultsLock`), and `RunPublisher` (coverage
   invalidation and processing, result merge, outcomes and duplicates). `RunPipelineAsync` becomes a short sequence of
   analyse, build, test, retry, publish.
2. **Single-writer state.** `EngineSnapshot` (an immutable record) and `EngineStateStore` (`Current`, `Version`,
   `Update`, one coalesced change notification). `PistonState` becomes a read facade over the store, all orchestrator
   writes go through `Update`, and the four version-check sites move to one `ReadConsistent` helper.
3. **Scheduler core, not yet wired.** `Piston.Engine.Scheduling`: `WorkItem`, `WorkQueue`, `ResourceTable`,
   `EngineLoop`, executor interfaces, `IWorkspace` and `InPlaceWorkspace`; lanes, promotion, background preemption and
   the express slot; a read-only queue snapshot with the retention bounds. Deterministic tests.
4. **Runs execute on the scheduler, behaviour preserved.** A run request becomes a plan of work items and executors
   wrap the phase 1 stages. `_runLock`, the pipeline counter, `_cts` swapping, `TestProcessPool`'s semaphore and
   `_soloSlot` are removed. Reset, stop and dispose become loop commands. `QueueDto`, the notification and the Queue
   tab follow, with two additive protocol methods for Cancel and Run next.
5. **Retries, backfill and pause as queue behaviour.** Retries are `TestProject` items with an attempt number;
   backfill is lowest-priority `MapCoverage` items; pause is a dispatcher gate. `PausedContinuation`,
   `ActiveTestPhase`, the backfill's cancellation source, chunking, slots and gates are deleted.
6. **Invalidate only affected work (behaviour change).** A source fingerprint per project closure, extending
   `SourceInputScope` and `SourceFingerprinter`. A file change cancels or requeues only items whose closure is
   affected. A run whose projects were partly invalidated keeps its other results and reports those projects as
   superseded (a new `ProjectRunStatus.Superseded`). A superseded startup run no longer loses its unfinished projects.
7. **`verify` and `run_affected_tests` as demand on the queue (behaviour change).** `VerificationPolicy` accepts
   composed evidence; missing or stale projects are enqueued and awaited. Run selected and run failed become
   interactive items.
8. **Cleanup and documentation.** Delete `TestProcessPool` and dead types (`processRecycleAfter` stays parsed and
   ignored so existing configs load). `PistonOrchestrator` ends as a thin facade over loop commands. Rewrite the
   engine pipeline, execution and pause sections of `ARCHITECTURE.md`.

Verification: after each edit the Piston MCP `run_affected_tests`; at the end of each phase `verify`, accepting only
`Verdict: Passed`; before any push `dotnet run build.cs -- check-formatting`. At the end of phases 4 to 7 the daemon
is run against this repository and edit-during-run, pause and resume, and `verify` are exercised.

## Non-goals

- Splitting one test project across processes. Fixtures would be created once per process and xUnit's collection
  guarantees do not span processes.
- Implementing shadow workspaces. Only the seam is added.
- Machine-wide CPU or memory admission, and in-process test execution.
- Wire protocol changes other than additive fields.

## Risks

- **Phase 4 is the riskiest step.** The existing tests are timing-based and the order of state notifications may
  shift. Phases 1 and 2 come first to shrink that change, and the fakes of `ITestRunnerService` keep their interface.
- **In-place builds in phase 6.** A build with non-incremental custom targets could touch outputs outside its target
  closure while unaffected tests read them. Build-input changes invalidate everything, and the build holds its
  targets' outputs exclusively. If dogfooding shows this is not enough, the fallback is a config switch back to
  cancel-all.
- **Throughput expectations.** Faster feedback comes from not redoing unaffected projects and from running previously
  failing projects first, not from more parallelism.
- **The express slot oversubscribes by one process.** While interactive work runs there can be N plus one concurrent
  processes. `ExpressSlots` is configurable and 0 removes it.
- **Starvation.** Bulk work can wait while the developer keeps editing, and there is no aging in the first version.
- **Preempting background work wastes the preempted unit.** Units are small, and preemption is limited to the
  background lane.
- **Cancel on one item** leaves its run incomplete. The publisher marks the project cancelled, and a policy test pins
  that such a run cannot satisfy `verify`.
- **Requests during a Reset.** How today's engine treats them has not been verified. Accepting and replaying them is
  the new policy, and the first scheduler tests pin it.
