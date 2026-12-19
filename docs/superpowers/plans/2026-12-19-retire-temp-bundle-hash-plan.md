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
