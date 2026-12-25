# Herdr and Codex extraction: done so far, and what is next

**Owner decision (2026-12-01):** Herdr and Codex each live in their own project(s), with their own tests that run only
when someone is testing that integration. The rest of the app reaches them only through an interface.

**Status:** in progress, slices 13b, 15, 16, 17b and 18 done. Herdr is done apart from small leftovers (the runner
row R1, the runtime constructor's `HerdrClient?`; the server `lane-fallback` rows); its tests now have the real-vs-fake
contract suite of row 17b, and Codex has its own (row 18). The two-tier test rule (our-side tests on fakes in the
main suites, rare real-vs-fake contract suites for the tool itself) is written down in
[testing-and-build.md](../../testing-and-build.md#external-tools-fakes-and-contract-suites-owner-direction-2026-12-04).
The real rows of both suites have not run yet. Next step: run them once against herdr 0.9.5 and the installed codex,
then fix any fake that differs. Codex has finished its server
interface stage (one SQL-filter row stays) and its session-runner stage (`ICodexRunnerBackend`; the code builds as
`src/Antiphon.SessionRunner.Codex`, two rows stay). Its other projects: `src/Antiphon.Agents.Pty.Codex` holds the
Codex screen detectors, and `src/Antiphon.Server.Codex` holds the server Codex code, including (slice 13b) the Codex
integration itself; Server.Core and Server.Runners no longer name or reference any Codex project. The static
defaults (`AgentKindIntegrations.Default`, `.RunnerDefault`) are filled before first use by
`CodexAgentKindRegistration` (row 13b below).

**Why it started:** the trace of rc chunk `antiphon-ordinary-all-group-73` (7.6 min) showed 424 of its 434 s were tests
that run one at a time. Herdr and Codex classes were part of that (`HerdrAlwaysOnChannelParityTests`,
`CodexStartupDeliveryTests`; about 119 s between them).

## Where things are now

| Area | State on master |
|---|---|
| Tests | Opt-in manual suites `herdr` (`tests/Antiphon.Herdr.Tests`, 704 tests) and `codex` (`tests/Antiphon.Agents.Codex.Tests`, about 290 tests). Neither is in `defaultSuites` or the nightly or rc `requiredSuites`. Their live/headed gates stay catalogued in `tests/live-lanes.json`. |
| Herdr, server | Reached only through `IHerdrLane` (`server/Application/Interfaces/IHerdrLane.cs`). The code builds as `src/Antiphon.Server.Herdr`. Guard: `tests/Antiphon.Tests.Invariants/HerdrBoundaryGuardTests.cs`, with 9 `lane-fallback` rows. |
| Herdr, session runner | Reached only through `IHerdrRunnerBackend`. The code builds as `src/Antiphon.SessionRunner.Herdr`; shared types are in `src/Antiphon.SessionRunner.Abstractions`. The runner implements `IHerdrRunnerHost` and `IHerdrRunnerSession`, and holds each session's Herdr state opaquely as an `IHerdrRunnerSessionState` (slice 16). Guard: `HerdrRunnerBoundaryGuardTests.cs`, with 1 row (R1, the runtime constructor's `HerdrClient?`). Builds and passes on Linux. |
| Codex, server | `IAgentKindIntegration` / `IAgentKindIntegrations` (one integration per agent kind; `NeutralAgentKindIntegration` for kinds with no special behaviour) covers adapter creation, launch composition, endpoint projection, delivery evidence, usage parsing, CLI-version display, the model ladder (`CodexModelLadder`), runner admission, pinned-instruction support, the TUI catalogue row, specialist support, the runner sign-in preflight and credential custody, the Herdr transcript format and the runner version-line parse. Guard: `CodexBoundaryGuardTests.cs`, which counts Codex types and `AgentKind.Codex` branches; 1 row left (the EF composerless-recovery filter). Projects (slice 13): `src/Antiphon.Server.Codex` (`CodexAdapter`, `PhoneHomeCodexQuotaRunnerProbe`, `CodexCliProbeDescriptor`, by link; since slice 13b also the Codex integration and its helpers, moved there; layer `Codex -> Core, Runners`) and `src/Antiphon.Agents.Pty.Codex` (the Codex screen detectors, by link). |
| Codex, session runner | Reached only through `ICodexRunnerBackend` (slice 14): the Windows launch policy and launch refusals, the CLI-version probe, transcript tailing, the rollout probe, the auth probe and resume detection; `CodexRunnerComposition` holds the DI lines. The code builds as `src/Antiphon.SessionRunner.Codex` (slice 15; the former `Codex*.cs`, `ICodex*.cs` and `A2A/`); the shared transcript, event-hub, input-log, auth-probe and adoption-gate types moved to `.Abstractions`. The runner implements `ICodexPhoneHomeSettings` and takes `ICodexQuotaProbe`. Guard: `CodexRunnerBoundaryGuardTests.cs`, with 2 rows (the runtime's probe parameter and property; `PhoneHomeSettings.CodexQuota`). |

Owner docs: [Herdr boundary](../../herdr-sessions.md) (the "Herdr boundary" sections) and [Codex boundary](../../agent-kinds.md)
(§6). The interface exception for provider/backend boundaries is recorded in [project-context.md](../../project-context.md) rule 2.

## Slices on master

| Slice | Commit(s) | What |
|---|---|---|
| 0 | `3aca1140f5` | `CodexBootPointerCanaryTests` made OptIn and rc-excluded (it started real codex in every lane). Neutral names: `TuiResponseAnalyzer`, `LaunchEnvTokens`, `NativeResumeGuard`. Stale `layers.txt` row removed. |
| 0b | `d72aa0a440` | Generic shell-child helpers moved from `HerdrTestProcess` to `tests/Shared/TestShell.cs`. |
| 1 | `b5f8717dfa` | `Antiphon.Herdr.Tests`, the manual `herdr` suite (37 files from SessionRunner.Tests). |
| 2 | `c25e807be2`, `62daf9c2de` | `Antiphon.Agents.Codex.Tests`, the manual `codex` suite (35 files from five projects). The live-lane gate scan covers both new assemblies. |
| 3 | `e015eec326` | `IHerdrLane`: pairing, supervision hold, failure evidence. Boundary guard. |
| 4 | `29acf0ed37` | Launch options, placement lock, reconciliation alert clock, status corroboration. The guard covers the Herdr wire types. |
| 5 | `3b65bcb1d5` | Attach/inspect and delivery-unreachable behind the lane; allow-list emptied. |
| 6 | `7106184af8` | `src/Antiphon.Server.Herdr` project and the Herdr layer in `layers.txt`. |
| 7 | `2f16fae88d` | `IHerdrRunnerBackend` in the session runner; `SessionRunnerRuntime.cs` 5,542 → about 2,500 lines. |
| 8 | `25fa74b28b`, `e68745e1d3` | `src/Antiphon.SessionRunner.Herdr` and `.Abstractions`. |
| 9 | `214042bc2b`, `f69de15da7` | `IAgentKindIntegration`: adapter creation and launch composition (the duplicated Codex launch block now lives once). Kind-neutral `StartupFailureReason.Merge`. |
| 10 | `d1358ce512` | Endpoint projection, delivery evidence, usage parsing, CLI-version display. The guard counts `AgentKind.Codex` branches. |
| 11 | see `git log --grep "slice 11"` | Model ladder (`CodexModelLadder`), runner admission, pinned-instruction support, TUI catalogue row, specialist support. Allow-list 26 → 5. |
| 12 | see `git log --grep "slice 12"` | Runner sign-in preflight (`RunnerAuthProvider`, `RunnerAuthProbeEnabled`, `RunnerSignInRequired`; the method is now `RefuseUnauthenticatedRunnerSignInAsync`) and credential custody (`RunnerRefusedCredentialEnvNames`, `RunnerHome`), Herdr transcript format (`TranscriptFormat`), runner version-line parse (`RunnerVersionLine`). Allow-list 5 → 1 (the F row stays: it is an EF query, and moving it would change the SQL). |
| 13 | see `git log --grep "slice 13"` | `src/Antiphon.Agents.Pty.Codex` compiles by link `CodexAccountBootstrap`, `CodexDetectors`, `CodexPointerComposerEvidence` and `CodexStartupReadiness`; `CodexWorkingIndicator` and `CodexOutputText` moved verbatim into `CodexScreenSignals.cs` and stay in Agents.Pty (`SubmitEvidence` and `TuiResponseAnalyzer` use them). `src/Antiphon.Server.Codex` compiles by link `CodexAdapter`, `PhoneHomeCodexQuotaRunnerProbe` and `CodexCliProbeDescriptor`; new layer `Codex -> Core, Runners`, `Host -> Codex`. The rest of the Codex server code stays (see row 13b). |
| 14 | see `git log --grep "slice 14"` | `ICodexRunnerBackend` in the session runner (Codex-specific, the shape of slice 7's `IHerdrRunnerBackend`): `CodexWindowsLaunchPolicy`, launch refusals, the CLI-version probe, `CodexTranscriptTailer`, `CodexRolloutProbe`, the auth probe and Codex resume detection; `CodexRunnerComposition` for the DI lines. Guard `CodexRunnerBoundaryGuardTests` with 4 rows (R2 the runtime's probe parameter and property; R7 the quota probe, outside this slice). No code moved project. |
| 15 | see `git log --grep "slice 15"` | `src/Antiphon.SessionRunner.Codex` (git mv of every runner `Codex*.cs`/`ICodex*.cs` file and the Codex-only `A2A/` folder, with the `A2A.AspNetCore` package). Moved down to `.Abstractions`: `ITranscriptTailer`, `TranscriptNormalizer`, `TranscriptEntries`, `TranscriptClaimRegistry`, `SessionInputLog`, `TerminalTranscriptCompletion`, `TerminalSeatReleaseObservation`, `PhoneHomeProcessIdentity`, `PhoneHomeAdoptionGate`, `RunnerWorkspaceNoFollowDelete`, and verbatim cuts `SessionRunnerEventHub`, `IProviderAuthProbe`, `TempSweepNative`. Ports `ICodexPhoneHomeSettings` (implemented by `PhoneHomeSettings`) and `ICodexQuotaProbe` (the dispatcher's quota read). Allow-list 4 → 2. Registered as slice 8 did (sln, rc categories, runner area, DaemonBuildCheck closure, P-RUNNER-CODEX and P-SHARED). |
| 13b | see `git log --grep "slice 13b"` | `git mv` into `src/Antiphon.Server.Codex` (namespaces unchanged): `CodexAgentKindIntegration`, `CodexLaunchArgs`, `CodexModelLadder`, `CodexDeliveryEvidence`, `CodexUsagePanel`, `CodexCliObservation` (from Core) and `CodexRunnerAgentKindIntegration`, `RunnerCodexAdapter`, `CodexSubmitConfirmation`, `CodexStartupCaptureStore` (from Runners). The two static defaults became registries filled before first use: `AgentKindIntegrations.Default` (launch forms) and the new `.RunnerDefault` (the adapter factory's fallback; `CodexRunnerAgentKindIntegration.Registry` is gone), filled by `CodexAgentKindRegistration.RegisterDefaults()` from a server module initializer, `AddAntiphonRunners` and a module initializer linked into the four test assemblies that build services by hand (`tests/Shared/CodexAgentKindTestRegistration.cs`). A Codex lookup before registration throws; other kinds answer Neutral as before. `RunnerCodexAdapter` keeps using `RunnerTerminalSession`/`TranscriptTurnBaseline` through Runners' existing `InternalsVisibleTo`. Server.Core and Server.Runners dropped their Agents.Pty.Codex reference; Server.Core.Tests and Server.Runners.Tests reference Server.Codex. Guard: the integration types joined `CodexTypes` and a new test keeps the moved files out of `server/` (allow-list unchanged at 1). P-SERVER-CODEX widened to the provider.codex sets, `e2e.remainder`, `server.core`, `server.runners` and `tests.tui` (the files left `server/`, which was a full run); session-launch area and `impacted-classes.json` paths; catalog hash, policy hash and `LiveLaneInputDigest.Pinned` resealed. Layer edges unchanged. |

| 16 | see `git log --grep "slice 16"` | Herdr per-session runner state. `HerdrSessionState` (Herdr project) behind a fourth port, `IHerdrRunnerSessionState`, which `RunnerSession` holds opaquely in `_herdrState`; it replaced `_pendingSidecar`, `_retiredHerdrSidecar`, `_herdrPlacement` and `_onHerdrPaneSetChanged` and carries the pane child's inputs. The object is immutable and the reference is assigned where those fields were written (launch/attach top, the adoption publish under `_gate`, the two factories). The surface refresh, liveness bar, verified stamp, orphan close and pending kill moved verbatim into `HerdrSessionState`; their locked statements are session callbacks on `IHerdrRunnerSession` (`FoldPaneSequence`, `StampHerdrVerified`, `CompletePendingAsExited`). The launch, attach and adoption bodies stay in the session (`StartPaneAsync`, `AttachPaneAsync`, `AdoptPaneAsync`, one shared exit handler); the backend's Herdr-typed calls are default members of `IHerdrRunnerSession`. The host factories take the state instead of sidecar and placement. Allow-list 9 → 1 (R1, the runtime constructor's `HerdrClient?`). No lock added or moved; no project or file membership change the selection catalog sees (no reseal). Needs its independent review. |

Each slice was built and focused-tested before its push. The safety-critical ones (7, 9, 10, 11) also had an
independent read-only review against the parent commit, and none of those reviews found a behaviour change. Land-graph
refresh and `chore(impact)` commits follow each slice that needed them.

## What is next

| # | Slice | Scope | Risks and checks |
|---|---|---|---|
| 17a | Inventory of Herdr/Codex tests (done) | Owner direction 2026-12-04: one shared behavioural contract suite per integration runs against both the real tool and its fake; our-side tests stay on the fake in the main suites. Findings: no `Antiphon.Tests` class launches real herdr except four opt-in real-only canaries (`Claude`/`Codex`/`GrokHerdrRealCliStubProxyCanaryTests`, `GrokRulesHerdrAcceptanceTests`); the four live classes in `Antiphon.Herdr.Tests` had fake twins under other names whose assertions were not shared; `FakeHerdrServer`'s `pane_closed` replay, revision stickiness and error codes were never checked against real herdr. | None (no code). |
| 17b | Herdr real-vs-fake contract suite (see `git log --grep "slice 17b"`) | `IHerdrContractTarget` (real: an owned `herdr --session <unique> server`, skipped like the live classes; fake: `FakeHerdrServer`). `HerdrContractTests` ports the named-tab placement and label-follow live probes (both live classes deleted); `HerdrWireContractTests` adds rows for the `pane_closed` replay, sticky revision, modelled error codes, subscribe rejection and `pane.process_info` shape. The Codex and Grok Herdr canaries move to `Antiphon.Herdr.Tests`; the Claude one and `GrokRulesHerdrAcceptanceTests` stay (DB harness). How to run: [herdr-sessions.md](../../herdr-sessions.md) "Contract tests". | The real rows are unverified until first run against real herdr; a red real row means fix the fake. Reseal the catalog, policy, live-lane input and legacy exclusion digests. |
| 18 | Codex real-vs-fake contract suite (see `git log --grep "slice 18"`) | `tests/Antiphon.FakeCodex` (`fakecodex`): `--version`, the `-c` provider overrides, a trust dialog, the measured composer (paste burst, LF kept, CRLF doubled, empty Enter a no-op, a large typed burst holding the first Enter, `disable_paste_burst`), a wrapped composer render and thread-item rollout rows (`task_complete`), calling the provider (FakeLlmApiServer) for its reply. `CodexContractTarget` (fake: fakecodex; real: the installed codex, gated as the real-CLI stub-proxy lane, `ANTIPHON_CODEX_EXE` for a candidate) over the stub provider, session runner and production `RunnerCodexAdapter`. `CodexContractTests` (trust, adapter round trip, `--version` incl. `CodexVersionChild`) and `CodexComposerContractTests` (the canary composer facts, the production first-Enter submit, pointer composer evidence). `CodexAdapterIntegrationTests` and `CodexComposerCanaryTests` deleted (every assertion is a row); `CodexBootWedgeProbeTests`, `CodexCommandLengthSessionTests` and the real methods of `CodexRealCliStubProxyCanaryTests` moved to `Antiphon.Agents.Codex.Tests`; the B_agent method is `CodexProviderEndpointProjectionTests` on FakeCodex (main suite); `CodexBootPointerCanaryTests` stays (database queue). How to run: [agent-kinds.md](../../agent-kinds.md) "Codex contract tests". | The real rows are unverified until first run against real codex; a red real row means fix the fake. Catalog, policy, live-lane input and legacy exclusion digests resealed. |

Small items that are not slices:
- About nine services name the concrete `HerdrLane` in constructor fallbacks (the `lane-fallback` rows). Removing them
  means changing hand-built test harnesses (54 for `AttentionService`).
- A few static helpers read `AgentKindIntegrations.Default` while DI-built services use the injected registry. Both give
  the same answers today, but a future integration registered only in DI would be missed by the static sites. Since
  slice 13b a new integration project must also register through `AgentKindIntegrations.RegisterDefaults` (and add its
  kind to `AgentKindIntegrations.IntegratedKinds`, so a missed registration throws).
- Slice 13b still needs its independent review and, before pushing, the land-graph refresh (csproj changes).
- `SessionMessageQueueService` still names Grok in the judge-from-composer check, because Grok has no integration yet.
  Claude and Grok integrations would also take over their own launch arms.

## Lessons from the run

- Land path:
  - **The land-graph audit refuses `<Using Include>` items in a csproj** (`action=refuse reason=property-or-construct`).
    Put extra implicit usings in `GlobalUsings.cs`.
  - **csproj or sln changes need** `scripts\antiphon.cmd land-graph-land-refresh --base <start sha>` and an approved
    `land-graph-audit --check` before pushing. The refresh runs on Windows here.
- Rebase:
  - **Rebase, then build before pushing:** CARD-1729 ports often edit the same services (`AntiphonComposition.cs`,
    the specialist seats).
  - **A rebase can stop on a conflict.** Never run commit steps unattended after `git rebase`; check
    `git status` for "rebase in progress" first.
- Tests:
  - **One test class per invocation in the runner test projects:** a parenthesised alternation filter matched 0 tests
    there.
  - **Policy registry edits reseal three identities:** the policy hash (`live-lane-emit-policy-hash`),
    `LiveLaneInputDigest.Pinned` (`live-lane-input-digest`) and `NativeLinuxPolicyWitness.LegacyExclusionDigest` (the
    failing `Shipped_legacy_digest_is_pinned…` test prints the value).
  - **The live-lane gate scan reads a fixed project list** (`LiveLaneGateScan.Projects`). A new test assembly with
    live gates must be added there, or its gates drop out of `tests/live-lanes.json`.
  - **Environment-only failures on the HP laptop:** `NativeResumeGuardTests.Claude_unreadable_native_storage…`
    (elevated session); `UnixPtyArgvAdmissionTests` (Unix-only). Both pass in the Linux container.
- Process:
  - **A build-slot invocation can hang idle** (0 CPU, no child) after the laptop sleeps. Stop it and retry once.
  - **Review the delivery and launch paths independently.** Slices 9–11 each had a review of the moved code against
    the parent commit. It found one latent difference (the startup-failure merge), which was fixed before landing.

## Open questions for the owner

1. In production, attaching to an existing Herdr pane sends workspace key `"none"` (since CARD-0213; the attach-only
   resolver is not registered). It is preserved as-is. Should production resolve a real key?
2. `ReleaseGatePlatformTests.LinuxOnlyWindowsExclusionPolicy` fails on master (C1323 markers-and-rows-agree, rows from
   `5cc7794530`). That is unrelated to this work and needs its own Debug fix.
