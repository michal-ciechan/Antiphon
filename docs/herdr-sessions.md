# Herdr sessions

**Herdr** is a terminal multiplexer the operator runs themselves, with a JSON-RPC control socket.
Antiphon can host an agent's interactive child in a **herdr pane** instead of its own detached
pty-host process — so the session is a real, visible, natively attachable pane in the operator's
own terminal rather than a headless process you can only see through Antiphon's screen mirror.

That is the whole benefit, and it is a real one. Everything else on this page is the price.

> **Status.** Herdr is an **opt-in spike**, not the default. `SessionBackend.PtyHost` is `0` and is
> what every agent that existed before the column still has. Herdr is something an operator opts
> *into*, per agent, never something a migration does to a working agent.

> **Generation metadata (CARD-0502).** Launch-pending, launched, attached and pending sidecars
> carry the reservation's `AcceptedStartedAt` separately from `LaunchedAtUtc` (the child's real
> start). Adoption restores that token into a fresh runner object before any synthesized exit.
> An old sidecar without the field loads null; null is never replaced by the database's current
> generation. Attach is idempotent on the same pane.

## Following live placement labels (CARD-0462)

A launched, cardless standing Herdr session can follow operator renames into its existing
tab/workspace pins. The launch carries the physical owner, accepted generation, explicit nullable
pins and an internal edit token. Attached, pooled and legacy sessions never infer this authority.
Only the same positively verified pane/tab/workspace binding can supply labels. Tab matching uses
the host comparer and requires exactly one reported and enumerated pane. Workspace following
requires original unique-untagged selection and unique ordinal next-launch resolution; managed
or foreign-tagged workspaces retain their workspace pin. A move never changes the destination.

Single-session GET, event-pump baseline and an independent 60-second runner timer share one
persisted attempt per generation. `SessionRunner:Herdr:LabelFollowCooldownMinutes` defaults to
60 and `LabelFollowObservationTimeoutSeconds` to 10; both must be positive. Success, equality,
refusal and failure consume the interval. A restart restores the interval and sequence but
requires a new due validation before returning an actionable receipt. No provider turn is needed.

The server's independent `HerdrLabelFollow` sweep defaults to `Enabled=true` and
`SweepPeriodSeconds=60` (positive). It fetches outside the database lock, then reloads under the
same owner-before-seat row lock as manual edits. Labels and the observation watermark commit
together, conditional on current pointer, generation, physical owner and liveness. Explicit label
edits, including same spelling and clear/repin, invalidate follow for that generation. Backend or
board context changes also rotate the token. A lost response or database failure is recovered by
polling the still-current snapshot; `AgentChanged` follows the commit only when a pin changed.

Sidecar writes precede cached success. A path lock serializes ownership checks and publication
with retirement/deletion; pane leases retain their workspace-key/workspace-ID/pane order.
Existing exact-generation last-pane records are repaired using a durable marker without another
Herdr collection. Following creates no furniture, sends no input and grants no exit authority.
Activation requires both server and runner restart after the normal review/landing process.

## Source of truth

| Fact | Owner |
|---|---|
| The lane, its constraints, why `PtyHost` is `0` | `server/Domain/Enums/SessionBackend.cs` |
| The Kind refusal gate (create / PATCH / channel-bind / launch) | `IHerdrLane.ValidateSessionBackendPairing` (`HerdrLane` over `HerdrAgentKindMap`) |
| Pane placement | `src/Antiphon.SessionRunner.Herdr/HerdrPaneAllocator.cs` |
| Launch, input, kill, status refresh | `src/Antiphon.SessionRunner.Herdr/HerdrPaneChild.cs` |
| Restart adoption bar | `HerdrRunnerBackend.AdoptHerdrSessionsAsync` (`src/Antiphon.SessionRunner.Herdr/HerdrRunnerBackend.cs`) |
| Delivery ceilings | `SessionDeliveryProfile` + `DelegationSettings.HerdrCeilings` |
| Event pump | `src/Antiphon.SessionRunner.Herdr/HerdrEventPumpService.cs` |
| Live probe results | `.antiphon/card-0160-probe-results.md` |
| Runner-side Herdr tests | `tests/Antiphon.Herdr.Tests`, the manual `herdr` suite: it runs only when the Herdr integration is deliberately tested (`dotnet run --project tests/Antiphon.Herdr.Tests`), never in default, nightly or rc qualification (owner decision 2026-12-01). The shared fakes stay in `tests/Antiphon.SessionRunner.Tests` |
| Server-side Herdr tests | `tests/Antiphon.Server.Herdr.Tests` (suite `server-herdr`, nightly and rc): label following, supervision evidence and state, status corroboration, the lane and the launch context. The pane disposal, placement, attach and supervision backoff classes are still in `Antiphon.Tests`. |

## Herdr boundary

Progress, the remaining slices and lessons: [Herdr and Codex extraction plan](superpowers/plans/2026-12-02-herdr-codex-extraction.md) (parked 2026-12-03).

Owner decision 2026-12-01: Herdr moves into its own project(s). `IHerdrLane`
(`server/Application/Interfaces/IHerdrLane.cs`, implemented by the scoped `HerdrLane`) is the only
way non-Herdr server code reaches Herdr behaviour. Today it covers:

- kind/backend pairing: `SupportsKind`, `TryMapKind`, `ValidateSessionBackendPairing`;
- the supervision hold: `ObserveSupervisionAsync`, `HeldCode`, `HeldMessage`, `HeldHeadline`;
- failure evidence and exit classification: `RecordExitEvidence`, `RecordLaunchFailureEvidence`,
  `IsNativeSessionMissing`;
- launch options: `ResolveLaunchOptionsAsync` (workspace placement and pane title for a start),
  `ResolveRunnerLaunchOptionsAsync` (the options a queued launch sends to the runner: herdr kind,
  slug, queued pane reuse and tab label), `ReusePaneOf` (a Fresh launch keeps the previous pane);
- placement: `LoadForPlacementEditAsync` (the row lock shared with label following) and
  `PreflightNamedPlacementAsync` (named-tab capability check and runner placement check);
- reconciliation: `RetainPendingAlerts`, `TryRaisePendingAlert` (the HerdrUnreachable pending-alert
  clock);
- status overlay: `CorroborateStatusAsync` (one HerdrStatusDisagreement sweep);
- attach/inspect (CARD-0213, `POST /api/agents/{id}/attach-herdr`, served by
  `AgentControlService.AttachPaneAsync`): `InspectPaneAsync` (runner capability mismatch, the
  `herdr-attach` capability, the read-only pane inspect and its kind/bound/foreground checks; it
  returns an `AdoptablePane`), `ResolveAttachWorkspaceKeyAsync` and `AttachPaneAsync` (builds the
  runner attach request), plus the refusal codes `RefusedCode`, `SessionActiveCode`,
  `UnreachableCode` and `SessionIdTakenCode`. The workspace key is resolved only when the lane was
  given `HerdrLaunchContextResolver` (an optional constructor parameter, and the last parameter of
  `HerdrLane.Create`); production composition does not register the resolver, so a production
  attach sends workspace key `none`, as it has since CARD-0213. Changing that is an owner decision;
- delivery (CARD-0186 S3): `IsUnreachable` (a runner call failed with 503 `herdr_unreachable`) and
  `IsPendingUnreachable` (live `Pending` metadata says Herdr is unreachable). The singleton
  `SessionMessageQueueService` reaches them through the stateless `HerdrLane.PolicyOnly`; the
  delivery semantics (defer, never charge an attempt, park or kill) are unchanged.

The lane is scoped: the hold, launch-option resolution and the placement lock use the caller's
`AppDbContext` and transaction. The pending-alert clock (`HerdrPendingAlertState`) and status
corroboration are singletons injected into the lane, so the clock survives the per-sweep
reconciliation scope. A singleton caller (the supervisor hosted service, `AgentSessionRuntime`)
resolves the lane from its own scope. Hand-built harnesses use `HerdrLane.Create`,
`HerdrLane.ForContext(db)` or `HerdrLane.PolicyOnly`. Herdr files may keep using each other
directly; policies that read Herdr columns on domain entities (for example
`AgentSupervisionState.HerdrFailureHeldAt`) stay as they are.

`HerdrBoundaryAnalyzer` (`src/Antiphon.Analyzers`, ANT1007 and ANT1008) fails the server build on a
reference from a non-exempt server file that `HerdrBoundaryAnalyzer.Allowed` does not list, and on
a stale row. It replaced `HerdrBoundaryGuardTests` and its allow-list file on 2026-12-26. A
reference is a name that binds to a Herdr server service type, a Herdr wire/contract type
(`HerdrProblemTypes`, `HerdrPendingReasons`, `HerdrLaunchOptions`, `HerdrPaneDisposalCodes`,
`HerdrExitReasons`, `HerdrPaneOrigins`, `HerdrAttachRequest`, `HerdrPaneInspectDto`,
`HerdrNativeSessionSources`), a Herdr method of `ISessionRunnerClient` (`InspectHerdrPaneAsync`,
`AttachHerdrAsync`, `CheckHerdrPlacementAsync` and the four pane-disposal methods), or
`RunnerCapabilityFeatures.Herdr*`. Names are bound, so comments, strings and a local that only
shares a guarded name do not count. Exempt files: any file whose name starts with `Herdr`
(including `HerdrLane.cs`), `IHerdrLane.cs`, everything under `server/Composition/`, and the runner
wire boundary: `ISessionRunnerClient.cs`, `Dtos/AgentLaunchSpec.cs` (it carries the launch options
to the runner), and under `server/Infrastructure/Agents/SessionRunner/` the
`SessionRunnerHttpClient`, `RunnerScopedSessionRunnerClient`, `RoutingSessionRunnerClient`,
`PhoneHome*RunnerClient` and `RunnerContractMapper` files. Slice 5 moved the attach-inspect and
delivery-ceilings groups behind the lane. Since slice 6 `HerdrLane` itself is a guarded name, and
the allow list holds one group, `lane-fallback`: the eight services that take `IHerdrLane?` and
fall back to `HerdrLane.Create`, `HerdrLane.ForContext` or `HerdrLane.PolicyOnly` when built
without DI (`AgentControlService`, `AgentService`, `AgentSessionRuntime`, `AgentSessionService`,
`AgentSupervisorService`, `AttentionService`, `ChatChannelService`, `SessionMessageQueueService`).
Removing them would mean registering the lane in every hand-built harness (`AttentionService`
alone has 54), so they stay listed and the list only shrinks. Any other new reference fails: move
it behind `IHerdrLane` rather than adding a row. An analyzer sees only the files its project
compiles, so `RepositoryAnalyzerTableGuardTests` checks that every file the tables name exists.

### The Antiphon.Server.Herdr project (slice 6)

The server-side Herdr implementation is its own assembly, `src/Antiphon.Server.Herdr`. As with the
CARD-1729 projects, its files stay where they are under `server/` and are compiled there by link
(paths, namespaces and the boundary guard's exemptions are unchanged); `server/Antiphon.Server.csproj`
removes the same files and references the project. It holds `HerdrLane`, `HerdrAgentKindMap`,
`HerdrLabelFollowService`, `HerdrLaunchContextResolver`, `HerdrPaneDisposalService`,
`HerdrPendingAlertState`, `HerdrSupervisionFailureEvidence`,
`HerdrSupervisionStateService` (all `server/Application/Services/`) and
`server/Infrastructure/Supervision/HerdrLabelFollowHostedService.cs`. It references Server.Core,
Server.Persistence and SessionRunner.Contracts only, never the server. Composition registers the
the label follow service with `IHerdrLabelFollowStore` and `IUnitOfWork`. The Persistence
implementation and the manual edit path share `HerdrPlacementLock` in
`server/Infrastructure/Data/`.

In the layer map (`src/Antiphon.Analyzers/Layering/layers.txt`, which `LayeringAnalyzer` checks) these files
are the `Herdr` layer: `Herdr -> Core, Persistence`, `Host -> ..., Herdr`, and
`Application -> Core, Persistence, Herdr` because the server assembly references the project; which
Application files may name a Herdr type is `HerdrBoundaryAnalyzer`'s finer rule (the fallbacks above).

Stay in the server, and why:

- `HerdrStatusCorroborationService`: the sweep reads the working state through
  `SessionMessageQueueService.IsWorkingAsync`, pulls the transcript through `AgentSessionRuntime` and
  records incidents through `AgentSupervisorService`. The lane reaches it through the Core port
  `IHerdrStatusCorroboration` (one sweep, returning the count of new incidents), registered as the
  same singleton. Deletion Test: without the port the Herdr assembly would reference the server (a
  project cycle) or those three Application collaborators would need Core ports of their own.
- `HerdrPaneDisposalOwnership` (`server/Infrastructure/Agents/SessionRunner/`): it takes
  `SessionMessageQueueService`'s per-session locks, as in CARD-1729 phase 6. `HerdrPaneDisposalService`
  reaches it through the Core `IHerdrPaneDisposalOwnership`.
- `HerdrPaneDisposalEndpoints` (`server/Api/Endpoints/`): ASP.NET route mapping, Host layer.
- The Core Herdr files (`HerdrLabelFollowSettings`, `IHerdrPaneDisposalOwnership`,
  `HerdrPaneDisposalException`, `HerdrSupervisionFailureKind`) stay in Server.Core.

Three Core moves made the carve possible without a behaviour change: `ColumnText` moved from
`Application/Services` to `Application/Core` (namespace unchanged); `ResumeTargetMissingException`
left `AgentSessionService` for `Application/Exceptions` (still internal;
`AgentSessionService.ClaudeSessionNotFoundFailureReason` keeps its value); and the standing-specialist
role and seat test moved to `Application/Core/StandingSpecialistSeats.cs`, to which
`StandingSpecialistSeatPolicy.Role` and `IsCheck(Agent)` forward. `HerdrSupervisionStateService` and
`HerdrLane.Create` take the launch queue as the Core `ILaunchOwnership` (production registers the
same `AgentSessionLaunchQueue` singleton under it). Change-aware selection maps
`src/Antiphon.Server.Herdr/` (rule `P-SERVER-HERDR`) to `herdr.remainder` and `main.remainder`; the
linked sources under `server/` stay on `P-SERVER`.

### Herdr boundary in the session runner (slice 7)

Inside `src/Antiphon.SessionRunner` (slice 8 below moved the Herdr side into its own project), non-Herdr runner code reaches Herdr only
through the internal `IHerdrRunnerBackend` (`IHerdrRunnerBackend.cs`), implemented by the sealed
`HerdrRunnerBackend` that each `SessionRunnerRuntime` builds from its constructor's `HerdrClient?`
(`SessionRunnerRuntime.Herdr`). The operations, by group:

- R1 enabled/capabilities: `IsAvailable`, `EnsureAvailable`, `PaneReadTimeout`, `Placement` (the pane
  lease and named-tab claims), and the static `AdvertisedEnabled` that `/capabilities` reads.
- R2 launch: `LaunchAsync` (the Grok-rules sidecar, the creation effect, the pane launch, the
  pane-set change, in that order).
- R3 attach, inspect, placement check: `AttachAsync` (registration and binding; the runtime still
  holds workspace admission and the launch gate), `InspectPaneAsync`, `CheckPlacementAsync`,
  `InspectDisposalClaims`.
- R4 adopt after restart: `RecordWorkspaceCensus`, `AdoptAtStartupAsync` (last-pane retention and
  the CARD-0186 bar with orphan kill and the CARD-1621 identity upgrade), `RetryPendingAsync`.
- R5 and R7: `ReadVerifiedAsync` (the verified stamp, surface refresh and label observation behind
  `GET /sessions/{id}`), `ObserveLabelsAsync`, `SweepLabelsAsync`.
- R6: `HasDurableSidecar`, `ForgetSidecar`.
- R8: `HerdrRunnerComposition.AddHerdrRunner` (settings, start-time validation, client, disposal
  service) and `AddHerdrRunnerHostedServices` (event pump, then status push), called from
  `Program.cs` where those lines were; `MapHerdrRunnerRoutes` maps `/herdr/placement/check`,
  `/herdr/panes/{paneId}` and `/sessions/attach`.
- R9: the statics `IsLaunchRefusal`, `IsUnavailable`, `MapLaunchRefusal`, `MapUnavailable` and
  `LaunchRefused` (route, dispatcher and `NativeResumeGuard` catches and throws; a filter that tests
  the type is the same catch).
- R10: the statics `SidecarPathFor` and `LastPanePathFor` (absence evidence).

The session registry, launch gates, workspace admission, custody and absence evidence stay in the
runtime; the backend reaches them through the runtime's internal members (`SessionTable`,
`NewRunnerSession`, `CreationEffectAsync`, `RecordCreationAttemptUnderGate`, `RecordAdoptedAttempt`)
in the same order and under the same locks. What stayed, and why: the Herdr state of each session (the
pane child behind `ISessionChild`, the pending and retired sidecars, the placement claim) on
`RunnerSession`, now in its own partial file `SessionRunnerRuntime.RunnerSession.cs`, because it is
read and written under the session's lock and the pane lease alongside its pty-host state (moved behind
a port in slice 16, below); and the runtime constructor's `HerdrClient?` parameter, which DI and the
hand-built runtimes use.

`RunnerBoundaryAnalyzer` (src/Antiphon.Analyzers; it replaced the syntax scan of `HerdrRunnerBoundaryGuardTests`, which
now checks the project references) fails the build on a name in runner code (`src/Antiphon.SessionRunner` and
`src/Antiphon.SessionRunner.Abstractions`) that binds to a `Herdr*`/`IHerdr*` type of the Herdr assembly other than the
ports, unless `RunnerBoundaryAnalyzer.HerdrAllowed` lists the file and the type (ANT1025), on a stale row (ANT1026), and
on a runner file named `Herdr*.cs` (ANT1027). Each row carries its R-groups; the list only shrinks.

### Herdr project in the session runner (slice 8)

The runner's Herdr backend is its own assembly, `src/Antiphon.SessionRunner.Herdr` (namespace
`Antiphon.SessionRunner`, so type names are unchanged). It holds every former runner `Herdr*.cs` file,
`IHerdrRunnerBackend`, `HerdrRunnerBackend`, `HerdrRunnerComposition` and `NativeResumeGuard` (its
refusal is the Herdr launch refusal; the pty-host Grok launch calls it through the static
`IHerdrRunnerBackend.RequireNativeResume`). The dependency runs one way: the runner references the Herdr
project and the new `src/Antiphon.SessionRunner.Abstractions`; the Herdr project references the
abstractions, the contracts, `Antiphon.Agents.Pty` and `Antiphon.PtyHost.Protocol`, never the runner.

The cycle is broken by two ports the Herdr project declares and the runner implements:

- `IHerdrRunnerHost` / `IHerdrRunnerHost<TSession>`: what the backend, the hosted services, the disposal
  service and the routes need from the runtime (the backend, the pane-set event, live panes, the event
  stream, `Get`/`GetTranscript`, the three Herdr routes, the session registry, startup diagnostics, the
  workspace owner census, the creation markers, the session factories, the owned-process stop and the
  best-effort delete). `SessionRunnerRuntime` implements it in `SessionRunnerRuntime.HerdrHost.cs` with
  members that forward to the runtime member the backend called before; the two session factories sit
  in `SessionRunnerRuntime.RunnerSession.cs` beside the `RunnerSession` factories they wrap.
  `TSession` is `RunnerSession`, so the registry is still the runtime's own `ConcurrentDictionary` with
  the same atomic operations. DI resolves `IHerdrRunnerHost` to the runtime singleton
  (`AddHerdrRunner<SessionRunnerRuntime>`).
- `IHerdrRunnerSession`: the existing `RunnerSession` members the backend and the event pump call (launch,
  attach, adopt, pending completion, verify, stamp, surface refresh, agent status, the Herdr state
  accessors). The calls and the locks they take are unchanged. Since slice 16 the Herdr-typed members
  are default members that reach `RunnerSession` through neutral callbacks (below).

`Antiphon.SessionRunner.Abstractions` holds what both sides need and names no Herdr type: `ISessionChild`
and its records, `IProcessLivenessProbe`, `SessionRunnerSettings`, `RunnerStartupDiagnostics`,
`LaunchEnvTokens`, `TranscriptWorkingState`, `RunnerServerSentEvent`, `PhoneHomeAdmissionException`,
`IRunnerWorkspaceOwnership` (the census members of `RunnerWorkspaceUseGate`), and two helpers moved
verbatim with forwarders left behind: `RunnerWorkspacePaths` (link-following resolution and workspace
normalisation, from `RunnerWorkspaceService` and `RunnerWorkspaceUseGate`) and `NativeSessionHomes`
(`GROK_HOME` with its test pin, Claude's projects root, the Grok session locator, from the transcript
tailers).

What stays in the runner, and why: the runtime constructor's `HerdrClient?` parameter (DI and the
hand-built runtimes). Until slice 16 the Herdr state of each session also stayed on `RunnerSession`
(see below). The Herdr project grants `InternalsVisibleTo` to the runner for those references.
`HerdrRunnerBoundaryGuardTests` takes the Herdr types from the Herdr project, scans the runner and the
abstractions with no file-name exemption (a runner `Herdr*.cs` file fails), exempts only the ports, and
checks the project references (abstractions and the Herdr project never reference the runner). Since
slice 16 the allow-list holds one row (R1, the runtime constructor's `HerdrClient?`).

### Herdr per-session state (slice 16)

A runner session's Herdr state is backend-owned: `HerdrSessionState` (Herdr project) behind the fourth
port, `IHerdrRunnerSessionState`, which `RunnerSession` holds opaquely in one field (`_herdrState`). It
replaced the session's `_pendingSidecar`, `_retiredHerdrSidecar`, `_herdrPlacement` and
`_onHerdrPaneSetChanged` fields and carries the inputs of the pane child (client, live-pane census,
binding lookup, attach checkout, sidecar being adopted). The object is immutable; the session assigns the
reference exactly where it used to write those fields: at the top of a launch or attach (no lock, as
before), in the adoption publish under the session's `_gate` (a pending row's state is replaced by one
with no pending sidecar, in the same section that cleared `_pendingSidecar`), and in the pending and
exited-row factories. The pane child itself stays in the session's generic child slot as an
`ISessionChild`; every Herdr-typed read of it (label child, locator, pane id, origin after launch, stop
intents, label-snapshot retirement) is a static member of the port or of `HerdrSessionState`.

The Herdr operations that used to sit inline in `RunnerSession` moved verbatim to `HerdrSessionState`:
the surface refresh, the liveness bar, the verified stamp, the orphan close after a failed bar, and the
pending kill. Where one of them read or wrote session state under the session's lock, it now calls the
session's callback for that section on `IHerdrRunnerSession` (`FoldPaneSequence`, `StampHerdrVerified`,
`CompletePendingAsExited`), which runs the same statements under the same `_gate`. The pane lease is
taken by the Herdr code, on the same coordinator, before the callback, as before. The launch, attach and
adoption bodies stay in `RunnerSession` (`StartPaneAsync`, `AttachPaneAsync`, `AdoptPaneAsync`) because
nearly every statement in them is session state; the backend's `StartHerdrAsync`, `AttachHerdrAsync` and
`AdoptHerdrAsync` are default members of `IHerdrRunnerSession` that build the state and call them. No
lock was added, none moved, and no read moved inside or outside a lock; the pane lease is taken and
released at the same points.

## Contract tests

Herdr is tested in two separate tiers ([the general rule](testing-and-build.md#external-tools-fakes-and-contract-suites-owner-direction-2026-12-04)):

- **Herdr integration with our system** covers our runner, server, placement, delivery and database code. These
  tests use `FakeHerdrServer`, live in the main suites and run on every change.
- **Herdr's own behaviour** covers the wire shapes, error codes and events our code reads. The contract suite
  below tests it, against real herdr and the fake alike, and runs rarely.

Our own Herdr code is tested against `FakeHerdrServer` (owner direction 2026-12-04). What proves the fake still
behaves like real herdr is one shared contract suite in `tests/Antiphon.Herdr.Tests`, `HerdrContractTests`
(named-tab placement, label-follow getters) and `HerdrWireContractTests` (`pane_closed` replay, idle-stable and
typed-changing visible text, the missing-pane codes production reads, the subscribe rejection of an unknown pane,
`pane.process_info` shape). Every row runs the same body on `("fake")` and `("real")`, through
`IHerdrContractTarget`, and asserts only what our production code depends on. Rows whose contract changed with
herdr 0.9 also run on `("fake-0.9")`, the fake under `FakeHerdrProfile.V095` (GitHub #250), and branch on the
target's protocol. The fake models these behaviours from its own state rather than per-row scripting: under the
default 0.8.2 profile `pane.close` appends the closed pane's `pane_closed` to the replay buffer every new subscriber
receives; under the 0.9 profile subscriptions start live and a close reaches an open subscription as a live event;
and an `events.subscribe` entry naming a pane it does not hold fails with `pane_not_found`. Neither profile models
herdr's one-process Windows `pane.process_info` or the client's census of it ([Herdr versions](#herdr-versions-github-250-263)):
the fake's shells are not real processes. So the `pane.process_info` rows have no `fake-0.9` case, and
`HerdrPaneProcessCensusTests` covers the census against a modelled process table and one real shell this test starts. The one scripted step is a foreground child in a pane (the fake has no shell), so that half of the
`pane.process_info` row checks only the response shape on the fake; the real row is the meaningful one.

The fake rows need no herdr and run with the rest of the manual `herdr` suite. The real rows start their own
`herdr --session <unique> server` with an isolated home (never the operator's herdr) and skip unless
`ANTIPHON_HEADED_TESTS=1` and stock herdr is installed (`%LOCALAPPDATA%\Programs\Herdr\bin\herdr.exe`). When
`ANTIPHON_HERDR_EXE` names a candidate build, the opted-in real rows use it, and fail (not skip) if that file does
not exist. On dispose a real target kills only the pane children it observed whose pid still has the start time it
recorded, then its own server process tree.

The [release matrix](../tests/Antiphon.Herdr.Tests/Fixtures/Herdr/README.md) also supports
offline schema checks (`HerdrSchemaTests`) and pinned Windows contracts. On Windows with
ConPTY, pwsh and Codex installed, stage the archives once from the repository root before the
[S4-win checkpoints](superpowers/plans/2026-12-17-card-2456-plan.md#checkpoints).

```powershell
$releases = Get-Content -Raw tests/Antiphon.Herdr.Tests/Fixtures/Herdr/releases.json | ConvertFrom-Json
foreach ($release in $releases) {
    $version = $release.version
    $folder = New-Item -ItemType Directory -Force -Path "bin-c2456-releases/$version"
    $asset = 'herdr-windows-x86_64.zip'
    Invoke-WebRequest "https://github.com/herdrdev/herdr/releases/download/v$version/$asset" -TimeoutSec 60 -OutFile (Join-Path $folder $asset) -ErrorAction Stop
}
```

With `ANTIPHON_HERDR_TEST_VERSION` set, the headed test host admits only the selected ZIP
by its pinned SHA-256, extracts it once and requires one herdr.exe. Each case checks the
isolated server's version, protocol and process stamp. The test host owns its extraction
directory until teardown. Concurrent external replacement of staged or owned files is unsupported.
With no pin, the installed or explicit candidate path above still applies.

CP-16 also requires the real-CLI stub opt-in. The owned 0.9.5 server supplies a baseline and live
status for the Codex pane. Timing measures the first fresh done transition from submit through the
existing turn window. The authenticated loopback POST and complete prompt, exact reply and normal
turn end in the same runner transcript are independently required. An absent or late transition
fails the timing check. This observation changes no delivery or exit policy.

Run the real rows rarely: on every herdr upgrade, before the new version reaches a runner, and when a fake-only
Herdr test starts to look wrong. A green run against a new protocol is what raises `HerdrProtocols.NewestVerified`
(see [Herdr versions](#herdr-versions-github-250-263)). A red real row means the fake models a herdr that no longer exists: fix the fake
first (and then whatever our code assumed), never the row.

```
$env:ANTIPHON_HEADED_TESTS=1
dotnet run --project tests/Antiphon.Herdr.Tests -- --treenode-filter "/*/*/Herdr*ContractTests/*"
```

On a machine without herdr there are two options. The installer (`irm https://herdr.dev/install.ps1 | iex`)
puts herdr at the stock path. Alternatively, download the release zip
(`gh release download v<version> -R herdrdev/herdr -p herdr-windows-x86_64.zip`), check its SHA-256 against the
release asset digest, unzip it anywhere, and point `ANTIPHON_HERDR_EXE` at the `herdr.exe` inside. The second
option changes neither PATH nor the operator's herdr.

The real-CLI Herdr canaries for Codex and Grok (`CodexHerdrRealCliStubProxyCanaryTests`,
`GrokHerdrRealCliStubProxyCanaryTests`) live in the same assembly, `[Explicit]` behind `ANTIPHON_REAL_CLI_STUB_TESTS=1`
and a reachable herdr. The Claude one and `GrokRulesHerdrAcceptanceTests` stay in `Antiphon.Tests` because they need
the database harness.

## Pwsh cache (CARD-1813)

Pty-host launches give each session a private `XDG_CACHE_HOME`. `SessionRunnerRuntime` calls
`WithPwshCache` only on that path: the runner creates `antiphon-pwsh-cache-session-*`, then
reassigns `owner.pid` to the host pid and its process-start ticks once the host is up, and
deletes the directory when the session exits.

The herdr lane does not. A herdr pane inherits the herdr server's `XDG_CACHE_HOME`. On Windows
pwsh does not read that variable, so the residual is inert there (CARD-1793 A-5). This card
does not change herdr launch, placement, or the pane environment.

## 1. When to choose it — and when you cannot

Choose herdr when you want to **watch and take over** a session by hand: a pane you can attach to
in your own terminal, next to your other work.

You **can** choose it for:

| Kind | Why |
|---|---|
| **`ClaudeCode`** | spiked (CARD-0160); launch script (CARD-0187) |
| **`Grok`** | spiked (CARD-0187 K1) — same launch script, Grok transcript tailer |
| **`Codex`** | spiked (CARD-0187 K5) — through the runner's normalized `node.exe` + `codex.js` launch (CARD-0497; `codex.cmd` is still recognized in the executable family), never `agent.start` |

You **cannot** choose it for:

| Refused | Why |
|---|---|
| **`OpenCode` / `Raw`** | no structured transcript; screen-only lanes are not hosted |

That is a **refusal, never a silent remap** — `409 herdr_refused`, with the reason naming the
kind and the supported list. The Kind gate runs at create, PATCH (over the request-resolved
final state, so a Kind change in the same PATCH is caught), channel bind, and launch time
(`AgentSessionService`), which also marks the session `Failed` with
`"Herdr launch refused: {kind} is not supported on herdr."`

Always-on and channel-bound agents are allowed on the lane (CARD-0186). A herdr restart does not
survive the **exit** (the session is still `Exited(HerdrRestartPresumedDead)`); the **next launch**
of that session id relaunches into the restored empty pane when herdr kept the pane id (CARD-0224),
or allocates a new tab when the pane is unknown.

## 2. Turning it on

Herdr is off in code and on in this checkout:

```jsonc
// src/Antiphon.SessionRunner/appsettings.json
"SessionRunner": {
  "PtyBackend": "modern",
  "Herdr": { "Enabled": true }
}
```

`HerdrSettings.Enabled` **defaults to `false`** — a fresh installation has the lane disabled — and
this deployment's runner appsettings turns it on. Other settings:

| Setting | Default | Meaning |
|---|---|---|
| `Session` | null | explicit named herdr session; same precedence as herdr's own `--session`, ahead of `HERDR_SOCKET_PATH` and `HERDR_SESSION` |
| `SocketPath` | null | instance-scoped native endpoint override; takes precedence over `Session` and environment discovery |
| `ConnectTimeoutMs` | 5 000 | deadline for connecting, including the reply for ping, reads and the subscription acknowledgement. Event delivery after acknowledgement follows caller cancellation |
| `PaneReadTimeoutMs` | 3 000 | bound on one snapshot `pane.read` (`GET /sessions/{id}/snapshot` and the phone-home `Snapshot` operation); floor 250; a deadline answers 503 `herdr_unreachable` (CARD-1365) |
| `MinProtocol` | 20 | the oldest herdr `protocol` accepted (20 is herdr 0.8.2); an older herdr is refused with `HerdrProtocolMismatchException` (GitHub #250); lower it to try an older herdr, which then counts as unverified. Read live |
| `AllowUnverifiedProtocol` | true | a herdr at or above `MinProtocol` whose protocol is outside the verified range (20-22): true tries it with a warning on every connect; false refuses it with `HerdrProtocolMismatchException` (GitHub #263). Read live, so a change applies without a restart |
| `EventsReconnectMinSeconds` / `MaxSeconds` | 1 / 30 | event-pump reconnect backoff, doubling |

Endpoint resolution order: internal test override → `SessionRunner:Herdr:SocketPath` →
`SessionRunner:Herdr:Session` → `HERDR_SOCKET_PATH` → `HERDR_SESSION` → platform default.
Windows uses its existing named-pipe names under `%APPDATA%\herdr`; setting `SocketPath` on
Windows still selects a named pipe. Linux and macOS use pathname Unix sockets. Their configuration
root is an absolute `XDG_CONFIG_HOME`, else an absolute `$HOME/.config`, else the system temporary
directory. A named session resolves to `herdr/sessions/<name>/herdr.sock` under that root;
`Session=default` and the unnamed default resolve to `herdr/herdr.sock`. A relative explicit Unix
endpoint is refused, and the client does not create configuration directories.

On Unix the connector verifies the connected peer's effective UID and PID with the kernel
before sending any bytes. A linked configuration directory and a directory created with
umask 002 both work. Linux binds
the PID to the boot ID and start ticks from procfs. macOS uses the observed process start time.
Missing evidence makes the Unix backend unavailable. On Windows, a missing pipe process identity
still prevents guarded disposal and profile reuse.

The connection deadline covers replies to `ping`, `workspace.get`, `workspace.list`,
`tab.get`, `tab.list`, `pane.get`, `pane.list`, `pane.process_info`, `pane.read`,
`agent.list` and the initial `events.subscribe` acknowledgement. A deadline there reports
backend unavailability. Every other method, including an unknown method, may change state.
After connecting, the caller owns the write and reply. The runner allows 30 seconds per
change for launch, attach, input, kill, detach, guarded disposal and status push. Exit
metadata clear retains its separate 2-second default. Earlier caller cancellation wins.
Losing a change reply or exhausting the runner budget gives `herdr_result_unknown`
(504). Guarded disposal records Unknown. Keep the input attempt and its transcript
baseline until reconciliation. Only an unreachable pre-write connection can refund it.

Enabling Herdr on Unix now reaches an already running Herdr daemon
through its native socket. The pane launch path still requires a PowerShell shell; this transport
change does not add a Unix shell launch policy.

### Herdr versions (GitHub #250, #263)

herdr's `ping` answers `{type: "pong", version, protocol}`, and from 0.9 also `capabilities`.
`protocol` versions herdr's private CLI/server wire format: 19 is 0.8.0, 20 is 0.8.2, 22 is every
0.9.x release (21 never shipped). It moves while the JSON API Antiphon uses stays compatible: from
0.8.2 to 0.9.5 the methods and events Antiphon calls only gained optional fields. So the client
checks a range rather than one exact protocol:

- **At least `MinProtocol`** (20). An older herdr is refused, and the refusal names the setting to
  lower.
- **20 to 22 is verified** (`HerdrProtocols.OldestVerified` to `NewestVerified`): the protocols the
  real contract rows have passed against. Nothing is logged for them.
- **A newer protocol** follows `SessionRunner:Herdr:AllowUnverifiedProtocol`:
  - `true` (the default): tried, with a warning on every connect (each launch, attach, inspect,
    placement check, restart check and event subscription), so a log around a misbehaving launch
    names the unverified protocol. A `pane.process_info` answer the census below could not check that
    lists at most one process is also logged, once per pane.
  - `false`: refused like an older herdr; the error names the flag.

Both settings are read from the options monitor on every connect, so a configuration change applies
without restarting the runner, including a database override pushed from the server (scope `runner:*` or
`runner:<id>`, see [settings-overrides.md](settings-overrides.md)). Leftover-pane disposal keeps its own verified list
(`HerdrProtocols.DisposalVerified`, 0.8.2 only) because it closes panes. `HerdrServerInfo` carries
`Unverified` and herdr 0.9's `ping.capabilities` (null from 0.8.x). Upstream herdr changes are checked
daily (GitHub #255).

The client remembers an exact `unknown_method` only from a matched first response for a known
RPC. The next call on the same endpoint and identified process fails before writing a frame.
A new process, changed version, protocol or capabilities, or unavailable peer identity prevents
reuse. Ping always runs. A late response belongs to the peer that received the request.
Only an initial `pane_not_found` subscription rejection triggers immediate verification.
The same error on an acknowledged stream takes the normal reconnect delay.

An enabled idle runner makes one background ping at startup. The connect budget covers the
response too. A failed probe leaves the sample unknown until an ordinary validation succeeds.
The local capabilities, phone-home registration and heartbeats carry the last successful
observation. Settings shows it per available runner, including when the ping completed.
A newer connection starts from its own registration. Neither discovery nor a reported feature
grants launch or disposal rights. Phone-home still advertises only PtyHost.

**The pane process census (GitHub #263).** On Windows, herdr's `pane.process_info` lists one
foreground process per pane: the topmost process herdr recognises as an agent, else the pane shell.
That is herdr's code in 0.8.2 and 0.9.x alike. A nested shell, an editor or a build is never listed,
so named-tab placement could take a busy pane for an idle one. The real contract run against 0.9.5
(2026-12-14) failed its two `pane.process_info` rows on exactly this. With the census below, every
contract row passes against the 0.9.5 Windows release (protocol 22; the release zip checked against its
published digest): 16 of 16, fake and real, on 2026-12-14.

`HerdrClient.PaneProcessInfoAsync`, the one read every caller uses, now adds the pane shell's other
children from the Windows process table:

- **What is added.** Each direct child of the shell whose subtree holds nothing herdr listed, with its
  name and its argv (read from the process command line, else the name). Entries are appended after
  herdr's own.
- **What is not added.** An agent herdr recognised stands for its whole branch: its wrapper, its MCP
  servers, its git. So the close and restart checks, which treat extra entries as foreign, keep their
  meaning.
- **Only panes of the herdr it is talking to.** The shell must be a child of the herdr process at the
  other end of the connection (its PID and start time come from the pipe) and start after it. A child
  must start after the shell. A reused PID is never counted, and a fake herdr's made-up PIDs are left
  alone.

On Linux and macOS herdr reads the terminal's foreground process group, which already lists the
job, so no census runs there.

What changed in 0.9 that Antiphon handles:

- **No `pane_closed` replay** (0.9.0, upstream #1270): a subscription starts with live events
  only. The event pump subscribes first and runs its baseline sweep once herdr acknowledges the
  subscription, so nothing between the sweep and the subscription is missed on either version.
- **`events_lost`** (0.9.2): a subscriber that falls behind herdr's retained history gets one
  error line under its request id and the stream ends. The pump logs a warning, resubscribes at
  once and sweeps every pane again; a second loss in a row waits out the reconnect backoff.
  Any other API error that ends the stream (such as `server_unavailable`) reconnects with backoff.
- **Subscribe errors keep the request id** (0.9.2, upstream #4344); 0.8.2 suffixed it
  (`<id>:sub:N:probe`). The client accepts both.

Explicit leftover-pane disposal stays limited to protocol 20 (`HerdrProtocols.DisposalVerified`):
its best-effort guard was verified live only on stock 0.8.2, so on 0.9 inspection refuses with
`GuardUnavailable` and nothing else changes.

**The runner advertises `herdr` in `GET /capabilities` only when `Enabled` is true.** That is not
cosmetic: the server's capability gate would otherwise green-light a launch that `HerdrClient` then
refuses. A missing, stopped, unreachable or protocol-incompatible herdr is **always an explicit
exception — never a silent fallback to the pty lane.**

### Upstream watch (GitHub #255)

`scripts\antiphon.cmd herdr-upstream-check` watches upstream herdr (`herdrdev/herdr`) so that a
change reaches the maintainers before an operator's upgrade does. Only the maintainers run it, from
a Command schedule on their own instance (#257 declares it in `.antiphon/commands.yaml`, see
[command-schedules.md](command-schedules.md); #256). It
is not a server job, so no other installation polls herdr. Each run reads herdr's releases and the
head of its default branch (`master`). It compares them with the state it recorded last time and
stays quiet when nothing changed:

- **A new stable release** is compared with the last recorded one through herdr's published API
  schema (`docs/next/api/herdr-api.schema.json`). The report lists:
  - the protocol;
  - each removed or changed method, event kind, field or enum value;
  - which of those Antiphon's own client uses: the method and event strings in
    `src/Antiphon.SessionRunner.Herdr`, its `JsonPropertyName` fields, and the verified protocol range
    (`HerdrProtocols.OldestVerified` to `NewestVerified`);
  - the release-note lines that suggest a break.

  On Windows it then runs the real contract rows against the release. The Windows zip is
  downloaded into a new empty directory and checked against the SHA-256 digest GitHub records for
  it; a missing digest or a mismatch means nothing runs.
- **A preview release** is reported only when its schema or protocol differs from the latest
  stable release.
- **Commits on the default branch** that touch `src/api/`, `src/protocol/` or the schema are
  reported before any release, but only when they change something Antiphon uses, change the
  protocol, or can break a client. The committed schema is current at every commit: herdr's own
  test `generated_protocol_schema_artifact_is_current` fails when it is stale.

The first run records a baseline. The state lives outside the checkout, because a schedule runs in
a scratch worktree: `--state`, else `HERDR_CHECK_STATE`, else
`%LOCALAPPDATA%\Antiphon\herdr-upstream\state.json`. The token is `GH_TOKEN`, else `GITHUB_TOKEN`,
else the runner's own `gh auth token`; it is only sent to api.github.com and never printed.
Unauthenticated, GitHub allows 60 requests an hour per address.

The last stdout line is the JSON summary a Command schedule records:
`{"status":"ok|changed|failed","summary":...,"links":[...],"findings":[...]}`. Exit codes:

- 0: `ok` or `changed`. A Command schedule turns `changed` into a Needs me item.
- 1: `failed`. GitHub was unreachable or rate-limited, or the state could not be read; the state is
  left as it was.
- 2: usage.

Options: `--contract auto|always|never` (`auto`, the default, runs the rows only for a new stable
release; `always` also runs them on the baseline run) and `--what-if` (report without recording).
The real rows start a private `herdr server` with ConPTY. If they need an interactive desktop
session, run the runner in it, not as a service or over SSH.

First real run (2026-12-14): baseline at v0.9.5, protocol 22, then outside the tested list (verified since #263). The schema
is byte-identical in v0.9.4, v0.9.5, the 2026-12-05 preview and `master`.

## 3. Choosing it for an agent

`SessionBackend` is a field on the agent (`sessionBackend: "Herdr"` on create or PATCH), and it is
**snapshotted onto the session row** at launch. Delivery ceilings key on the session's snapshot,
not on the agent's current value, so changing the agent mid-flight does not retroactively change a
running session's contract.

Where the ids live is deliberate: **workspace / tab / pane ids are in a runner-side sidecar file,
not in database columns.**

```
<SessionLogPath>/herdr/<sessionId:N>.json
```

An exit that **leaves the pane standing** (pid loss, herdr restart with layout restore) moves that
sidecar to a **last-pane record** at `<SessionLogPath>/herdr/last-pane/<sessionId:N>.json`
(CARD-0224) so the next launch of the same session id — or a fresh fallback with
`ReusePaneOfSessionId` — can target it. `pane.close` success and `PaneLeftOpen` (a foreign process
owns the pane) still plain-delete. Last-pane records older than 7 days are pruned on adoption.
`LoadAll`, the allocator, and the event pump never read `last-pane/`.

The sidecar's `Origin` is `launched` (Antiphon created the pane) or `attached` (CARD-0213: the
operator bound a standing agent to a pane Antiphon did not launch). An attached-origin exit
writes **no** last-pane record: Antiphon never types a launch script into a pane it did not create.
Attached panes are also excluded from the allocator census (they are never a slot to split).

Adoption (Layer A) runs *before* the runner's HTTP API listens, so it structurally cannot read the
server's database; and the server has no herdr client at all, so DB-resident pane ids would have no
reader. Herdr's own metadata tokens (`pane.report_metadata`, `antiphon-session`) are best-effort
identity only — TTL is capped at 24 h and restart survival is unverified.

The server does supply the *placement context* on the launch request (`HerdrLaunchOptions`), since
the runner has no DB: a `WorkspaceKey` (`project:<guid>`, or `none`), a `WorkspaceLabel`, a
`WorkspaceCwd`, the `PaneTitle` the operator should see — **the agent's name, never the TUI
profile id** (CARD-0225; fallback is `Agent.Slug`, then `DefinitionName`, then `"agent"`) — and
`AgentSlug` (CARD-0211), the sanitised Antiphon slug applied as the herdr agent name after
detection. `PaneTitle` and `AgentSlug` are independent: tab `PM-Orchestrator-Grok` can answer to
`herdr agent get pm-orchestrator-grok`. Null `AgentSlug` means do not rename (old-server compat,
or a session with no owning agent).

Workspace matching (CARD-0323) is token-first, then one untagged exact label:

1. A workspace whose `tokens["antiphon-ws"]` exactly equals `WorkspaceKey` — Antiphon-owned
   identity, even if a human later changed the label. That match also re-reports the token
   (best-effort TTL refresh).
2. Otherwise, **exactly one** workspace whose `Label` equals `WorkspaceLabel` **and which has no
   non-empty `antiphon-ws` token**. That is an operator-visible placement match, not ownership.
   Antiphon places a new tab there and **never** writes `antiphon-ws` to it, now or on later
   launches.
3. Otherwise create a workspace: no label match, two or more untagged same-label candidates, or a
   same-label workspace already tagged to a different key.

There is no cwd-token fallback and no live-pane-cwd heuristic. Exact label is useful only when
unique; ambiguity creates a new managed workspace. A reused operator workspace is not evidence
that Antiphon owns its other tabs, panes, or processes.

Renaming an agent in Antiphon mid-life does not rename its live herdr agent or tab; the next
launch does. Herdr forgets the agent name when that occupant exits.

## 3a. Attaching an operator pane

`POST /api/agents/{id}/attach-herdr` with `{ "paneId": "w2:p3" }` binds a **standing** Herdr agent
(`CardId == null`) to a pane Antiphon did not launch. The session row id **is** the pane's native
session id (Grok `--session-id` / herdr `agent_session`, argv first). Inspect is read-only; the
DB row is written `Starting` before the runner binds anything. Native id equality now also holds
for every Grok launch that reached grok — a row whose native directory is missing is created
under `--session-id <row id>`, not resumed (CARD-0383). Attach remains the inspect/bind path;
create is the launch path.

What attach does **not** do:

- Rename the pane label or herdr agent name (the operator already addresses it that way).
- Type a launch note, bootstrap prompt, or `/remote-control`.
- Kill the process on Stop — Stop **detaches** (sidecar gone, metadata cleared, pane left running).
- Survive a herdr restart with no sidecar (P7: the child dies with herdr). Re-attach by hand; a
  same-id Stopped/Failed row restamps.

Grok without `--session-id` and with nothing usable in `agent_session` is refused
(`herdr_native_id_unknown`); a known id whose `GROK_HOME/sessions/*/{id}/` directory is missing
is refused (`herdr_transcript_not_found`). The live smoke against `D:\src\maven.dropcopy` /
`D:\src\mav-ref` could not run on the machine that built this card (no herdr, no those homes).
P-A1 (what herdr fills in `agent_session` for a bare launch) is likewise unmeasured; attach tries
argv first, then `agent_session` when `source != antiphon`, then refuses Grok.

A pane picker (`GET /herdr/panes` list) is a follow-up card.

### Explicit leftover-pane disposal (CARD-0461)

`scripts\antiphon.cmd herdr-pane inspect --pane-id <workspace:pane> --expected-session-id <full-uuid>`
or `--expected-native-session-id <full-uuid>` uses the independent
`POST /api/herdr/pane-disposals/preview` surface. Both expected IDs may be supplied.
It never requires a database session row, attaches a pane, or invokes Stop.
The runner equivalent is `POST /herdr/pane-disposals/preview`.

An eligible preview identifies a verified idle shell or one supported agent
with matching native argv or an exact recorded child PID/OS creation time.
Inspection combines runtime, pending, placement, sidecar, last-pane and token
claims with Herdr foreground information and an independent OS descendant census.
Conflicting/live claims, foreign/background occupants, missing identity and
incomplete inventories refuse. A current standing target requires persisted Stop
and no active/queued launch. Server ownership refusals return an empty preview ID;
Stop must be followed by a fresh inspection. Raw argv, environment, cwd/provider
home and transcript contents are never returned or persisted in disposal evidence.
Preview and newly persisted reviewed evidence mask a whole workspace, tab, pane,
claim description or backend-version value as `[redacted]` when it contains a path
separator, drive prefix or control character. Process executable display names use
only their final leaf on either OS; unsafe or empty leaves become null. Plain safe
labels and typed identity fields remain intact. Classification, exact process
stamps and claim matching use the raw observation before this display projection.
The drive-prefix rule masks an ASCII `[A-Za-z]:` at the start of a value or
after any character except an ASCII letter or digit. This includes drive-relative
paths such as `C:secret-home` after punctuation, Unicode quotes, or non-ASCII
characters. A form glued to a preceding ASCII letter or digit, such as
`xC:secret-home` or `1C:secret-home`, is also masked when the colon is followed
by a character other than a space or an ASCII digit (CARD-0919). That includes
`agent:claude`, `Review:notes` and `dir:name`. A glued colon followed by a space
or an ASCII digit stays visible, including `Review: notes`, `fix: retry` and
`build:1`.
Unicode look-alike separators U+FF3C and U+2215 and bidi format character U+202E
are kept because they are not path syntax on any OS.
This text policy applies on Windows and Unix, including refused previews; it does
not make native Unix process census or locator deletion operational (CARD-0864).
Records persisted before this policy was activated are not rewritten.

The guard is **best effort**, `guardMode: antiphon-best-effort`, `atomicClose: false`.
While holding Antiphon's pane lease, execution persists intent and freshly checks
the pane incarnation, placement, claims and exact process identities immediately
before stock Herdr 0.8.2 protocol-20 `pane.close` (only `pane_id`); any other protocol refuses with `GuardUnavailable` (GitHub #250). Foreign work
present at that check refuses. External input, moves or process starts **after
the final check can race close and be terminated**. This operator-accepted window
is a known limitation; Antiphon's locks do not fence Herdr or external processes.

Previews last two minutes, are capped at 256 per service instance, and are lost
on runner restart. `dispose -PreviewId <uuid> -OperationId <uuid> -Reason <text>`
prints a dry run. Only `-Execute` submits `POST /api/herdr/pane-disposals`; a
valid eligible preview can close that pane. `-ReasonFile`
accepts multiline reasons up to 4096 characters; `-Json` emits machine-readable
results, including error receipts (exit 1). Read `status -OperationId <uuid>` or
`GET /api/herdr/pane-disposals/{operationId}` after a lost HTTP reply. The runner
uses the same paths without `/api`. Receipts live under
`<SessionLogPath>/herdr/disposals`; identical operation retries return or reconcile
the stored receipt even after restart, while changed payloads conflict. A preview
can be consumed only once. Closed/AlreadyAbsent return 200, refusal 409, and
unavailable/Unknown 503 with typed operation/receipt evidence. Status returns the
current receipt, including Unknown. `paneLeftOpen: null` is uncertainty, not proof
of closure or absence. A dropped close reply is Unknown and is never replayed.
Read-only recovery requires the original daemon identity, absence of the original
terminal and positive absence of every reviewed OS process incarnation before
AlreadyAbsent. Backend restart or unreadable process evidence remains Unknown.
Display-ID replacement is reported separately. Only captured, unchanged locator
files are deleted after confirmed closure/absence; cleanup failures remain
`cleanupPending` and status retries deletion only. Unknown and cleanup-pending
receipts are retained; settled receipts are pruned after seven days on execution.

The `herdr-pane-disposal` feature advertises inspection; execution additionally
requires `herdr-pane-disposal-best-effort-v1` and the server's guard-mode opt-in.
The runner-only `GET /herdr/pane-disposals/previews/{previewId}` lets the server
acquire the existing standing Start locks for the immutable reviewed IDs. These
locks remain held across runner I/O, with no database transaction spanning it.
Pane acquisition/retirement uses key, workspace, then pane lock order; disposal
takes only the pane lock. No automatic supervision path initiates disposal.
Ordinary Stop/kill retains its existing attached-origin detach contract.

## 4. Where a pane lands

`HerdrPaneAllocator` is pure and deterministic. Within a workspace: **fill the lowest-numbered
Antiphon tab that has fewer than 4 live Antiphon panes; if none has a free slot, create a new tab.**

| Live Antiphon panes in the target tab | Decision |
|---|---|
| 0 (no such tab) | `tab.create` |
| 1 | split that pane **right**, ratio 0.5 |
| 2 | split the **first** pane **down**, 0.5 |
| 3 | split the last pane (stable `PaneId` order) **down**, 0.5 — converging on a 2×2 |
| 4 | `tab.create` |

**Operator tabs — tabs with no Antiphon panes — are never split into.** Gaps left by stopped panes
are not reflowed; the next launch refills them. **An existing workspace root pane is not an
allocator slot.** The allocator only sees live Antiphon panes; operator tabs stay unsplittable.

When Antiphon **creates** a workspace, the first launch uses `workspace.create`'s returned root
tab and root pane instead of the allocator's `tab.create` branch, then `tab.rename`s that new tab
to `PaneTitle`. Env is passed on `workspace.create` (same as `tab.create` / `pane.split`), **and
the launch script applies it again itself** (CARD-0341, below) — the herdr-side env only reaches
a shell herdr creates, never a reused one; if the
session cwd differs from the workspace cwd, the launch script prepends a quoted
`Set-Location -LiteralPath`. A later launch into that same owned workspace goes through the
allocator as usual. Reusing an untagged operator workspace never consumes its existing root: it
runs ordinary `tab.create` in that workspace.

Standing agents may pin an optional **workspace label** and **tab label** (`Agent.HerdrWorkspaceLabel` /
`HerdrTabLabel`, PATCHed as `herdrWorkspaceLabel` / `herdrTabLabel`). Null on create is default
placement; an empty string on PATCH clears the pin. The pin is agent-owned, never a pane/tab/workspace
ID, and takes effect on the next launch (saving does not move a live session). Card-spawn and pool
delegates ignore it. A named tab is dedicated: live named-launch sidecars reserve the whole tab from
the allocator. The runner must advertise `herdr-named-tab-placement` or public Start refuses
`herdr_refused` before enqueue. Public Start preflights `POST /herdr/placement/check` (read-only)
and maps occupancy/ambiguity/invalid to 409 with the runner's code **before** any session row or
queue mutation. A later occupant that arrives after an allowed preflight is a runner 409 and an
asynchronous Failed row — the HTTP response already returned cannot become 409. The runner
list is read first, so a silent runner answers `standing_resume_runner_unavailable`. Right after a stop
the old process can still hold the tab: a person's start is refused at once with `pane_occupied`, a single
automatic one (channel, compaction, provisioning) asks again for up to five seconds. A supervised restart does
not wait, because one tick restarts all agents: it is tried again after at most about five minutes, however long
the tab stays occupied. All those tries make one `StartFailure` incident per UTC day (and a new one after another
session has started) and do not count towards the continuity hold (CARD-2790). The check, pane
inspect, attach and pane disposal go to the desktop runner: `RoutingSessionRunnerClient` passes every
member on, pinned by `RoutingSessionRunnerClientForwardingTests` (CARD-2790). Workspace matching
stays token-first: a matching `antiphon-ws` token wins even if the override names another workspace.

Launch sequence: ensure workspace → **named tab pin, if configured, outranks last-pane** (CARD-0384)
→ otherwise resolve the target pane (CARD-0224: last-pane record for
this session id, or `ReusePaneOfSessionId`) → then either relaunch/adopt in place, use a freshly
created root tab/pane, or allocate (`tab.create` / `pane.split`, env on both) → `tab.rename` of a
created root only (to `TabLabel` when pinned, else `PaneTitle`) → `pane.rename` → `pane.report_metadata` → check the
pane shell is PowerShell → write
`<SessionLogPath>/herdr/<sessionId:N>.launch.ps1` (UTF-8 with BOM; one
`Remove-Item -LiteralPath 'Env:NAME'` per stale name on a relaunch, one
`Set-Item -LiteralPath 'Env:NAME' -Value '…'` per launch-env entry in ordinal order, optional
`Set-Location` prelude on a created root, then `& 'exe' @(args)` with any whole-argument
`$env:NAME` / `${env:NAME}` token resolved from the launch env before quoting — CARD-0341) → type
`& '<path>'` via `pane.send_text` + `pane.send_keys ["enter"]` → poll `pane.get` until
`Agent` matches the expected kind (`claude` / `grok` / `codex`) → `agent.list` → `agent.rename
<paneId> <slug>` (suffixed `-2`… if a live agent holds it; skipped, Warning, if the list or
rename fails) → `pane.process_info` for the child pid → write the sidecar → delete the script.

**Target resolution** (named pin first; then last-pane; operator tabs are still never split into):

| Priority / target state | Resolution |
|---|---|
| Existing launch guards fail or Herdr cannot be verified | Explicit refusal/error; no alternative backend or placement. |
| Resolve workspace | Matching `antiphon-ws` token; else unique untagged exact workspace label; else create managed workspace. Workspace override supplies the fallback/create label. |
| Tab label configured, no matching tab | Create one labelled tab at agent cwd, with one pane; if workspace was just created, name/use its returned root instead. Never allocator/split. |
| Tab label configured, exactly one single-pane match, idle PowerShell | Launch script in that pane, at agent cwd, applying current env and clearing only proven stale launch-env names. No new tab or split. |
| Tab label configured, exactly one single-pane match, one live expected-kind process with this session ID in argv | Adopt that process; type no launch script. |
| Tab label configured, foreign/unidentifiable/wrong-kind occupant or another session's claim | 409 `pane_occupied`; retain names and last-pane; never steal/fallback. |
| Tab label configured, duplicate label or tab not exactly one pane | 409 `herdr_tab_ambiguous` / `herdr_tab_invalid`; no mutation/fallback. |
| Selected named target disappears/moves before acquisition | 409 `herdr_pane_changed`; later attempt resolves names again. |
| No tab label, no valid last-pane | Existing new-workspace-root / allocator path; dedicated named tabs excluded from capacity. |
| No tab label, launched-origin idle PowerShell last-pane | Existing in-place relaunch. Attached-origin empty history does not authorize typing. |
| No tab label, matching live last-pane occupant | Existing exact-argv-ID/kind adoption. |
| No tab label, occupied last-pane | Existing 409 `pane_occupied`, record retained, no allocator fallback. |
| Typed launch detect timeout, target still only its verified shell | Preserve pane and write last-pane as CARD-0383 does; name pin survives regardless of pane loss. |

When adopting a running agent, the runner takes ownership of the pane only after saving the
sidecar. If `pane.rename` or `pane.report_metadata` fails or times out, the start returns the
error and leaves the agent, pane and any last-pane record in place for retry (CARD-2873).

A wrong detected kind or a non-PowerShell shell fails the launch
(existing catch kills then disposes); the script is left in place for diagnosis **with every
env value rewritten as `<redacted>`** and the `$env:` tokens unresolved (CARD-0341) — a secret
never outlives a failed launch on disk. An `agent.rename`
failure never fails the launch. **Never `agent.start`.** Target the rename by pane id, never
by name — a name target could resolve to another live agent.

**gkp gate (CARD-0341).** A launch whose arguments name `gkp.ps1` (the local llm-key-proxy Grok
wrapper) is refused **before herdr is contacted** — nothing allocated, renamed, or typed — unless
the launch env can route it: a resolvable project (`X_LLM_PROJECT`, or a literal `--project`
value), `GROK_BASE_URL`, and a dummy key (`XAI_API_KEY` or `GROK_CODE_XAI_API_KEY`). The runner
answers 409 `herdr_gkp_env_missing` naming the missing facts; the server stores that detail as
the session's `FailureReason`. Measured reason: a gkp launch typed into a reused pane with none
of these exits 2 or falls through to real grok.com OAuth / `cli-chat-proxy.grok.com` instead of
the local proxy. A missing `GROK_CLI_CHAT_PROXY_BASE_URL` is a Warning, not a refusal. The gate
keys on the wrapper file name, so pool `grok.exe` launches (#28) never trip it. Fix a refusal by
seeding the names on the agent's `launchEnv` or the project's `DefaultLaunchEnv` — never by
launching bare `grok.exe`.

**Grok rules argv gate (CARD-0382).** A Windows Grok launch whose effective `--rules` /
`--append-system-prompt` value contains CR, LF, or NUL, or more than 4,096 UTF-16 code units, is
refused **before a runner session is registered and before herdr is contacted**. The runner
answers 409 `grok_rules_argv_unsafe`. Whole-argument `$env:NAME` tokens are resolved with the
same semantics as the launch script before scanning, so a multiline env value cannot bypass
the guard. The gate keys on the request's Grok identity, not the executable basename. This
prevents the clap/argv crash; it does not make a multiline orchestrator bundle launch. Full
composed-rules delivery is CARD-0395.

**Grok native-session gate (CARD-0383).** A Grok launch whose argv carries `--resume <uuid>` /
`-r <uuid>` / `--resume=<uuid>` is refused **before herdr is contacted** unless
`GROK_HOME/sessions/*/{id}/` exists (any cwd encoding — the same bar attach uses). The runner
answers 409 `herdr_grok_native_session_missing`. A title-shaped `--resume` and every
`--session-id` pass through. The server is the primary decision: the same row launches
`--session-id <id>` (create) when the directory is missing; this gate is defensive of
server/runner `GROK_HOME` skew.

**Claude native-session gate and resume handling (GitHub #74).** A Herdr Claude launch whose argv
carries `--resume <uuid>` is refused before herdr is contacted unless
`{CLAUDE_CONFIG_DIR or ~/.claude}/projects/**/{id}.jsonl` exists. The launch environment's
`CLAUDE_CONFIG_DIR` comes first. Without the file, Claude would exit at once ("No conversation found")
and Herdr would close the empty pane. The runner answers 409 `herdr_claude_native_session_missing`,
and the server treats it as a missing resume target: continuity is held, and only an explicit fresh
start creates another conversation. Storage that can't be read is an I/O failure, not proof that the
file is missing. Three more Herdr Claude rules:
- A resume doesn't wait for the first-launch ready screen, because a resumed conversation never
  shows it.
- When automated startup input is withheld because the pane can't prove input custody, the session
  stays Running and the pane stays up.
- Before the interrupted-launch sweep kills a session, it reads the runner's accepted generation.
  When a newer generation is live, it leaves that pane alone.

**Resume readiness per kind (GitHub #187).** `LaunchReadinessPolicy` picks the readiness check a
launch runs from its agent kind, backend and resume mode. A fresh launch, a `Continue`/`New` launch
and every pty-host launch wait for the first-launch screen as before. A strict Herdr resume:
- Claude: no wait (GitHub #74 above).
- Grok: the resumed-conversation probe (`WaitForResumedReadyAsync`,
  `GrokStartupScreen.ClassifyResumed`). It is ready once a composer box has settled on screen, at
  any pane size and with history above it. Sign-in and trust still block, and a pane that never
  paints a composer still fails. The first-launch dashboard wants an empty conversation at a
  captured size, so resumed AlwaysOn Grok seats used to time out and have their panes killed.
- Codex: the first-launch screen until its Herdr resume screen is measured.

**Never call `tab.close`.** Herdr auto-removes empty tabs, and closing one ourselves was measured
to be the wrong move (probe P3). `KillAsync` also refuses to close a pane that has *unexpected*
foreground processes — anything that is not our recorded child or shell pid — and leaves it open.

## 5. Delivery

Herdr is **a different transport**, so it gets its own ceilings — not a `PtyBackend` value.
CARD-1022's Windows default-modern policy and UnixPty identity do not raise Herdr limits:
an unreachable or uncertain Herdr capability remains conservative (900 / 3 000 / 1 024).
`SessionDeliveryProfile` keys them on the session's `SessionBackend` snapshot:

| Ceiling | Herdr pane | (modern ConPTY, for comparison) |
|---|---|---|
| Brief inline max | 43 200 bytes | 43 200 bytes |
| Reply inline max | 14 400 chars | 14 400 chars |
| Oversize tripwire | 86 400 bytes | 86 400 bytes |

86 400 bytes is the largest body measured **exact, byte-for-byte, with zero ESC bytes in the
transcript record**, through one `pane.send_text` — single-write *and* paced (herdr 0.8.2 +
Claude 2.1.241, 2026-08-23). It is the edge of the evidence, not a measured cliff. CARD-0187
S3 probe D1 (2026-08-25) sent the same 43 200 B multi-line body into a **Grok** composer on
this lane: the UserPrompt record was **complete** (whitespace-free match), **joined newlines**
(CARD-0084: 43 200 sent, 42 666 recorded, zero ESC bytes), so the herdr numbers stay as they
are and `ForAgentKind` already zeroes Grok/Codex briefs. 86 400 B on Grok produced no record
within 60 s after that turn (inconclusive, not a measured lower cliff). Codex D1 did not run
this pass (CARD-0195 boot-prompt swallow after a 3.5 s launch-detect). No per-kind herdr
ceiling.

Two guards sit in front of that:

- The runner must still be **advertising `herdr`** in its live capabilities. No answer at all is
  *no evidence*, and falls back to the conservative inbox-conhost set (900 / 3 000 / 1 024) — over-
  spill and over-warn, never over-type. A runner that answers with a list that lacks `herdr`
  downgrades and logs why.
- Writes are `pane.send_text` for the body and `pane.send_keys ["enter"]` for the submit.
  **`agent.prompt` is deliberately never called** — probe S1 produced a false `agent_prompt_stalled`
  through it, and `HerdrClient` does not even wrap it.

The verdict is unchanged from the pty lane: **CARD-0055 transcript confirmation.** A delivery is
`Sent` only when a matching `UserPrompt` transcript row exists — a redraw is not evidence.

**`blocked` only defers.** When herdr's literal `agent_status` is `"blocked"` (a permission or
approval UI has the pane), the flush returns `Nothing` — **no attempt is charged, nothing is
parked, killed or retyped** — and the confirm loop withholds its re-press Enter. A `Mode:"Now"`
send gets a 409 telling the caller to try again when idle. Note that **`done` is not `idle`**: the
normal post-turn `agent_status` is `done`, and treating it as a fault is a mistake this lane
invites.

Herdr's own `pane.revision` measurably **stays flat across real turns** on 0.8.2 (0 of 3), so the
runner owns a **content-delta counter**: it bumps whenever the stripped visible `pane.read` text
differs from the last observation, and folds that into `LastSequence` alongside the revision
(`Math.Max`). Nothing may *require* `revision` to move. The single-session `GET /sessions/{id}`
refreshes both via `pane.get` + `pane.read`; without that refresh a screen-only fallback fails
`NoSubmitOutput` deterministically. The snapshot route serves its `pane.read` asynchronously on
both lanes under `PaneReadTimeoutMs` and never substitutes the mirror for a late read: a deadline
is 503 `herdr_unreachable`, which the server defers on (CARD-1365).

## 6. Restarts — the constraint that shapes everything

**A herdr session does not survive a herdr restart** as a live process. Antiphon's own `--resume`
path owns repopulation. When herdr restores the layout, the empty pane is still ours: the next
launch **relaunches in place** into that pane (CARD-0224). When the pane id is gone (a restart
that dropped the layout), the allocator opens a new tab — today's behaviour, unchanged. The
**exit** is still `Exited(HerdrRestartPresumedDead)`; only the subsequent launch changed.

**A *runner* restart is different** — the pane is still there, and adoption re-binds it, but only
on positive evidence. The bar (CARD-0056 transposed) is:

1. `pane.get` answers for the sidecar's `PaneId` — an unknown pane is a verdict, not a retry.
2. `pane.process_info` still lists our recorded `ChildPid` among the foreground processes.
3. `pane.read` actually answers.

All three ⇒ re-adopt. **Pane exists but our child pid is gone ⇒ `Exited("HerdrRestartPresumedDead")`**
— that is the restored-but-empty trap, where herdr restarted underneath us and recreated the pane
shell with nothing in it. A false adoption there would badge a dead session as live.

**Herdr unreachable is not a verdict.** The sidecar is left in place, the session is left
unadopted, and liveness retries. Deciding "dead" from "I could not ask" is exactly the failure this
codebase has paid for elsewhere.

Herdr adoption runs *after* transcript claims are restored and *before* pty-host adoption, all
inside the sweep that must finish before the runner's HTTP API starts listening.

## 7. Events

`HerdrEventPumpService` holds a long-lived `events.subscribe` stream (registered always, inert
unless `Enabled`; reconnects with 1→30 s backoff; recycles when the live pane set changes). Each
stream subscribes first and runs the baseline sweep once herdr acknowledges it; an `events_lost`
end resubscribes and sweeps again at once (GitHub #250, [Herdr versions](#herdr-versions-github-250-263)).
The measured `pane.agent_status_changed` stream event is **dotted** (CARD-0163 R9, 2026-08-26);
the pump also accepts the schema's legacy `pane_agent_status_changed` spelling.

**Every herdr event is a verification TRIGGER, never evidence.** Herdr 0.8.2 **replays historical
`pane_closed` events to every new subscriber** (measured, probe E5; 0.9 no longer does), so a pump
that trusted the event would re-kill sessions on stale closes at every single reconnect. The pump therefore re-runs
the full §6 adoption bar before recording any `Exited`.

A `blocked` → not-blocked transition only admits a durable idle request (CARD-1259).
The action worker re-checks stored working state and the blocked gate before delivery;
the status event never grants a delivery verdict or waits for the flush.

CARD-0163 also pushes the runner's file-ordered transcript verdict as display-only
`pane.report_metadata`: all sidebar state labels read `<herdr> · antiphon: <verdict>`, with
`antiphon-state` and `antiphon-as-of` tokens, TTL renewal, and an explicit exit clear. It never
calls `pane.report_agent`, so this label cannot change herdr's `agent_status`, delivery gate,
session state, or disagreement evidence.

**`HerdrStatusDisagreement` (incident kind 34)** fires when herdr's `agent_status` disagrees with
Antiphon's transcript-derived `IsWorkingAsync` for at least 10 minutes. It is **Warning, always** —
timeline-only unless the agent is channel-bound, with a pull-before-raise and no re-raise inside
the hysteresis window. There is no Error/Critical ladder, because herdr's detection is the same
screen-heuristic class as our own probes: disagreement is corroboration for a human, not a fact.
**It never kills, retypes, escalates or corrects.**

## 8. Failure modes at a glance

| Symptom | What it is | What to do |
|---|---|---|
| `409 herdr_refused` on create/PATCH/bind | `OpenCode` / `Raw` (or any unmapped kind) on herdr | pick `PtyHost`, or ClaudeCode / Grok / Codex |
| Session `Failed` with "Herdr launch refused…" | same Kind gate, hit at launch | the agent kind changed under the session; fix the pairing |
| Launch fails: detected `{actual}` where `{expected}` was expected | profile exe and agent Kind disagree | fix the pairing; the pane is torn down, script left for diagnosis |
| Launch fails: pane shell is not PowerShell | herdr default_shell is not `powershell`/`pwsh` | set herdr `default_shell`, or use PtyHost |
| Launch fails: detection timeout on an idle shell | `pane.get.agent` never became the expected kind; pane holds only PowerShell | pane is **kept** (last-pane + `SessionExited` `HerdrLaunchDetectTimeout`); next start relaunches in place. **Do not close the pane** — that is not a `HerdrPaneLeftOpen` incident. Script left redacted on disk. |
| Launch fails: detection timeout with a foreign/wrong-kind foreground | same timeout, but the pane is not an idle shell | pane is closed as before; script left redacted |
| `409 grok_rules_argv_unsafe` | Windows Grok `--rules` / `--append-system-prompt` has CR/LF/NUL or >4096 UTF-16 units | refused before herdr; no pane, no script. CARD-0395 owns a real transport |
| `409 herdr_grok_native_session_missing` | Grok `--resume <uuid>` with no `sessions/*/{id}/` under `GROK_HOME` | refused before herdr; last-pane kept. Next start creates with `--session-id` |
| `409 herdr_claude_native_session_missing` | Herdr Claude `--resume <uuid>` with no `projects/**/{id}.jsonl` under the Claude config dir | refused before herdr; the server holds continuity (GitHub #74) |
| Launch throws instead of falling back | herdr missing/stopped/wrong protocol | start herdr, or set `Enabled: false` and relaunch on `PtyHost` |
| Sessions `Exited(HerdrRestartPresumedDead)` in a batch | herdr restarted | expected; the next launch relaunches into the restored pane if it still exists, else allocates |
| Launch throws `pane_occupied` | last-pane is held by a foreign / unidentifiable process | free the pane (or attach, CARD-0213); the always-on backoff will retry the same pane, never a new tab |
| `409 herdr_refused` on attach | agent not on Herdr, kind unmapped, or runner lacks `herdr`/`herdr-attach` | pick another backend/kind, or restart the runner |
| `409 session_active` on attach | the agent already has a live session | Stop (or Detach) first |
| `404 herdr_pane_not_found` | pane id unknown to herdr | `herdr pane list` |
| `409 herdr_pane_unoccupied` | `pane.get.agent` is null | the pane has no detected agent |
| `409 herdr_kind_mismatch` | pane's agent ≠ the Antiphon agent's kind | attach a grok pane to a Grok agent |
| `409 herdr_pane_foreign` | 0, ≥2, or a non-family foreground process | same kill-safety as `KillAsync` |
| `409 herdr_pane_bound` | live session, sidecar, or another id's last-pane claims it | Stop/detach the holder |
| `409 herdr_native_id_unknown` | Grok with no `--session-id` and silent `agent_session` | relaunch with `--session-id` |
| `409 herdr_transcript_not_found` | Grok id known but no `sessions/*/{id}/` under `GROK_HOME` | the grok is on another home/machine |
| `409 herdr_pane_changed` | pid or native id changed between inspect and attach | inspect again |
| `409 session_id_taken` | native id is another agent's session or a card session | pick another pane |
| `503 herdr_unreachable` | herdr is down | start herdr |
| Deliveries silently deferring | `agent_status == "blocked"` — an approval UI has the pane | answer it in the pane, or attach and clear it |
| Ceilings suddenly 900/3 000/1 024 | the runner is not advertising `herdr` | check `SessionRunner:Herdr:Enabled` and `GET :17204/capabilities` |
| `HerdrStatusDisagreement` Warning | corroboration hint only | look at the pane; nothing is auto-corrected |
| Empty tabs accumulating | not ours — herdr auto-removes them | do not add a `tab.close` |
| herdr agent is `<slug>-2` | another live agent (often the previous incarnation's pane) holds `<slug>`; nothing is stolen | look at `herdr agent list`; the Warning names the holder pane. Close or rename the holder if you want the unsuffixed name back on the next launch |

### Supervision hold and explicit recovery (CARD-0388)

Cardless, non-pool AlwaysOn Herdr agents pause after three consumed terminal failures in the
PaneClosed / ChildGone / DetectTimeout family. `Supervision:HerdrFailureLimit` defaults to 3
and accepts 1–10. The separate general restart/backoff counter keeps its existing semantics.
The durable Herdr streak consumes each persisted `(sessionId, StartedAt)` once, after the launch
queue releases the attempt. A typed NonQualifying terminal outcome resets the streak; null
evidence, pre-row refusals and operator/policy exits do not count or reset it. Ten minutes of
observed Running (the configured `HealthyUptimeResetMinutes`) resets an unheld streak. Starting
time, a ready banner, and a successful enqueue are not healthy uptime.

Attention and the agent badge show **Herdr retries paused**, the count and last typed cause.
The hold survives restart, incident pruning, the Attention lookback, Stop/attach, backend changes,
and turning AlwaysOn off. It issues no kill/close RPC and preserves the timeout shell and last-pane
hint. It is separate from user suspension and the liveness latch. The hold is authoritative state;
its Error incident is timeline history, not a new alert or chat publisher. A channel inbound for a
held dead agent is dropped through existing drop reporting, with one `ChannelReplyLost` incident
per hold episode (`FailureReason=HerdrSupervisionHeld`), without starting, rerouting, or posting a
start notice. Read transcript-confirmed delivery evidence before assessing any other turn.

Inspect the failed session and retained pane, repair the cause, then click **Retry and resume** or
POST `/api/agents/{id}/start` with `{"resetHerdrFailureHold":true}` (optionally `"fresh":true`).
An ordinary dead-agent Start returns 409 `herdr_supervision_held` before latch clearing,
composition, model/provider checks, or named-placement preflight. Explicit retry consumes the old
outcome, clears the Herdr hold/count/healthy timestamp, retains the dedupe pair, and records a
timeline acknowledgement. This acknowledgement commits even if a subsequent normal guard refuses
the launch. It bypasses no rules, quota, provider or placement guard. An already-live Start remains
idempotent and does not acknowledge the hold, even with the flag. Three new qualifying failures
hold again; automatic callers never supply the flag.

### Recovery after a server outage (GitHub #188)

The server cannot see a seat die while it is down: an attempt that ended during an AppHost outage is
recorded Failed by the first reconciliation (or replayed runner exit) after the server comes back.
`ServerBootClock` (`server/Application/Core`) holds this process's start time and
`Supervision:ServerOutageCatchUpMinutes` (default 10, 0 turns the rule off, at most 1440). An attempt
that started before this server process and whose `EndedAt` (when the server recorded the end) falls
inside that window **ended while the server was down**. For a Herdr seat that attempt:

- is consumed as `LastHerdrFailureKind = ServerUnreachable`: it neither counts toward the Herdr hold
  nor resets the streak, so the hold never trips on an outage;
- is charged to the general ladder as `Infrastructure` (pacing only; never a failed resume, so it
  does not feed `RepeatedResumeFailure` or the automatic-fresh exception);
- gets the ordinary supervised restart: a non-fresh Start, which resumes the prior session id. Its
  Crash incident says it ended while the server was down. No `resetHerdrFailureHold` is needed.

A seat whose native history is missing (a resume refused with the Grok/Claude native-session-missing
code, `RestartFailureKind.ContinuityUnavailable`) is held as `NativeSessionMissing` and never retried
or started fresh; the hold's evidence and its Attention row (**Native conversation history missing:
held, not retried**) say so in plain words.

**Recover AlwaysOn seats on demand.** `POST /api/operator/always-on/recover` (operator token; no
BYOA scope) with `{"dryRun":false,"resetHerdrFailureHold":true}` (both optional, those defaults)
walks every AlwaysOn Herdr seat in creation order and returns one row per seat
(`AlwaysOnSeatRecoveryPolicy`): `running` / `starting` / `suspended` (left alone),
`held-native-session-missing` (held now when the current session proves it, never retried),
`held-continuity` (another continuity hold: decide on the agent page), `no-prior-session` (never
fresh-started), `resumed` (Start with `resumeSessionId` = the prior session; a Herdr hold is
acknowledged unless `resetHerdrFailureHold:false`), `would-resume` (dry run), `refused` (the 409 code
and message; never followed by a fresh start) or `failed`. It never kills a session. The CLI is
`scripts/antiphon recover-always-on [--clear-stale-restart-lock] [--dry-run] [--keep-herdr-holds]`:
it checks the restart lock first (below), then `/health`, then calls the route and prints each seat.
`scripts/antiphon apphost-restart-lock [--clear]` reports the lock alone; see
[apphost-runbook.md](apphost-runbook.md#stale-restart-lock-github-188).

The migration adds nullable typed evidence and hold state plus a zero-default counter; historical
rows retain null evidence. A current unsafe Windows Grok rules request is distinguished by
`grok_rules_argv_unsafe` before any pane RPC or session row; a detect failure has a pane and typed
terminal evidence. The September 5 incident cannot be retrospectively attributed from its null
evidence: its argv and process output were not captured. CARD-0388 does not provide multiline
Grok rules transport (CARD-0395).

### Standing-orchestrator ownership

Declare one primary per **project/channel role**, with explicit full agent IDs and channel IDs.
Keep its standby stopped and unbound unless a distinct active role is documented. Multiple
AlwaysOn agents sharing a cwd remain supported; cwd, backend, display name, slug suffix, channel
silence and pane position do not establish ownership. `ChatChannel.AgentId` is the routing record.

1. Read agents, provider/external channel identities and bindings, active card/task responsibilities,
   and session/transcript evidence. Record role, full agent ID/name, backend, channel IDs,
   primary/standby and decision date in the owning project's tracked operations document. Put an
   unresolved ownership choice on the card's decision revision/Attention, never in generated
   `docs/cards/` files.
2. Preserve the currently verified working channel owner while repairing the Herdr seat. The
   historical fallback candidate was `PredictionMarkets-Orchestrator` (ID prefix `0c83e820`,
   Grok/PtyHost); `PM-Orchestrator-Grok` (`2ee02f40-7b6d-48b1-96fc-c4344c651910`, Grok/Herdr)
   was the standby candidate. These historical identities neither prove current bindings nor
   authorize changing them. Resolve the full current IDs; do not recreate agents from this note.
3. Before launch, deploy from the main checkout under the bootstrap procedure, apply the migration,
   and verify the actual loaded server and CARD-0384 named-placement runner versions. Health alone
   is insufficient. Configure the intended Herdr seat with workspace label `PredictionMarkets`
   and tab label `Orch`; inspect token precedence and the resolved workspace. Keep the retained
   timeout shell. Resolve any unsafe Grok rules refusal through CARD-0395 or a verified supported
   configuration without dropping mandatory bundles or silently changing backend.
4. Explicitly retry the repaired, unbound standby. Verify the actual Orch pane, no specialist split,
   sustained Running through the health window, and transcript identity. Before any chosen channel
   handover, settle outstanding work/replies, explicitly change the single binding, read it back,
   and verify an authorized real inbound turn's UserPrompt and routed reply.
5. Record the result and stop/unbind the previous owner after a handover. Otherwise retain the
   working primary and document the repaired seat as standby. Stop alone is insufficient for a
   channel-bound standby because inbound can start it again. No delete or cwd uniqueness rule is
   needed. Code-stage verification sends no live channel messages and changes no live owner.

## 9. Deferred / out of scope

S4b shipped display-only `pane.report_metadata` labels and client badges for herdr's existing
screen-derived status. `pane.report_agent` remains explicitly rejected: its lifecycle-authority
takeover would overwrite S3's blocked signal and turn S4 disagreement into a tautology. Pane/
workspace/tab ids stay out of the database.

## See also

- [agent-kinds.md](agent-kinds.md) — `SessionBackend` is a **separate dimension** from
  `PtyBackend`; never touch `PtyBackendPolicy` to change lanes.
- `docs/investigations/2026-08-21-herdr-s1-spike-CARD-0120.md` — the original spike.
- `docs/superpowers/plans/2026-08-23-card-0160-*`, `*-0161-*`, `2026-08-24-card-0162-*`,
  `2026-08-24-card-0164-*` — the build slices, with their measurements.
- `.antiphon/card-0160-probe-results.md` — live probes P1–P6 against a real herdr.


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #28

- **An attached herdr pane is never counted, never closed and never pid-killed — Stop detaches.** CARD-0213 binds a standing agent to a pane Antiphon did not launch (`POST /api/agents/{id}/attach-herdr`). The sidecar `Origin` is `attached`. The allocator skips those panes (they are not a slot to `pane.split`), `KillAsync` / `TryKillOrphanedChild` / `KillPendingHerdr` never `pane.close` or kill `ChildPid`, and an attached exit writes no last-pane record. Stop on that agent drops the sidecar and clears metadata; the operator's TUI keeps running.

### Preserved Gotcha #60

- **Herdr agent name is `Agent.Slug` applied at every launch, tab/pane title is `Agent.Name`, and the two are independent** (CARD-0211 / CARD-0225): herdr forgets the agent name when that occupant exits, so the runner re-applies the sanitised slug (`[a-z][a-z0-9_-]{0,31}`) via `agent.rename` after detection. The title the operator sees is `agent.Name` (never the TUI profile `DefinitionName` — one profile serves many agents). A live holder of that slug is never renamed out from under; the new pane is suffixed `-2`… and a Warning names the holder. `agent.list` failure skips the rename (cannot prove the name is free). An agentless session is not renamed and falls back to `DefinitionName` for the title. No schema / sidecar field.

### Preserved Gotcha #61

- **A herdr relaunch after pid loss targets the pane we already had** (CARD-0224): exits that leave the pane standing retire the sidecar to `<SessionLogPath>/herdr/last-pane/<sessionId:N>.json` instead of deleting it. The next launch of that id (supervisor resume, or a `Fresh` fallback via `ReusePaneOfSessionId`) relaunches into an empty PowerShell pane or adopts a live process whose argv names our session id. A foreign occupant **refuses** the launch (`pane_occupied`) — never falls back to the allocator, never steals. `pane.close` success and `PaneLeftOpen` still plain-delete. Codex never carries a session id in argv, so an occupied Codex pane is always refused. CARD-0497 adds `node`/`node.exe` to the Codex executable family so Herdr occupancy recognizes the real child; a family name alone still never adopts a foreign Node process. Do not put pane ids in the database.

### Preserved Gotcha #62

- **Herdr session backend is opt-in and does not survive a herdr restart** (CARD-0160): `SessionBackend.Herdr` is a separate dimension from `PtyBackend` (never touch `PtyBackendPolicy`). Default is `PtyHost`. Refused at create/PATCH, channel-bind, and launch-time for unmapped kinds — never silently remapped. CARD-0186 lifted the AlwaysOn and channel-bound refusals. CARD-0187 lifted the Kind refusal for Grok and Codex; OpenCode/Raw stay refused; herdr launches type a launch script, never `agent.start`. Pane/workspace/tab ids live in the runner sidecar `<SessionLogPath>/herdr/<sessionId:N>.json`, not DB columns. On runner restart: adopt only when `pane.process_info` still lists our `ChildPid` AND `pane.read` answers; a restored-but-empty pane (herdr restarted underneath) is Exited(`HerdrRestartPresumedDead`) — never false-adopted. Empty tabs are auto-removed by herdr (do not `tab.close`). `SessionRunner:Herdr:Enabled` defaults false; capabilities advertise `"herdr"` only when enabled. Live probes P1–P6 recorded in `.antiphon/card-0160-probe-results.md`.

### Preserved Gotcha #63

- **Herdr delivery uses the same CARD-0055 transcript-confirm verdict; ceilings are per-session; `blocked` only defers** (CARD-0161): `SessionDeliveryProfile` keys ceilings on `AgentSession.SessionBackend` (`DeliveryBackend.HerdrPane` — never a `PtyBackend` value). Herdr envelope measured 86 400 B exact via `pane.send_text` (2026-08-23). Never call `agent.prompt` (S1 false `agent_prompt_stalled`). Literal `agent_status=="blocked"` → `FlushResult.Nothing` (no attempt charged); confirm-loop re-Enter withheld while blocked (CARD-0141). Note **`done` ≠ `idle`** — normal post-turn state is `done`. Single-session GET refreshes herdr `LastSequence` via `pane.get` (otherwise screen-only fallback fails `NoSubmitOutput` deterministically). Event pump is S4 (CARD-0162).

### Preserved Gotcha #64

- **Herdr events are verification triggers, never evidence; disagreement is a Warning row only** (CARD-0162): herdr 0.8.2 REPLAYS historical `pane_closed` to every new `events.subscribe` (measured E5; 0.9 starts live and the pump subscribes before its sweep, GitHub #250), so a pump that trusted the event would re-kill on stale closes at every reconnect — `HerdrEventPumpService` re-runs the §6A bar (`pane.get` + `process_info` vs sidecar `ChildPid`) before any Exited. The measured status wire name is `pane.agent_status_changed` (dotted, CARD-0163 R9, 2026-08-26; legacy underscored schema spelling accepted); S4b pushes `state_labels` only, never `pane.report_agent`. `HerdrStatusDisagreement` (34) is Warning, timeline-only unless channel-bound, 10-minute hysteresis + pull-before-raise; it never kills, retypes, or escalates. Blocked-exit only admits a durable idle action; its worker re-checks stored working state and the S3 blocked gate before delivery (CARD-1259). The status badge is a corroboration hint, never a verdict.

### Preserved Gotcha #65

- **Unobservable-baseline delivery: transcript-first with a wall-clock floor; herdr advance is the runner content-delta counter, never herdr's revision** (CARD-0164): a session with zero `TranscriptEntries` no longer skips CARD-0055's confirm loop for a sequence-only verdict — it polls for the FIRST matching `UserPrompt` past `UtcNow − UnobservableBaselineConfirmClockToleranceSeconds` (CARD-0056's BootConfirmClockTolerance shape; null timestamps never confirm), with `CatchUpTranscriptAsync` pulls interleaved, and only at the deadline falls back to today's screen-advance → `Delivered` / nothing → `NoSubmitOutput`. Herdr's own `pane.revision` stays sticky on 0.8.2 across full turns; `HerdrPaneChild` owns a monotonic content-delta counter folded into `LastSequence` alongside revision. `LateConfirmAttemptedMessagesAsync` covers null-baseline attempts via the same wall-clock floor (closes the WhenIdle double-type). Mode:Now gets a `PostFailureConfirmGraceSeconds` pull-and-recheck before 409 for `NoSubmitOutput`/`NoTranscriptRecord` only (never `NoComposerEvidence`). **Never-weaken:** no fix here may make an actually-failed delivery easier to mark Sent — `PromptSubmissionMatch` identity/completeness stay untouched.
<!-- CARD-0254 preserved source ends -->
