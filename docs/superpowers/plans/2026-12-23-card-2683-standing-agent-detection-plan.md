# CARD-2683 A · Make failed and held AlwaysOn agents visible

Plan · 2026-12-23 · [Investigation, piece A](../../investigations/2026-12-23-card-2683-standing-agent-recovery-detect-failed-always-on-agents-recover-without-a-second-record-back-up-native-conversations-hotfix-activation.md) at `27d445035e6533df3e4cc900bf1ffd28c1616424`. TestDesign follows separately.

An operator opening the dashboard should immediately see **which agent needs help, why, and what to do next**. For the incident in the report the line would read “school-revision · Native conversation history missing. Restore and verify the original history, then choose Retry after repair.” The link opens that same agent. Keep the line visible until the condition clears. Send one Error through normal alert intake for the current problem, even if nobody opens the page.

Measure from committed state. With healthy services at defaults, target the first successful refresh and enabled supervision sweep, within **two minutes** for dashboard visibility and alert intake. The cockpit agent list refreshes every 5 s, Attention every 15 s, Needs me every 30 s and supervision every 10 s, plus work and query time. An eligible channel normally gets the next due grouped send. Allow up to one 5 min throttle interval plus the 15 s flush tick after intake, about 5 min 25 s from detection input with a 10 s sweep and negligible work. Time the three boundaries separately. Zero configured destinations means zero channel sends.

## Ground truth

Paths below use `Services` for `server/Application/Services` and `Data` for `server/Infrastructure/Data`. Observations were made on December 23 at 18:54–19:01 UTC. They describe that inspection only.

| Card assumption | Evidence at the base | Consequence |
|---|---|---|
| A failed agent disappeared from Attention. | Three of ten AlwaysOn agents were Failed, all held. For `0713b081-10b8-4ec2-8ebd-296e885b38f3` the 15:34:11 UTC hold was `NativeSessionMissing` after a retry. Its decision ranked **859 of 874** Error-or-higher items. Capacity exhaustion ranked 28 and the earlier refusal incident 837. `AttentionService.cs:281,364,2021` sorts by severity and oldest first. | Promote the current actionable condition within Error. Keep the history and Critical ordering. |
| Failed and held mean the same thing. | `Data/AttentionStore.Feed.cs:414` selects non-null continuity and Herdr holds even after Stop, disabling AlwaysOn or incident pruning. Failed alone has no equivalent rule. A missing session, idle status or pending retry alone proves no hold. | Cover Failed without a state row. Preserve the existing hold rows independently of the narrower new paging rule. |
| The first feed rows reach every operator quickly. | The filtered GET took 56.865 s. An earlier unfiltered request exceeded 25 s. The optional `home/cockpit/Overview.tsx` takes six Broken or odd rows. Default `teamHome/NeedsMePane.tsx` collapses Fleet. `NeedsMeService` omits fleet data for restricted viewers. | Keep the cockpit independent of the expensive feed. Surface the operator's existing fleet results above the fold on team home. |
| The launch failure already alerted. | `AgentSessionService.cs:533` records a hold. `StandingContinuityState.HoldAsync` keeps the first held time, can change session/reason, clears the schedule and records Info. `AgentSessionLaunchQueue.cs:55,131` skips the interactive Error for `ContinuityUnavailable`. Supervision returns before normal crash escalation. | Detect committed state, including a pre-existing hold. Leave the launch suppression and transactions alone. |
| One new alert path can cover everything. | `AgentSupervisorService.cs:673–775` already stages an Error incident and `AutomaticFreshAlertedHoldAt` for refused or exhausted automatic Fresh, then raises after commit. `AlertService` saves before publish and routing. Even `TryRaiseAsync` with an existing ID can publish again. | Keep the existing Fresh owner. Suppress repeated calls for the other cases before publishing. |
| An Error means somebody got a message. | All eight inspected channels had null `alertMinSeverity` and digest off. `ChannelAlertStore.ListEligibleSinksAsync` requires a qualifying threshold. `ChannelAlertRouter.TryRouteAsync` can succeed with zero sinks. `IncidentPageStore` pages Critical incidents. Historical thresholds and receipts are unknown. | Explicit operator opt-in. No severity inflation, direct provider call or routing change. |

## Decisions

### D-1 · Identify one current problem per physical agent

Add one pure rule in `server/Application/Core/StandingRecovery.cs` over the agent and optional supervision state. It supplies the primary kind, safe reason and next step, time/session, and alert identity. All consumers use this rule. A second classifier in TypeScript or a scan of recent incidents would disagree after retention or a restart.

* Require `AlwaysOn`, a non-pool record and no explicit `Suspended` flag. An intentional stop should stay quiet. Existing continuity and Herdr feed rows remain accessible even when this test fails. Scope follows the brief. Ordinary standing agents with AlwaysOn off get no new signal.
* In order, select `ContinuityHeldAt`, `HerdrFailureHeldAt`, a surviving `LivenessLatchedAt` (still blocks automatic starts under CARD-1156), then `Agent.Status == Failed`. Any hold qualifies regardless of status. Missing supervision is valid for Failed. No dependency on a live session, card, board, restart time, incident, persistent pointer or queued work. Idle, capacity wait, suspended supervision and an absent runner alone are quiet.
* Reuse `StandingContinuityDecision` and `HerdrSupervisionHeld`. Keep both independent evidence rows if both exist, mark only the primary, and mention both holds before advising action. Never add a third generic failure. Use a new `StandingAgentUnavailable` Error for plain Failed and the legacy latch. Use actual hold time or, for Failed, `Agent.UpdatedAt` as an ordering hint only. Parse an optional persistent GUID safely. Preserve `OpenAgent`, adding `OpenDrawer` only with a session ID. Recovery clears the pin on the next successful read. Clearing a hold while still Failed must still show Failed.
* Leave all starts, automatic recovery, supervision settings, queue decisions and release rules unchanged. No new liveness probe, waiting session or input deadline.

### D-2 · Give the operator one safe action

Use `StandingContinuityText.Headline` in `server/Application/Core/AlwaysOnSeatRecoveryPolicy.cs` for continuity. Keep the existing native-history wording and reason names in Attention and the existing Herdr attempt count and failure kind. Keep the evidence field and existing actions. Supply the same short actionable sentence to summary, marked headline and alert. Link to `/agents?agent=<agent-guid>` as handled by `client/src/features/agents/AgentsPage.tsx` and `StandingSessionRecovery.tsx`. This is navigation only. Do not offer a second record, automatic Fresh or an unverified retry.

| Stored reason | One-line guidance after the reason |
|---|---|
| `NativeSessionMissing` | Restore and verify the original history, then choose Retry after repair. |
| `TargetMissing` | Use Resume previous conversation to select verified history owned by this agent. |
| `TargetIncompatible` | Check agent kind and working directory against the original, then retry after repair. |
| `OwnershipUnproven` | Verify ownership before selecting a previous conversation. |
| `RepeatedResumeFailure` | Inspect Incidents, repair the repeated failure and retry after repair. |
| `AutomaticFreshRefused` | Inspect outstanding work and deliveries, resolve the blocker and review recovery on this agent. |
| Missing or unknown continuity reason | Inspect the held conversation and verify its history before choosing recovery. |
| Herdr failure / legacy latch | Repair the named Herdr failure before Retry and resume / inspect the old boot hold and verify the session before manual start or attach. |
| Failed with no hold | Say Failed, no recorded hold. Inspect Incidents and fix the cause before Start if still down. With a scheduled retry show its UTC time and advise checking that attempt first. |

Use bounded single-line text. Put a clipped display name and unambiguous agent identity in the alert title or prefix. Fit reason, action and agent link in the first 200 detail characters consumed by `ChannelAlertRouter.Format`. Retain typed agent/session fields and the specialized Fresh audit identifiers in stored detail. Exclude raw evidence, exception output, paths, prompts, deliveries and environment values from the new copy. Never infer history deletion or a particular launch cause from Failed alone.

### D-3 · Keep the signal visible without another poll

* Append `StandingAgentUnavailable = 75` after `BlockedAged = 74` at this base, preserving all wire numbers. Use existing nullable `AttentionItemDto.ConditionKey` with `standing-recovery:<agentId:N>` on the selected row only. Sort by severity descending, marked first within Error, then the current oldest-first rule. Preserve unrelated ties, counts before severity filtering, other evidence, historical incidents and the Critical floor. No new task, decision, dismissal store or writes on GET.
* Add an optional trailing `string? StandingRecovery = null` on `AgentSummaryDto` and its optional TS equivalent. Derive it from the already batched agent/supervision reads. Display all affected agents on `/cockpit` above project, suggestion and preview limits, including narrow screens. One wrapping link per ID. Use the existing `useAgentList` query key once at the page boundary and share its result with desktop. No wait for Attention, selected project, task data or optional Overview. Omit already displayed recovery rows from the six-row preview. Leave other rows intact.
* On `/`, partition the authorized `data.fleet` using the marker before collapse or category sorting, both ordinary Needs me and optional Needs you. Show these links before other items, leave remaining items in their original groups and preserve counts. Reuse one small link list. No fleet fallback fetch for restricted viewers. Empty, absent and old-server data render no extra group. An expiring toast or a larger preview alone would still miss the reported failure.

### D-4 · Use the current supervisor and durable alert rows

Observe committed facts once at the start of an enabled `AgentSupervisorService.TickAsync`, before the runner probe can return early. The existing hosted loop awaits each tick. Keep the count of supervision actions and outage refusal unchanged. No new timer, GET side effects, speculative sends inside `HoldAsync`, or extra runner calls.

1. Fetch candidates in one detached left join of Agents to AgentSupervisionStates. Include both existing hold sets, plus AlwaysOn Failed and legacy latches. Use the same read for Attention, observation and pruning. Filter the SQL superset through D-1. The left join keeps a Failed agent lacking supervision. This replaces the two existing hold scans in Attention. Keep the existing Herdr evidence lookup confined to that feed.
2. Keep `TryStageFreshHoldAlertAsync` and `RaiseFreshHoldAlertAsync` the sole alert owner for `AutomaticFreshRefused` and `AutomaticFreshConsumed && RepeatedResumeFailure` on a continuity hold. Share that predicate. Prepend D-2 guidance to their existing post-commit alert, preserving the incident, marker, savepoint, key, queue IDs and Started warning. Do not replay a previously marked hold. Leave the specialized launch and per-attempt error contracts intact.
3. For everything else use `supervisor:standing-recovery:<agentId:N>:<kind>:<episode>`. For a hold use the stored UTC hold ticks, typed reason and held session ID where present. A different cause or target at the same timestamp is a new actionable problem. For Failed use stored `LastHealthyAt` UTC ticks or a fixed initial sentinel. This separates failures after observed live recovery. Exclude tick time, state updates, backoff, counters and scheduled retry changes. Stay within `Alert.DedupKeyMaxLength`.
4. When keys exist, read existing matching `Alerts.DedupKey` values in one indexed set query (`IX_Alerts_DedupKey_CreatedAt`). Call the established `IAlertService.RaiseAsync` once per missing key with Error, supervisor source and D-2 content. An alert row is the receipt for **intake**, including with zero sinks. An unsaved alert remains eligible next sweep. Isolate non-cancellation observation failures from supervision and other agents, log bounded identifiers and propagate cancellation. Never reuse a failed tracked write in later work. No second check before send. The supported writer is the single serialized supervisor.
5. During existing alert retention, exclude the active generic keys from the delete alongside the existing pending disk protection. Use the same classifier and key builder. After resolution normal retention applies. Otherwise a six-week hold would alert again after the default 30 days. This costs one set read per prune and at most one protected receipt per eligible agent. A process-local set, the channel throttle, or retrying the same alert ID would allow repeats across process or throttle boundaries. A new ledger, migration or distributed lock is unnecessary here.

## Implementation slices

### S1 · Commit and push the failing examples

Put V-1–7 in `tests/Antiphon.Tests/Application/C2683StandingRecoveryTests.cs`, namespace `Antiphon.Tests.Application`, Integration. Seven unparameterized methods. Use real application entry points, store queries and fresh scopes. Assert enum names and serialized optional fields without compiling against future symbols. Seed IDs and state directly except where the real hold or staging sequence matters. Use the existing `AgentSupervisionTests.BuildHarness` with isolated `TestDbFixture` database, fake runner and mutable UTC. Follow `StandingRestartEscalationTests.Audit.cs` for Fresh. Use `AttentionServiceFixture` with the same isolated database. For delivery, replace the harness null router with `ChannelAlertRouter`, real sink store, shared throttle, `AlertDigestFlusher` and the fake messaging client from `AlertRoutingTests`. Never contact a live channel.

| ID | Method | Behavior and red witness at the base |
|---|---|---|
| V-1 | `FailedWithoutState` | An AlwaysOn Failed agent with no supervision, incident or pointer appears exactly once with an agent link and the fallback step. Currently absent. Include pending retry, legacy latch, ordinary idle, pool, suspended and AlwaysOn-off controls. |
| V-2 | `HeldReasonsAndSummary` | Hold with `StandingContinuityState.HoldAsync`, remove incident history and read both surfaces twice. Cover the reason table, empty evidence, absent session, both holds, non-Failed held and disabled hold. Require the new matching summary and primary guidance, preserved independent evidence/actions, no write, and removal on clear. Summary absent today. |
| V-3 | `RecoveryRanksFirstWithinError` | Mix a Critical, a recent marked hold, an older unrelated Error and tied ordinary rows. Check order, counts and Critical-only floor using the real feed. Currently the older Error wins. Check the candidate statement count for one and several rows with the existing command counter. |
| V-4 | `ExistingHoldRoutesOnce` | Use an old native hold, fake runner infrastructure failure, enabled supervision and an eligible test channel. Invoke one tick and flush, then repeat past throttle and rebuild services on the same DB. Require one durable Error, one published event and one actual formatted fake send with a safe complete action and link. Currently absent. Verify one probe, zero launches and unchanged state. |
| V-5 | `RetentionAndRearm` | Sweep a plain failure and a hold. Vary counters, rebuild, prune beyond retention and sweep again. Require stable receipts. Resolve, observe healthy state, re-fail, replace the held target/reason at fixed time and later create a new hold. Require one new intake per changed episode and ordinary pruning of inactive keys. Currently no first intake. |
| V-6 | `NoDestinations` | Cover zero qualifying sinks with null and Critical-only rows, plus disabled global routing. One stored Error per eligible episode, no sends after repeat or later channel opt-in alone, unchanged channel values and no warnings promoted. Currently no stored detector Error. Include disabled supervision and a failed write followed by a successful sweep. |
| V-7 | `FreshHasOneOwner` | Refusal with unresolved deliveries and exhausted automatic Fresh retain one specialized Error each across ticks and rebuild. Require the new action before character 200 and retained audit IDs, no payload or generic duplicate. Current detail lacks the step. |

Use `client/src/features/attention/C2683StandingRecovery.test.tsx` for V-8/9 with the render and API fixtures in `home/HomePage.test.tsx` and `teamHome/TeamHome.test.tsx`. Add V-10 to `client/src/features/attention/attentionVisuals.test.ts`. Three individual Vitest cases, future wire fields supplied through fixtures. Keep gates clean at red.

| ID | Exact case name | Behavior and red witness |
|---|---|---|
| V-8 | `C2683_cockpit` | Render the real cockpit with delayed Attention and a different selected project. Require all seven summary links and guidance, including narrow layout, independent of Overview. Resolve the 874-item feed with the matching row at position 859, then refresh to healthy. No duplicate preview or stale link. No pinned list today. |
| V-9 | `C2683_team` | In the same-sized fixture the marked row at 859 is visible before expanding Fleet or choosing a category, once, with the correct target. Exercise both views and a null fleet. Today the item is buried. |
| V-10 | `C2683_visual` | Require the new wire name in `ALL_KINDS` with a registered visual and useful hint. Today `visualOf` returns “Unknown kind”. Also check Broken grouping and the exact existing agent URL even without a session. Those two fallbacks already work. |

Run CP-1 and CP-2 against the pushed tests-only SHA. Confirm each named assertion fails for the stated gap. Missing results, fixture crashes, compilation, typecheck and lint failures do not prove red.

### S2 · Commit and push the implementation together

| Area | Files and edits | Coverage |
|---|---|---|
| Shared rule and reads | Add `server/Application/Core/StandingRecovery.cs` and `server/Infrastructure/Data/StandingRecoveryQuery.cs`. Replace `ListContinuityHoldsAsync` and `ListHerdrFailureHoldsAsync` in `server/Application/Interfaces/IAttentionStore.cs` and `Data/AttentionStore.Feed.cs` with the shared candidate read. Expose it and bulk alert key lookup through `IAgentSupervisorStore.cs` and `Data/AgentSupervisorStore.cs`. Keep query composition in Infrastructure. | V-1–6 |
| Feed and list | Update `server/Application/Dtos/AttentionDtos.cs` and `AgentDtos.cs`, `Services/AttentionService.cs` and `AgentService.cs`. Return detached supervision states from `IAgentStore.LoadSupervisionAsync` in `server/Application/Interfaces/IAgentStore.cs` and `Data/AgentStore.cs`. Move its existing DTO mapping intact to AgentService for list and detail so D-1 can also see the legacy latch. No extra summary reads or new detail fields. | V-1–3 |
| Alert intake | `Services/AgentSupervisorService.cs` and `server/Infrastructure/Supervision/AlertDigestFlushHostedService.cs` per D-4. Preserve existing router, store retention exceptions, thresholds and settings. | V-4–7 |
| Web client | `client/src/api/attention.ts`, `agents.ts`, `client/src/features/attention/attentionVisuals.ts` and its test's `ALL_KINDS`, plus `attention/StandingRecoveryList.tsx`, `home/HomePage.tsx`, `home/cockpit/Overview.tsx`, `teamHome/NeedsMePane.tsx` and `teamHome/NeedsYouList.tsx`. Supply the pinned rows from each page's existing authorized data. | V-8–10 |

Use [architecture principles](../../architecture-principles.md). Removing the rule would leave independent alert, feed and summary decisions. Removing the shared query would duplicate candidate joins for Attention, observation and prune. Keep both small. No new bus, hosted service, configuration or route. Run CP-3 and CP-4 on this clean pushed SHA.

### Existing tests affected

[CARD-1782 impacted-classes table](../../../tests/impacted-classes.json). `scripts/antiphon impacted-classes --path <prospective-paths> --json` matched these five kinds. This inventory identifies contracts to preserve for rc. The Code rows stay limited to the new tests.

| Table kind or direct caller | Impact |
|---|---|
| `contracts` and `attention-action-contract` | `ContractSnapshotTests.Page_story_contracts`, `UnmarkedWaitingContractTests`. Optional agent summary field and appended kind only. Preserve old constructors, JSON names, values and actions. Check `AttentionKindWireTests` and the client's exhaustive list. No endpoint or route change. |
| `input-delivery-uncertainty` | `AttentionServiceTests.rows_are_ranked_by_severity_and_then_oldest_first` uses ordinary rows. Keep their relative order. Preserve `StandingContinuityAttentionTests`, `HerdrSupervisionAttentionTests`, `C2441UnboundReviewAttentionTests` and `AttentionApiTests` expectations. |
| `persistence-model-checks` and `layering-guard` | `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`, `C1729LayeringGuardTests` and Phase9 Attention, Agent and AgentSupervisor store tests. No schema, index or migration change. |
| Alert and supervision callers | `StandingRestartEscalationTests.C510_S3_refused_fresh_hold_raises_one_error_alert` checks exactly one Error and audit IDs across rebuild. Preserve `AgentSupervisionTests`, `AlertPersistencePostgresTests`, `AlertRoutingTests` and `C1677DiskAlarmTests` pending disk protection. |
| Statement budgets | `StandingBootStatementBudgetTests.C1156_Attention_and_pruning_statement_budgets` measures its own boot command slice and incident pruning. Leave those and `C0318_Remote_stalls_do_not_add_per_session_refinement_counts` unchanged. Preserve a single runner list per feed and zero GET writes. No operation labels, remote script functions or existing budget changes. |

### Guards and positive controls

One production mutation per guard. Each row names its exact S1 test through the ID. TestDesign will bind the setup, assertion and expected failure. All 13 are `higher-tier-required` while `binding-missing`. Bind after Code per [mechanical PC contract](../../mechanical-pc-contract.md).

| Guard | PC | Case | Single compiling break | Expected observable → mutant |
|---|---|---|---|---|
| G-1 Failed without state | PC-1 | V-1 | Require a supervision row in the candidate join | first Failed row count 1 → 0 |
| G-2 Intentional suspension | PC-2 | V-1 | Remove the suspension exclusion in D-1 | suspended Failed pin count 0 → 1 |
| G-3 Held reason wins | PC-3 | V-2 | Select plain Failed ahead of continuity for an agent with both | summary names native history and Retry after repair → generic failure |
| G-4 Current attention priority | PC-4 | V-3 | Drop the recovery sort key | first Error is current hold → old unrelated Error |
| G-5 Sweep independent of runner | PC-5 | V-4 | Move observation below the failing runner probe | persisted native Error count 1 → 0 |
| G-6 Eligible channel gets the step | PC-6 | V-4 | Drop the recovery action from generic alert detail only | formatted fake send contains Retry after repair → missing |
| G-7 Durable suppression | PC-7 | V-5 | Omit active-key exclusion at retention | held receipt immediately after prune 1 → 0 |
| G-8 New failure re-arms | PC-8 | V-5 | Replace the Failed identity's healthy time with a constant | post-recovery distinct Failed keys 2 → 1 |
| G-9 Zero sinks still record once | PC-9 | V-6 | Ignore the bulk receipt set on repeat | same-key rows after two sweeps 1 → 2 with no delivery |
| G-10 Fresh has a single sender | PC-10 | V-7 | Allow an already marked Fresh refusal through generic intake | agent Error count on next sweep 1 → 2 |
| G-11 Cockpit independent of cap | PC-11 | V-8 | Slice summary warnings to six | visible distinct links 7 → 6 |
| G-12 Operator home independent of collapse | PC-12 | V-9 | Pass the whole fleet into the collapsed group and no rows into the pin list | visible matching link before expansion 1 → 0 |
| G-13 Recognizable recovery row | PC-13 | V-10 | Return the unknown visual for the new kind in `visualOf` | named recovery visual → “Unknown kind” |

Run these only in the separate post-land SourceLanding Mutation stage. For each control use a fresh baseline, edit production, rebuild red, restore exact bytes even on failure and rebuild green. Server filters are `/*/*/C2683StandingRecoveryTests/<exact method>` using the method above. Client controls select only the indicated V-8/9 or V-10 file and one exact anchored full test name with `-t`. Bind paths, full names, hashes, variants and evidence on the verified landing. Require one selected and executed per phase, exits 0/1/0 and failures 0/1/0 at the named assertion. Infrastructure or build failure, zero tests, skipped target and extra failures are inconclusive. Keep raw results and restoration evidence external to the snapshot. No snapshot commits or pushes.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). No product build or test in Plan. These are measured proxies for future rows. TestDesign should refine the estimates.

* **Server CP-1/3, Integration.** [CARD-2605 measurements](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds), Dec 18–21, Debian 12, 24 CPUs, load 2.61–56.01, analyzers off. Build p95 774.51 s across 301 samples. Driver p95 148.49 s and paired p95 877.47 s across 91 green rows of 6–12 results, paired median 547.74 s, p95 run `20261220-005420-72c5`. Slot waits p95 60/120 s. Budget 26 min coupled row/build, target 5 min driver, 30 min execution and 36 min hard wall including admission. This rounds twice paired p95 up from 29.25 min.
* **Typical server row 10 min.** Allow 8 min native build, 20 s discovery, 10 s PostgreSQL readiness, 15 s migration/template, 15 s isolated clones and seed, 35 s bodies, 10 s teardown and 15 s host overhead. Target subsecond pure cases, 2–5 s warm integration and up to 12 s first case. Share one PostgreSQL fixture, model and migrated template per session. One independent clone, clock and fake services per case. Rebuild scopes on that same clone for persistence. Run independent clones concurrently and each transition sequence serially. Use fake UTC, committed rows and explicit flush calls. No sleeps or live AppHost, runner, provider, browser, channel or CLI.
* **Client CP-2/4, Vitest.** [CARD-2601 measurements](2026-12-18-card-2601-plan.md#performance-budget), 24 gated commands on Debian 12, 24 CPUs, load 4.3–61.8, median 91 s, p95 193 s, run `20261217-015609-d8b9`. Admission p95 390 s. Set 7 min execution and 20 min wall. Typical 3 min includes 40 s dependency setup, 110 s typecheck/lint, 25 s transforms/jsdom and 5 s cases plus cleanup. Share module setup and isolate renders, query clients and mocks. Keep 874 cheap wire objects in the client only. Small ordered pairs suffice for SQL.
* **Work and recording.** `Antiphon.Tests` builds the existing Server, Core, Persistence and referenced projects once per SHA. No dependency changes. At most one cold build, then incremental reuse. Seven cases share each build. Both client files share gates. Per test on Linux and Windows estimate 0/0/0 child starts in setup/product/teardown and 0 s launch cost. Count build, test host and client tools once per row, roughly 6–8 client tool/worker starts or up to 5 s on slow Windows. No spawn limiter required. Use key sets and a single partition per list. Doubling agents should double classification work. A per-agent rescan of alert history or the feed would risk quadratic work. Measure one candidate query and at most one receipt lookup per sweep independent of agent count, plus existing per-new-alert writes and routing. Test no new per-agent reads on the summary.
* Keep new-case, phase and Windows budgets provisional under CARD-1404. Record red and green and up to three comparable routine rc runs per OS without new selections. Retain SHA, host/load, admission, discovery, build, phases, category, command counts, bounded external DB, file, process and HTTP spans, TRX and client logs under ignored `.antiphon/checkpoints/<run-id>/`. Record unmeasured time separately. Keep existing per-case guards and calibrate to about twice measured p95. Refer any individual selection, batch or run projected or observed over 30 minutes for Debug with phase evidence before repetition.

### Checkpoints

Closed list, **Any lane** for all four rows. `GET /api/runner-defaults` (revision 2) and `GET /api/session-runners` showed eligible Linux and Windows capacity. No OS dependency or host pin. One foreground invocation per row on a clean pushed HEAD. One isolated server build and exact class filter per server row, one gated command and exact three-case selection per client row. No existing `C2683StandingRecoveryTests` prefix or `C2683_` case matches in the source roster. No OR or suffix expansion.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2683-red/` | standing-server-red | `/*/Antiphon.Tests.Application/C2683StandingRecoveryTests/*` | V-1–7 | 7 executed, 7 named assertion failures, 0 skipped | 7 | 30 |
| CP-2 | S1 | n/a | standing-client-red | `pwsh -NoProfile -File scripts/test-client.ps1 -TypecheckProject client/tsconfig.app.json -LintPath client/src/features src/features/attention/C2683StandingRecovery.test.tsx src/features/attention/attentionVisuals.test.ts -t C2683_ --reporter=verbose` | V-8–10 | gates clean, 3 selected, 3 named assertion failures, exit 1 | n/a | 7 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2683-green/` | standing-server-green | `/*/Antiphon.Tests.Application/C2683StandingRecoveryTests/*` | V-1–7 | same 7 passed, 0 failed or skipped | 7 | 30 |
| CP-4 | S2 | n/a | standing-client-green | `pwsh -NoProfile -File scripts/test-client.ps1 -TypecheckProject client/tsconfig.app.json -LintPath client/src/features src/features/attention/C2683StandingRecovery.test.tsx src/features/attention/attentionVisuals.test.ts -t C2683_ --reporter=verbose` | V-8–10 | gates clean, same 3 selected and passed, exit 0 | n/a | 7 |

Use CP-1 and CP-2 for S1. Substitute CP-3 and CP-4 respectively for S2. The client command uses the cross-platform `test-client` launcher. Keep native `bin/` and `obj/`. The build IDs separate receipts.

```sh
plan=docs/superpowers/plans/2026-12-23-card-2683-standing-agent-detection-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 26m --total-timeout 30m --total-timeout-override-reason "CARD-2683 single server row at twice paired p95 of 877.47 seconds" --hard-wall-timeout 36m
scripts/antiphon checkpoints run --plan "$plan" --rows CP-2 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 7m --total-timeout 7m --total-timeout-override-reason "CARD-2683 single client row at twice p95 of 193 seconds" --hard-wall-timeout 20m
```

Rows acquire their own build slots. On exit 75 use the printed wait command until terminal. Exit 4 means unrun. Preserve unedited CHECKPOINT lines, counts, SHA and the client exit footer. No selection expansion or source edits during a run.

### Cost

* **Ordinary Code floor 74 min** from `EstimatedMinutes`, 30 + 7 + 30 + 7, plus authoring and expected admission. Typical execution 26 min, 10 + 3 + 10 + 3. Each invocation is independent. The measured overrides above replace 90/21 min imported row limits and 70/30 min derived totals. Allow 6/13 min extra admission headroom respectively.
* **Post-land Mutation floor 400 min** for 13 separate controls. PC-1–10 at 12 min per forced server build and exact case, PC-11–13 at 3 min per gated client case. Budget 129 min each for baseline, red and restored green, plus 13 min total edit/restore. No assumed batching savings. **Combined floor 474 min** before authoring, binding, reports or waits. No Mutation work in Plan or Code.

## Activation and operator action

This document and a later master land do not activate detection. Ship the server and rebuilt client together through the qualified rc process in [the orchestration guide](../../orchestration-loop.md). No runner rollout or migration. Check `/health`, `/api/version` against the active checkout's full SHA and `land-v2`, and the served bundle via `scripts/antiphon client-mode --status`. Compare current `/api/agents` candidates with the dashboard and `/api/attention?minSeverity=Error`. Observe an existing affected agent across two refreshes and sweeps if available, including one saved Error per new episode. Record an empty roster honestly. Never manufacture a live failure. Roll back via the previous qualified server and bundle if required.

**Only the operator** can choose a monitored destination. In Channels set its Alerts threshold to **Error+** or **Warning+** with global `Alerts:RoutingEnabled` on (default true). Digest alone is insufficient. Leave every channel, digest, throttle and global setting untouched by this work. To receive first-sweep alerts, opt in before activation. Verify delivery by a channel receipt when there is an eligible real event. Report intake, routing eligibility and actual delivery separately.

## Known issues and boundaries

* Detection samples durable current state. A failure entirely between reads can be missed. An intervening recovery without a changed `LastHealthyAt` can coalesce two plain failures. A first observed live start can change that value before sustained health. A new hold after a plain failure can produce a second, more specific alert. Clearing state concurrently with observation can leave one stale alert until the next refresh. No repeat path, Git or hash checks for unsupported outside writers under [the ownership model](../../project-context.md#threat-model-operator-decision-2026-11-29).
* The single hosted sweep is the sender. Concurrent independent server writers could race the non-unique receipt lookup. Alert persistence does not guarantee delivery across process loss, failed routing, disabled supervision, no sinks or a later opt-in. The existing Fresh path still requires its normal staging opportunity and can consume its marker before delivery. Do not replay historical refusals. The dashboard remains available independently of routing. Slow or failing requests can exceed the refresh target. Time actual reads at activation.
* Piece A changes detection alone. Pieces B–E own same-agent repair and delivery authority, native-history backup, hotfix activation machinery and the recovery runbook. No agent creation, start, reset, release, channel edit, native history access or live deployment in this plan.
