# CARD-2615 · Keep bundle hashing inside the retire-temp proof exchange

**Hash each new graph once on the desktop.** Carry that digest and the identity of each staged file to the final control. The control still verifies every repository and reads the approved origin live.

Apply `7ad25826` completed both exchanges. The first repository took 7,942 of 8,000 ms, leaving 58 ms. Hashing the second copy of the 170,044,895-byte bundle alone took 6,448 ms. The host retained all four volumes. These measurements come from CARD-2615. The desktop's `7ad25826-apply-controls.jsonl` and `7ad25826-verification.txt` were unavailable in the runner mirror.

## Ground truth

Inspected at `799c614a9a2e2997bf3af8cd9abc69bb04d92d49`. Line numbers below refer to [C1609Coordinator.cs](../../../scripts/lib/Antiphon.Nightly/C1609Coordinator.cs) and [C1609HostProof.cs](../../../scripts/lib/Antiphon.Nightly/C1609HostProof.cs).

| Card assumption | What the code does |
|---|---|
| Two repositories share one bundle. | [C1609Coordinator.cs:521–563](../../../scripts/lib/Antiphon.Nightly/C1609Coordinator.cs#L521) groups graph creation by origin hash. [C1609HostProof.cs:1056–1071](../../../scripts/lib/Antiphon.Nightly/C1609HostProof.cs#L1056) gives each repo a different proof name, rewrites its repo line and **copies** the bundle. Both pairs are uploaded. |
| Hashing needs to move into the exchange. | It already happens there. [C1609HostProof.cs:1030](../../../scripts/lib/Antiphon.Nightly/C1609HostProof.cs#L1030) hashes the new bundle for header line 8. [C1609Coordinator.cs:75–90](../../../scripts/lib/Antiphon.Nightly/C1609Coordinator.cs#L75), called at line 241, then hashes **every** file except the log for the sorted set digest. |
| The second control check repeats that work. | [C1609Coordinator.cs:288–303](../../../scripts/lib/Antiphon.Nightly/C1609Coordinator.cs#L288) shares one advertisement map per nonce and one shrinking window. [C1609HostProof.cs:1192](../../../scripts/lib/Antiphon.Nightly/C1609HostProof.cs#L1192) streams the entire bundle via `FileSha256` (434–438) **before** consulting that map. [ControlStep](../../../scripts/lib/Antiphon.Nightly/C1609HostProof.cs#L1127) checks elapsed time again after the read. Two copies cost five desktop bundle hashes across creation, digest and control, excluding any previous graph. |
| A missing control reply must prevent removal. | [The host](../../../scripts/c1008-retirement.sh#L389) independently hashes the uploaded set. [The publication gate](../../../scripts/c1008-retirement.sh#L572) renews, checks bindings and requires a matching live reply. [Apply and each present target](../../../scripts/c590-remote.sh#L9845) refuse `RecycleGitAuditUnknown reason=proof-stale` before the affected intent or removal. |

## Decisions

**D-1 · Reuse only a digest with known provenance.** In `Coordinate`, start an empty ordinal map for each accepted proof request. Pass it explicitly down the coordinated export path. Have the successful writer attempt return its existing digest internally, preserving the public writer. Record the original bundle immediately. Only a successful `CopyOriginProof` from that bound source can confer the same digest on another path. Require matching length and record the copy's own identity before upload. An arbitrary second file with the same URL, size or claimed hash has no such provenance.

In `ProofSetDigest`, keep custody, nonempty, log exclusion and the exact sorted `name SHA256\n` format. Hash the small proofs as today. Use the recorded digest for each matching, unchanged bundle. For independently staged files supplied through `ProofExports` with no writer provenance, hash each distinct file once here. A conflicting or changed entry refuses. Keep both names in the digest and both uploads so [host verification](../../../scripts/c1008-retirement.sh#L373) still checks the actual bytes of each copy. Preserve the separate previous-graph check and dependency selection on renewal (HostProof:957–989), snapshot retries, fresh graph and object coverage. A previous graph is a separate input to that exchange.

**D-2 · Bind the files to this proof set.** Keep the completed map local with `previousDirectory`, proof digest and object digest. Index by exact path under this exchange, including the repo-specific proof name. Capture length, UTC last-write ticks and known [file identity](../../../scripts/lib/Antiphon.Nightly/HistoryLinks.cs#L109) for each bundle and its proof. Use fresh metadata and `CacheIdentity.Same` for comparison. Preserve long Windows paths. Replace the whole set on successful renewal, even with identical objects. Failed exchanges end the invocation. Never persist entries, merge generations or use the process-wide hash cache.

After the existing nonce and digest checks, require the inventory to cover the bound proof names exactly. Preserve the no-private-origin `none` path. In the internal `AssertLiveOriginProof`, check the proof's identity while reading its v2 fields. At the existing `bundle-hash` step check that repository's bundle identity and compare the recorded digest to `old[7]`. Keep the step label for receipt compatibility. Missing, unreadable, linked, replaced, resized, retimed or mismatched files refuse with `proof`, exit 2 and no control reply. Never fall back to hashing on a coordinated miss. The public standalone check has no exchange and keeps full hashing.

Retain approval, operation, origin, repo, nonce, inventory, advertisement hash/count and every ref comparison. Keep one new live read per exact URL per control, plus all moved-head scratch, ancestry and post-fetch checks (HostProof:1200–1246). A publisher can withdraw a ref between gates. Sharing a repo verdict or caching live refs across controls would miss that withdrawal. Keep the [offline audit](../../../scripts/c1008-content-audit.sh#L17), receipt and wire formats unchanged.

**D-3 · Keep the deadlines.** Use a small monotonic elapsed timer backed by an optional control `TimeProvider` (default `TimeProvider.System`) for the aggregate and per-origin step, cleanup and receipt times. Use the same provider for both, with separate start timestamps. Keep the `ElapsedMilliseconds` property and cleanup subtraction. Preserve decreasing Git timeouts and the existing real child watchdogs. The moved-ref helpers take a `Stopwatch`, so retain that watch from origin entry for those calls. Keep the invocation clock independently injectable so CARD-2614 can still expire the outer budget while a local read passes. File times are equality checks only.

Hashing counts against the 600 s request within 26,000 s overall. Keep the 3,000–8,000 ms desktop setting, default 8,000, the 10 s host read, [−60 through 900 s proof age](../../../scripts/c1008-retirement.sh#L271), 900 s Ready admission and [11,000 ms monotonic effect fence](../../../scripts/c1008-retirement.sh#L623). Extending the control would consume the host's remaining margin. Moving a required check outside all budgets would hide the same failure.

### Known limitation

The card requires the identity check at the exchange-to-control boundary. It detects ordinary writes and timestamp-preserving replacement. It cannot distinguish an in-place rewrite preserving ID, size and write time. Concurrent outside writers to the owned evidence tree are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). Keep the host's independent content verification.

## Slices

1. **S1 · Reproduce.** In `scripts/lib/Antiphon.Nightly/C1609Coordinator.cs` and `C1609HostProof.cs` introduce only D-3's clock substitution, with all existing hashes and checks intact. Add the four witnesses below to [RetirementOriginControlTests.cs](../../../tests/Antiphon.Tests/Scripts/RetirementOriginControlTests.cs). Commit and push before CP-1.
2. **S2 · Repair.** Implement D-1 and D-2 in those two production files. Explain the exchange work and retained receipt label in [docs/docker-stack.md](../../docker-stack.md#host-freshness-fence-and-diagnostics-2026-11-16). Commit and push before CP-2. No shell, CLI or receipt schema changes.

## Existing tests affected

Keep both `Reuse_still_checks_the_second_repository` outcomes, all seven coordinator `C2614_` methods and [the native refused-gate case](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementReceiptTests.cs#L1384). [VolumeRetirementHostProofTests](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementHostProofTests.cs#L273) expects a malformed proof to fail at `proof-read` and [pins both cleanup-adjusted expressions](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementHostProofTests.cs#L393). Preserve that order and the standalone [publication fixture](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementPublicationFixture.cs#L187).

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the four S1/S2 paths selected `nightly-live-lane`, `test-fixture-cleanup`, `test-lane-category` and derived readers including `DockerStackDocumentationTests`. Wider coverage stays with rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

## Closed checkpoint outline for TestDesign

Reuse `Desktop`, `Peer`, `ExchangeFiles`, `GraphGit` and the in-process bridge. Give the real exporter a successful two-repo path. Today `Desktop.Run` fails the first bundle upload and `Peer.Proof` usually writes different bytes per repo. Keep those existing scenarios. Observe actual `.bundle` hash reads via `ObservedFile.OpenRead`, partitioned at each proof reply. Independently compute expected set digests from tiny files. No sleeps, large payload, live Git or Docker daemon.

| New single-result method | Witness |
|---|---|
| `C2615_Shared_graph_fits_control` | Exercise the real writer, copy and set digest. Model 170,044,895 bytes by charging 6,448 ms per bundle hash and 1,494 ms for the live read (modeled remainder of 7,942 ms). Pass the same fake clock to both timers here. First assert the control reply. S1 must miss it at the second hash with 58 ms left and `control-deadline`. S2 requires two checked rows, one graph hash in the exchange, zero in control, one live read, exact digest and charged time below 8,000 ms. |
| `C2615_Changed_copy_refuses` | After the proof reply change only repo 2. Cover length change, same-length edit with explicit different mtime and replacement preserving size and mtime. Require the second refusal, receipt reason/step, no reply and zero control hashes. |
| `C2615_Renewal_replaces_bindings` | Renew under the same names with a different graph. Require the new proof and fresh live read, no control hash, then refuse a request carrying the old digest at `control-binding`. A missing current copy cannot borrow the old one. |
| `C2615_Late_live_read_refuses` | Advance the control clock by 8,001 ms on a valid live read. Require `control-deadline` at `ls-remote` and no reply on both slices. |

| Row | Slice and lane | Isolated build | Exact filter | Required results |
|---|---|---|---|---|
| CP-1 | S1 · Any | `tests/Antiphon.Tests -> bin-c2615-red/` | `/*/Antiphon.Tests.Scripts/RetirementOriginControlTests/C2615_*` | 4 executed. Shared graph red on missing reply, change and renewal red on redundant reads, late read passes. |
| CP-2 | S2 · Linux | `tests/Antiphon.Tests -> bin-c2615-green/` | `/*/Antiphon.Tests.Scripts/(RetirementOriginControlTests*)\|(VolumeRetirementReceiptTests*)/(C2615_*)\|(C2614_*)\|(Reuse_still_checks_the_second_repository*)` | 14 passed, 0 skipped. Four new, eight CARD-2614 and both damage cases. |

These are the only rows. No suffix collisions at the inspected SHA. Verify fresh TRX membership and assertion failures. Use the [checkpoint runner](../../testing-and-build.md#checkpoint-runner-tool-card-0723) with committed HEAD, one run per slice and host slots. Runner defaults and inventory checked 2026-12-19. The receipt needs native Linux. Leave host selection unpinned. TestDesign should append verification and the importable manifest here.

## Performance budget

One Scripts Unit batch per SHA under the [performance standards](../../testing-and-build.md#performance-standards). `Antiphon.Tests` and the scripts CLI use `Antiphon.Nightly` directly. Other CLI, harness and downstream test projects stay in rc. Each new case owns its clock, pipes and tiny temp tree. Allow under 1 s per portable case including preparation and cleanup, zero setup/product/teardown children on Linux and Windows. No application host, container startup/readiness, database, migration, seed or snapshot/restore.

- **Measured proxy.** Retained checkpoint reports from 2026-12-16 through `20261218-232026-d32a`, deduplicated by run ID. 184 granted green 4–15-result rows with no skips, timed successful `Antiphon.Tests` builds, analyzers off, Debian 12, 24 cores, load 3.47–56.08. Median paired execution 633 s, nearest-rank p95 831 s (`20261217-162857-5b2b` CP-34, `960eeae484bc43ba16b2430844c986d5bc519bca`, load 21.02). Build/driver p95 716/150 s, startup/body/teardown 62/62/9 s, build/test admission 180/225 s separately.
- **CP-1/CP-2.** Expect 11/14 min, 25 min total execution. Each build about 9 min, discovery 30 s, portable bodies under 15 s, teardown 10 s and remaining driver overhead. Green adds one Linux receipt. CARD-2614 `20261218-232026-d32a` at `ca59bf469c4eea0fe5390840fb485a8029d145c7`, load 11.54, measured 464 s build, 46 s portable driver (seven bodies 0.205 s wall), 217 s standalone native driver (174 s body). One Compose seed per session and one fixture across preview, clocks, Apply and Resume. Retain its limiter and [process budget](2026-12-18-retire-temp-proof-budget-plan.md#performance-budget). No Windows native run.
- **Limits and evidence.** Target 24 min build, 5 min portable driver, 28 min paired row and 6/8 min build/test admission, about 2× proxy p95 rounded up. Allow 8 min for the combined green driver provisionally from the native sample plus shared startup. TestDesign should reconcile row and tool totals. No new test timeout. Under CARD-2615/CARD-1404 refine unknown method, combined and Windows p95s from these rows and the next three comparable rc samples per applicable OS. Keep SHA, load, TRX, exact groups, build, admission, phase, filesystem and process spans in ignored `.antiphon/checkpoints/<run-id>/`. Mark missing spans unknown. Route any expected or observed selection, row, batch or run over 30 min to Debug with timings.

## After landing

The orchestrator owns [gate 9](../../docker-stack.md#staged-server2-rolling-rollout-card-0934) with repaired tooling and the normal prerequisites. Obtain a fresh Ready preview and immediately apply its matching token. Retain exchange and control timings, intents, effects, the Completed receipt and independent confirmation that all four temp volumes are absent. Stop on refusal. No live retirement belongs to these checkpoints.

## Verification design

### Inspection

Read at `ed737a703c89c5ff2a997d17a7a1de43dd2de05e` and checked against the S1 witnesses.

| Bodies read | Boundary |
|---|---|
| [RetirementOriginControlTests](../../../tests/Antiphon.Tests/Scripts/RetirementOriginControlTests.cs), all seven CARD-2614 methods, both damage cases, Desktop, Peer, ExchangeFiles, GraphGit and the [bridge world](../../../tests/Antiphon.Tests/Scripts/C590BridgeWorld.cs) | V-1–V-6. Only V-1 and V-2 opt into successful real export. Preserve the failing upload and independent invocation clock. |
| [Coordinate, ProofSetDigest, RetireProofExports](../../../scripts/lib/Antiphon.Nightly/C1609Coordinator.cs), [FileSha256, writer attempt, copy, live proof, ControlStep](../../../scripts/lib/Antiphon.Nightly/C1609HostProof.cs) and [CacheIdentity.Same](../../../scripts/lib/Antiphon.Nightly/HistoryLinks.cs#L69) | R-1–R-6. Count actual bundle stream opens, retain both paths and verify decisions on fresh metadata. The internal timer gives the coordinator and origin steps one elapsed-time calculation with independent starts. Removing it would require each caller to calculate elapsed time or use wall delays in the test. |
| [Native receipt and clock probes](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementReceiptTests.cs#L1384), [ReadyPreview](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementFixture.cs#L167), [C1008HostFixture.Run and ReloadDocker](../../../tests/Antiphon.Tests/Scripts/RollingVolumeRecycleScriptTests.cs#L3157) | V-7 and R-7. Inspect the host's durable refusal and surviving volumes. |
| [VolumeRetirementHostProofTests](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementHostProofTests.cs#L273) and [standalone publication fixture](../../../tests/Antiphon.Tests/Scripts/VolumeRetirementPublicationFixture.cs#L187) | Preserve the proof-read diagnosis, scratch custody, cleanup arithmetic and standalone full hash. Existing wider contracts stay in rc. |

### Delivery inventory

No changed asynchronous deliveries. The host and desktop exchange synchronous lines on one SSH child. Queue state, retry workers, crash/enqueue recovery and session transcripts do not apply. For V-1–V-6 the in-process peer substitutes for the host and captures complete responses through close, indexed by request nonce, purpose and proof/object digests. Git, SSH and SCP are scripted. Neither an upload nor a timing row establishes receipt.

V-7 substitutes the desktop and Docker. The Linux shell persists accepted controls by operation, phase and request nonce. Match the requests to those files and require the refused nonce absent. Correlate receipt, journal, intents, effects, removal trace and surviving volume identities through explicit Resume under a fresh phase. This checks host consequences separately from the desktop decision. Only [gate 9](#after-landing) joins the live endpoints.

### Proves it works now

Each new method contributes one result. Use the real Session and tiny files. On proof flush the real-export peer computes the sorted set digest from the staged files independently of the response, excluding the log. Its direct file reads and the fake upload capture bypass the product hash counter. Classify each product bundle OpenRead by the outstanding request. Advance the injected clock only at named events. Preserve the real child watchdogs and the separate moved-head stopwatch.

| ID | Layer and exact method in RetirementOriginControlTests unless qualified | Expected on S2 |
|---|---|---|
| V-1 | Coordinated export · `C2615_Shared_graph_fits_control` | One ten-byte graph, two repos, four uploaded files, exact proof and apply replies. One 6,448 ms exchange hash, zero control hashes, one live read, both rows passed with bundle-hash steps. Charged time 1,494 ms of 8,000. |
| V-2 | File binding · `C2615_Changed_copy_refuses` | After the proof reply change repo 2 only. Append and restore mtime, edit ten bytes and move mtime back one minute, replace with ten changed bytes and original mtime, or replace the proof with identical bytes and original mtime. Allocate the replacement before moving it over the original. Repo 1 passes, repo 2 refuses, exit 2, proof reply only. |
| V-3 | Renewal · `C2615_Renewal_replaces_bindings` | Change both independent bundles under the same repo names. Each of four paths hashes once during its exchange. Both controls pass with fresh reads. Reject the old proof digest paired with current objects and a new nonce. Separately delete only the renewed copy, then in another invocation drop one inventory row. Neither can earn a control reply. |
| V-4 | Control clock · `C2615_Late_live_read_refuses` | A valid live answer takes 8,001 ms. One query, one proof reply, exit 2, both timers show 8,001 and the refusal names ls-remote. |
| V-5 | Second binding · `Reuse_still_checks_the_second_repository` | Both argument rows refuse after one live read, at proof-read for repo damage and bundle-hash for a header/content mismatch. |
| V-6 | Existing coordinator · `C2614_Apply_renews_each_gate`, `C2614_Resume_starts_fresh`, `C2614_Late_proof_is_withheld`, `C2614_Failed_bundle_stops_renewal`, `C2614_Withdrawn_ref_stops_dind`, `C2614_Outer_deadline_caps_proof`, `C2614_Outer_deadline_caps_control` | Preserve all seven unchanged bodies and their [exact expectations](2026-12-18-retire-temp-proof-budget-plan.md#proves-it-works-now), including six fresh Apply grants, the 3,000 ms Resume window and the 4,000 ms outer cap. |
| V-7 | Native Linux · `VolumeRetirementReceiptTests.C2614_Refused_gate_preserves_intents` | Keep the eighth method unchanged. Apply refuses before runner-state. Resume removes only runner-state and refuses before dind-data. Preserve age and effect cutoffs. |

### Guards the regression

| ID | Decisive check |
|---|---|
| R-1 | V-1 first requires two replies. On S1 the first origin spends 7,942 ms and the second starts with 58 ms. Its hash raises charged time to 14,390 ms, with control-deadline at bundle-hash. Even a faster redundant hash must fail the separate path counts. |
| R-2 | V-2 requires proof at bundle-hash or proof-read on row two and zero control reads of bundles. S1 refuses the length change but opens both bundles. |
| R-3 | V-3 requires exactly four replies before control-binding, two fresh reads, the four independent exchange paths and no control hashes. S1 opens four bundles in control. The missing-copy and incomplete-inventory cuts follow this assertion on S2. |
| R-4 | V-4 must already pass on S1. An aggregate-only refusal cannot satisfy the origin site, reason, step and elapsed fields. |
| R-5 | V-5 requires no control reply for either damaged binding. A shared URL confers no authority to skip a repo or trust its claimed digest. |
| R-6 | V-6 checks grant and response chains, failed SCP evidence, a withdrawn second ref and withheld late replies. In the outer-control case the local origin passes while the enclosing control refuses. |
| R-7 | V-7 requires zero then one persisted removal and no control record for the rejected target, including after reopening the same operation. |

### Guard inventory

These are the safety and availability decisions touched by D-1–D-3. The unchanged request, transport, outer ceiling and host guard battery remains [CARD-2614's inventory](2026-12-18-retire-temp-proof-budget-plan.md#guard-inventory). V-6 and V-7 retain its ordinary evidence. No extra checks for concurrent outside writers.

| Guard | Decision | Control |
|---|---|---|
| G-1 | D-1 reuse the writer hash for the original and its proven copy | PC-1 |
| G-2 | D-1 keep both named pairs in the sorted digest | PC-2 |
| G-3 | D-1 transfer both proof pairs | PC-3 |
| G-4 | D-1 hash every independently staged bundle once without inferring shared provenance | PC-4 |
| G-5 | D-2 no coordinated rehash, including on a miss | PC-5 |
| G-6 | D-2 reject a length change | PC-6 |
| G-7 | D-2 reject a write-time change | PC-7 |
| G-8 | D-2 require the same known file identity for each bundle | PC-8 |
| G-9 | D-2 require the same known identity for the proof too | PC-9 |
| G-10 | D-2 replace the generation on renewal, never borrow an earlier copy | PC-10 |
| G-11 | D-2 bind the control to the current proof digest | PC-11 |
| G-12 | D-2 require complete inventory coverage | PC-12 |
| G-13 | D-2 compare each recorded digest to the v2 header | PC-13 |
| G-14 | D-2 share one live observation only within the current control | PC-14 |
| G-15 | D-2 check every repo's expected refs | PC-15 |
| G-16 | D-3 debit the shared control window before the second origin | PC-16 |
| G-17 | D-3 check elapsed time on return from the live read | PC-17 |

### Positive controls

**Binding required after Code.** All recipes are variant A, classified `higher-tier-required` for `binding-missing`. The binder must resolve exact compiling edits and preimages at confirmed landing under the [mechanical contract](../../mechanical-pc-contract.md). Review judges this design and ordinary evidence. Separate post-land Mutation runs **all 17** through the [method-scoped driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451). Each V reference resolves to the exact method above. Use `/*/*/RetirementOriginControlTests/<method>` in `tests/Antiphon.Tests`. PC-13 uses `Reuse_still_checks_the_second_repository*` with both arguments. PC-15 uses only `C2614_Withdrawn_ref_stops_dind`.

Force a clean baseline, break just the named guard, rebuild and require the exact red, restore verified bytes, rebuild and require green. Separate external results and TRX for every phase. Require exits 0/1/0, one executed each and failures 0/1/0 with zero skips. PC-13 executes two each time with only bundle red. A build, fixture, selector or unrelated failure earns no credit.

| PC | Case | Compiling defect and reachability | First decisive red |
|---|---|---|---|
| PC-1 | V-1 | In ProofSetDigest use FileSha256 again for each writer-bound bundle. Both files exist and the digest stays correct. | writer hash only gets three opens instead of one |
| PC-2 | V-1 | Omit the copied bundle's line from the sorted input only. The peer derives the full digest from disk and sends that value. | control reply count 2 → 1, control-binding |
| PC-3 | V-1 | Skip the outgoing copied bundle transfer only. Staging and local validation remain intact and the fake accepts the other uploads. | both proof pairs count 4 → 3 |
| PC-4 | V-3 | On independent files substitute the first bundle's digest for the second in the set. Same origin and size, different bytes. | stale digest reply prefix differs at the initial proof |
| PC-5 | V-1 | In coordinated bundle-hash stream the file again after successful identity validation. Both headers match. | control reply count 2 → 1 at the second hash, control-deadline |
| PC-6 | V-2 | Ignore only length in control metadata matching. Append in place and restore the timestamp. | length no control reply count 1 → 2 |
| PC-7 | V-2 | Ignore only UTC write ticks. The second cut keeps ID and length, and the length cut still refuses. | mtime no control reply count 1 → 2 |
| PC-8 | V-2 | Skip only bundle ID equality for known files. Both other metadata fields match on the third cut. | replacement no control reply count 1 → 2 |
| PC-9 | V-2 | Omit proof identity matching only. The last cut retains every header field and all three bundle cuts still refuse. | proof no control reply count 1 → 2 |
| PC-10 | V-3 | Keep the initial bound directory and map for subsequent controls while advancing the wire digest. Initial files remain present and both generations advertise the same refs. | missing renewed copy no control reply count 2 → 3 |
| PC-11 | V-3 | Drop only proof-digest equality at control admission. The stale request has a fresh nonce and current object digest. | stale digest reply count 4 → 5 |
| PC-12 | V-3 | Permit an inventory subset. The remaining row is approved and has a valid current pair. | incomplete inventory reply count 1 → 2 |
| PC-13 | V-5 | Skip the recorded versus claimed bundle digest comparison. Damage predates set admission, so metadata matches. Repo damage still fails at proof-read. | bundle case exit 2 → 0 |
| PC-14 | V-3 | Hoist the advertisement dictionary to the invocation. The unchanged URL and refs still let both valid gates pass. | fresh reads count 2 → 1 |
| PC-15 | V-6 | Skip the expected-ref loop on a reused advertisement. Only repo 2 needs the withdrawn ref and all three live reads still occur. | withdrawn reply count 6 → 7 |
| PC-16 | V-1 | Give each origin the full configured window capped by outer time. Both pass, while the first debit is observable. | remaining window 6,506 → 8,000 |
| PC-17 | V-4 | Suppress the post-action overrun check only at ls-remote. The next step still checks admission at 8,001 ms. | late step ls-remote → live-parse |

### Out of scope

No live deployment, shell changes, real network, 170 MB fixture, sleep-based test, standalone graph algorithm change or global cache. Omit the unrelated manual-attestation case owned by Debug 850a92b1. Retain the [known limitation](#known-limitation). Link and unreadable states use the same fail-closed identity gate. No separate OS-permissions matrix here.

### Existing tests affected

Only RetirementOriginControlTests gains cases. The [CARD-1782 lookup](#existing-tests-affected) also identifies LiveLaneRunnerTests, NightlyCoreGoldenTests, TestFixtureCleanupGuardTests, TestLaneCategoryGuardTests and DockerStackDocumentationTests for rc. Preserve VolumeRetirementHostProofTests and VolumeRetirementPublicationTests. No migration, public DTO or route, operation label, remote script function, limiter or statement budget changes.

### Checkpoints

Closed list. Push S1 with the clock substitution and failing witnesses before CP-1. Require the three specified assertion failures and one preservation pass before Code implements D-1 and D-2. Push S2 before CP-2. Run the green row on native Linux. No Windows skip qualifies.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2615-red/` | bundle-red | `/*/Antiphon.Tests.Scripts/RetirementOriginControlTests/C2615_*` | V-1, V-2, V-3, V-4, R-1, R-2, R-3, R-4 | 4 executed, R-1 through R-3 red, R-4 passed, 0 skipped | 4 | 28 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2615-green/` | bundle-green | `/*/Antiphon.Tests.Scripts/(RetirementOriginControlTests*)\|(VolumeRetirementReceiptTests*)/(C2615_*)\|(C2614_*)\|(Reuse_still_checks_the_second_repository*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, R-1, R-2, R-3, R-4, R-5, R-6, R-7 | 14 passed, 0 failed or skipped | 14 | 28 |

Run each line only on its own committed slice. The tool takes the slots and maps Min to the executed-result floor.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-19-retire-temp-bundle-hash-plan.md --after S1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 24m --hard-wall-timeout 42m --max-wait 570s
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-19-retire-temp-bundle-hash-plan.md --after S2 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 24m --hard-wall-timeout 42m --max-wait 570s
```

On 75 use `scripts/antiphon checkpoints wait --run <run-id> --max-wait 570s` until terminal. Exit 4 is unrun. Freeze sources during each run. Preserve unedited CHECKPOINT lines, reruns, build provenance, SHA, reports and fresh `.antiphon/checkpoints/<run-id>/rows/<CP>/run.trx`. Inspect exact method and argument membership, failures and no skips or extras. Code and Review run `scripts/antiphon evidence-diff --base <Code-base> --head <pushed-Code-SHA>`.

### Cost

- **Ordinary Code V/R floor 56 minutes** including builds, 28 + 28. Expected execution 11 + 14 = 25 minutes under the [performance budget](#performance-budget). The two SHAs require two isolated builds. One combined green driver saves about 46 s of portable driver overhead versus separate drivers with a shared build. No repeated native setup. Desktop graph reads fall from five to one, saving 4 × 6,448 = 25,792 modeled ms across exchange and control.
- Twice paired proxy p95 is 1,662 s rounded to 28 min. The tool couples row and build limits. Override both to 24 min (2 × 716 s rounded up), track the 5 min portable and provisional 8 min combined driver targets separately. Admission targets 6 + 8 min per run within the default 45 min per lease and independent 42 min hard wall. Derived charged totals are 66 min per slice, 122 min for whole-table arithmetic. No total override. Keep the native 600 s backstop, 120 s shell and 30 s setup/probe limits. No new method timeout.
- **Mutation estimate 578 minutes** for 17 separate portable cycles. Each exact filter costs 11 min including 9 min forced build and 2 min setup, driver, body and teardown. Baseline 187 + red 187 + restore checks 17 + green 187. **Combined floors 634 minutes**, expected execution 603 minutes before admission, authoring, binding and reporting. No PC execution before land.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)**. V-1 through V-6 each start 0 setup, 0 product and 0 teardown children on Linux and Windows, including launcher descendants. Windows launch penalty 0 s. Each new case owns its clocks, pipes and files, can run independently and requires no shared expensive service. Use direct writes, two names, ten-byte real-export fixtures and dictionary lookups. Only the necessary sorted digest grows faster than linear with file count. Share reads within a nonce, refresh between nonces. Assert decisions and uploaded content without matching command strings.
- V-7 alone needs real shell semantics. Retain the [CARD-2614 process budget](2026-12-18-retire-temp-proof-budget-plan.md#cost), one session seed (4 Node + 4 Compose CLI calls plus plugins), 3 setup installs, 3 Bash entries and one clock probe, approximately 300 fake Docker calls with Bash and Node each, other helper counts unknown, 0 teardown starts. Keep the assembly-local width-one limiter and no concurrent Pty suite. No live daemon.
- Retain original timing and load evidence, exact roster, discovery, fixture, body, file/process and teardown spans. Mark unknown spans and remainder separately. Refine provisional timings with S1, S2 and the next three comparable rc samples per OS under CARD-2615/CARD-1404. Refer any expected or observed selection, row, batch or run over 30 min to Debug. No blocking seam or budget gap. **Guards 17, mapped 17, missing 0, duplicate PC maps 0.**
