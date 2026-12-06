# CARD-2298 | Fall back when a verifier response is wholly malformed

The card and GitHub #151 report unreadable verifier output in 2 of 12 replay runs. Those findings went forward unverified even when another provider could have answered. Send verifier response validation through the existing completion chain so the next entry can answer and both attempts are visible in the run. This slice covers wholly malformed responses. The card's unanswered-only retry for partial responses is a separate change. [GitHub #151](https://github.com/michal-ciechan/Antiphon/issues/151)

## Ground truth

Inspected base `acc6d847bc9fb795b4782db5bb3e72252ea043e4`.

| Card or brief assumes | Source at base |
|---|---|
| A malformed answer stops fallback. | `VerifyAsync` calls the overload without validation and parses the returned text afterward. The first adapter response counts as `ok` even if Verify cannot use it. The configured successors are never tried for that response. [ReviewReviewSteps.cs](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L584) |
| The chain has a validation seam. | Its existing `Func<string, bool>` runs inside the attempt's artifact boundary. A false result records `SchemaFailure` with returned usage and cost, discards the answer from the model cache, and advances one entry. Provider rejection still stops the chain. The built-in fallback chain is composed from ready configured providers, so there may be one entry or none. [CompletionChain.cs](../../../server/Application/Review/Decisions/CompletionChain.cs#L47) [ReviewDecisionSettings.cs](../../../server/Application/Settings/ReviewDecisionSettings.cs#L230) |
| Verify consumes JSON with a verdict enum. | The wire response is ABF `decision-response/1.0`. Verify asks for two `noul` probabilities per finding, `facts_cN` and `worth_cN`. The tolerant parser can return a typed document with missing or bad answers represented as refusals. The step derives `kept`, `dropped`, `summary-only` or `unverified` from its existing policy. [ABF specification](../../specs/block-format/v1.md#73-decision-response10) [AbfTypeRules.cs](../../../server/Application/Review/Abf/AbfTypeRules.cs#L173) [ReviewReviewSteps.cs](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L897) |
| An unreadable response loses the verdict. | At base a null parse becomes `Unverified`, and a projected answer without facts can take the `Verifier answered 0 of N findings` path. The default Verify node has `onFailure: continue`; the executor records `FailedContinued` and Publish sees the retained, unverified findings. With stop policy the run and node are `Failed` and the walk stops before Publish. [pr-review.yaml](../../../server/Application/Review/Workflows/pr-review.yaml#L28) [ReviewWorkflowExecutor.cs](../../../server/Application/Review/ReviewWorkflowExecutor.cs#L390) |
| Exhaustion carries the paid attempts to the run. | The chain exception carries `Calls`, but Verify's catch currently returns only context-selection usage. Moreover, the executor attaches `decisionCalls` only when it has output or answer traces. A strict failure without context can have null output today. [ReviewReviewSteps.cs](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L576) [NodeDecisionFields.cs](../../../server/Application/Review/NodeDecisionFields.cs#L37) |
| Cache identity and response validation are independent. | The completion key hashes the provider, sampling and exact request, including instructions, which embed `verify-{runId:N}-{iteration}`. The existing discard hook drops a rejected pending write and schedules removal of an existing rejected hit at step commit. It does not change the key. CARD-2299 / GitHub #150 owns replay-stable request construction and touches the same method. [ReviewModelCacheKey.cs](../../../server/Application/Review/Cache/ReviewModelCacheKey.cs#L74) [ReviewModelCacheScope.cs](../../../server/Application/Review/Cache/ReviewModelCacheScope.cs#L87) [GitHub #150](https://github.com/michal-ciechan/Antiphon/issues/150) |

## Decisions

- **D-1. Reuse the completion validator in Verify.** Build the same request and its typed request document once. Pass a local validator to the existing overload and keep the parsed document from the admitted response in invocation-local state. Consume that document once in the existing verdict loop. This keeps the provider ladder, cache discard and attempt instrumentation together and avoids a Verify retry loop, a second parse, or a generic chain redesign. The Prompt node already uses the same validation seam for its own format.
- **D-2. Admit any readable response to at least one requested question.** Use the existing tolerant parser with `allowAnswerContinuation: true`. A readable response has a usable requested probability or a real `refused: true` for a requested question. Refusal must come from the last effective canonical answer record for that folded name, as selected by ABF, because the typed projection also marks missing and invalid answers as refused. If no requested probability survives and no such refusal exists, the response is wholly malformed. This preserves readable partial responses, written refusals, wrap/header/end repairs, and duplicate-answer precedence. Requiring every question, checking `HasErrors` globally, or insisting on strict ABF would discard previously usable evidence and change verdicts. The complete-response and per-question retry policies belong to a later slice.
- **D-3. Surface malformed exhaustion as a verifier failure using the existing workflow policy.** For exhaustion containing response validation failures, start the node's reason with `Verifier failed: no readable decision-response/1.0` and include the chain and bounded ordered provider outcomes using the existing diagnostic convention. A hard provider rejection retains its distinct outcome. Use the existing unverified output with all eligible candidates retained provisionally, zero drops or assessments and `unverified` decisions. The default continuing node persists `FailedContinued` with that reason and passes the explicitly unverified output to Publish. Stop policy persists a failed node and run with the same diagnostic and prevents Publish. On terminal failures with attempted calls, return typed output even without context so the existing audit writer retains the calls. Preserve distinct unconfigured-chain and provider-unavailable paths. A new terminal enum, a forced stop overriding authored workflows, or a synthetic finding verdict would widen the change.
- **D-4. Use the chain ledger once.** On success use `NodeUsage.From(answered.Calls, answered.CostUsd)`; on failure use the exception calls and their summed cost. Merge context-selection usage once in call order and let the executor write the node and increment run cost once per delta. Preserve each attempt's returned tokens, cost and basis (`actual` for billed HTTP, `api-equivalent` where reported), provider alias, entry, configured transport, resolved model, outcome, latency and UTC start. Cache hits retain the wrapper's zero charged cost and tokens. Unavailable/skipped entries carry their existing accounting. The node's served-by attribution comes from the admitted completion using existing `NodeUsage` behavior. Exhaustion has no winning verifier; any context-selector usage remains independently identifiable in its calls. Per-attempt basis is authoritative for mixed providers. The legacy node-level basis, PR cost rollup and cache savings rollup retain their existing semantics. Changing them globally or adding totals from both traces and node usage would misstate historical or current spend.
- **D-5. Keep the key byte-stable.** Keep the same provider inputs, request ID, instructions, ordered inputs, `Expect` and key schema. Validation can change which response the cache admits at those same keys. No new invalidation path or epoch bump is needed. When CARD-2299 follows, its request ID and request-document binding need to move together, including this validator, and its new baseline should be verified on its own card.

### Response admission

| Adapter response text | Admission and interpretation |
|---|---|
| Empty or whitespace, or bare prose such as `I could not produce the requested response.` | Reject and advance. Surrounding prose is tolerated when the ABF parser still yields readable requested content. |
| JSON object `{"verdict":"keep"}` or incomplete object `{"verdict":` | Reject and advance when this text is returned by a successful adapter. A transport failure retains the chain's existing handling. |
| Wrong schema such as `@abf 1 review-findings/1.0`, unsupported ABF major version, or a mismatched response ID | Reject and advance, even if the body contains plausible answer records. |
| ABF cut off at `=== answer facts_c1` followed by `value:` | Reject and advance when none of the requested records are readable. Missing `=== end` alone can be repaired by the existing parser. Previously readable records survive a truncated tail. |
| `value: maybe` for `facts_c1`, only unknown answers such as `facts_c99`, or a header and response with no answers | Reject and advance when all requested answers are absent or invalid. An unknown literal alongside a readable requested record leaves the readable response on the existing partial path. Verifier verdict strings are computed locally. |
| Well-formed complete ABF, repaired ABF with a usable record, a facts-only or worth-only response, or explicit requested refusal | Admit. Use the original assessment and verdict rules, including reason text, thresholds, bypass, file-convention findings and the current degradation when a facts score is absent. A readable answer does not trigger fallback just because some or all findings still lack a facts score. |

## Slice

| Slice | Files and scope | Tests |
|---|---|---|
| S1 witness, then S1 fix | First extend the scripted `VerifyWorld` in `tests/Antiphon.Tests/Review/ReviewVerifyUnitsTests.cs` with two ordered fake providers and deterministic policy/identity where needed. Then change only `VerifyAsync` in `server/Application/Review/Execution/ReviewReviewSteps.cs`: local ABF validation, running the existing chain overload, terminal diagnostic/output, and failure usage from the chain. `CompletionChain.cs`, the workflow executor and the cache remain existing consumers or dependencies. | Commit and push V-1 before the production edit. V-1 through V-4 and the existing class are the single green checkpoint. |

**Existing tests affected.** Extend `ReviewVerifyUnitsTests` and preserve its existing read, verdict and partial-answer coverage. `CompletionModelTests` already pins validation failure/fallback, exception spend and rejection stopping. `ReviewModelCacheTests` already pins chain-level discard. Their code and selections stay with qualification. The [CARD-1782 impacted-classes lookup](../../testing-and-build.md#impacted-classes-card-1782) matches `test-lane-category` and `test-fixture-cleanup` for the test edit. There is no migration, public DTO or route, timing operation label, remote script function, or statement budget change. [Impacted-classes table](../../../tests/impacted-classes.json)

## Tests to write first

Use the real Verify step and `CompletionChain` with the in-process `ScriptedCodeHost` and `ScriptedCompletions` already used by `VerifyWorld`. Use the default workflow and collated major-severity `C1` at `Lease.cs:2`. For the one-finding fixtures pin run ID `11111111-1111-1111-1111-111111111111`, iteration `1`, the default facts threshold `0.5`, and chain `completions-cheap`. Use provider aliases `cheap` (entry 0, Http, `cheap-resolved`) and `strong` (entry 1, Seat, `strong-resolved`). They return respectively `(1200, 80, 0.0042m, actual)` and `(900, 60, 0.003m, api-equivalent)` for (input tokens, output tokens, cost, basis). Assert actual invocation order at the model seam, independent of persisted trace observations. TestDesign expanded these four methods with independently reported TUnit variants.

The accepted fallback fixture, with LF line breaks, is:

```text
@abf 1 decision-response/1.0
=== response verify-11111111111111111111111111111111-1
=== answer facts_c1
value: 0.1
confidence: 0.8
reason: trigger absent at head
=== answer worth_c1
value: 0.9
confidence: 0.8
reason: material if true
=== end
```

| Case and method | Fixture and assertions | Expected at base |
|---|---|---|
| V-1 `Malformed_verifier_response_falls_back_with_both_calls_accounted` | First pass bare prose, then separately the rejected forms from the response-admission table using a fresh world for each. `strong` returns the fixture above. Expect `C1` dropped, `Verified=true`, matching assessments/reasons, no degradation, exactly two invocations and two persisted `decisionCalls` in order (`SchemaFailure`, `ok`). Assert winning provider/transport/model, each cost basis and timing metadata, totals `2100/140/0.0072m`, and no third call. Round-trip the result via `NodeDecisionFields.StoredOutput` and `ReadCalls`. | The first scenario's fallback call is absent and the verdict remains unverified. Every rejected payload has its own expected-red verdict assertion. |
| V-2 `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | First return the same prose. Second return matching ABF header and response ID with `=== answer facts_c1\nvalue:` and EOF. Exercise continuing and stop policy. Require the specific exhaustion reason, retained `C1`, no assessments or drops, `Verified=false`, and `unverified` decision. Assert two `SchemaFailure` traces including on stop without context, combined usage once and no winning verifier. For continue assert the degraded result consumed as `FailedContinued`; for stop assert `NodeResultKind.Failed`. Verify executor mapping by inspection of its existing result handling. | Only the first provider ran. The specific terminal reason, two failed trace entries, and complete spend assertions fail. Both authored policy variants first run at the predecessor and then in CP-1 with V-1. |
| V-3 `Readable_verifier_response_preserves_verdict_and_single_call` | Return the accepted fixture from `cheap` and make `strong` fail the test if invoked. Pin serialized `VerifyOutput`, summary, degradation, winner and usage against the base with fixed inputs. Include separate fresh fixture cases for a truncated tail after a complete facts score, explicit `refused: true` with a reason, and a valid C1 pair with C2 omitted. Confirm the existing kept, dropped, summary-only and unverified outcomes through this test and the existing class roster. | Green compatibility witness. |
| V-4 `Verifier_completion_request_and_cache_key_match_baseline` | Capture the actual request on the base using the fixed identity, context/diff and fake provider options. Freeze the base UTF-8 request material and SHA-256 key from `ReviewModelCacheKey.Completion` and `Hash` before editing production. Assert the same bytes/key for the first provider after the change, the same request bytes supplied to the fallback, and its independently keyed provider material. Pin the baseline key in test data, rather than recomputing the expected hash from the post-edit request. | First-provider parity is green at base. Fallback request parity is exercised after V-1 makes that call reachable. |

Require the intended product assertion on red in a fresh TRX. Inspect the run trace path from `NodeDecisionFields.ReadCalls` into `ReviewTraceExport` and the run cost write in `ReviewWorkflowExecutor`. The scripted fixtures run entirely in process. TestDesign specifies the baseline byte capture and refines the assertions and cost estimate.

### Checkpoints

Final Code uses the portable direct Review classes and the two impacted invariant selections. The Unit lane excludes dispatch, leases and persistence. `ReviewVerifierRecoveryTests` is an Integration class with isolated PostgreSQL schemas. The suite shares its database fixture and clones one schema per case. Runner defaults and eligible OS are read from the live placement routes. These workflows have no changed OS-selected production behavior and need no runner or platform pin.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | R3 | `tests/Antiphon.Tests -> bin-c2298-r3-verified/` | verifier | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/*` | V-1–V-4, V-8–V-9, R-1–R-4, R-8–R-9 | 77 passed, zero failed or skipped | 77 | 12 |
| CP-2 | R3 | CP-1 | verifier | `/*/Antiphon.Tests.Review/ReviewVerifierRecoveryTests/*` | V-5–V-7, V-10, R-5–R-7, R-10 | 14 passed, zero failed or skipped | 14 | 3 |
| CP-3 | R3 | CP-1 | verifier | `/*/Antiphon.Tests.Review/CompletionModelTests/*` | V-7, R-7 | 27 passed, zero failed or skipped | 27 | 1 |
| CP-4 | R3 | CP-1 | verifier | `/*/Antiphon.Tests.Review/AbfConformanceTests/*` | V-9, R-9 | 45 passed, zero failed or skipped | 45 | 1 |
| CP-5 | R3 | CP-1 | guards | `/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)\|(PlanCheckpointClassSelectionGuardTests*)/*` | category, exact class selection, CARD-2082 repository readers | both classes, including `C2082_Repository_readers_belong_to_the_invariant_namespace`, zero failed or skipped | 8 | 3 |
| CP-6 | R3 | `tests/Antiphon.Tests.Invariants -> bin-c2298-r3-invariants/` | guards | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | owned fixture cleanup | 1 passed, zero failed or skipped | 1 | 3 |

totalTimeoutMinutes: 60

The serving API currently refuses the plan launcher with HTTP 422 on current-assignment admission. Use `scripts/antiphon checkpoints row` with the exact manifest filter, committed HEAD in `--expected-source-sha`, and fresh results locations. Build CP-1 and CP-6 once each with the indicated isolated output. Reuse the SHA-verified CP-1 output with `--no-build` for CP-2 through CP-5. Give CP-1 and CP-6 up to 25 minutes for the cold build and test and the four replay rows up to five minutes each. Slot wait is independent and capped at ten minutes per row. The original CP-1 run, parity evidence, and Round 2 counts of 70, 5, 21, 45, 8 and 1 remain evidence for their tested commits.

### Qualification guard rows

This is the Round 1 qualification inventory. Round 2 selects the overlapping guards only through CP-5 and CP-6. Hosted pump and historical selection remain qualification rows. Counts come from current unparameterized source methods. Times are provisional execution-only estimates after build.

| Guard | Project | Exact class filter | Expected | Estimate |
|---|---|---|---|---|
| Hosted pump cancellation | `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/*` | 10 pass, 0 fail/skip | 1 min |
| Test lane | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | 2 pass, 0 fail/skip | 30 s |
| Fixture cleanup | `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | 1 pass, 0 fail/skip | 45 s |
| CARD-2082 reader and selection guard | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` | 6 pass, 0 fail/skip | 2 min |
| CARD-2082 historical selection | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/HistoricalCheckpointCaseSelectionTests/*` | 1 pass, 0 fail/skip | 30 s |

## Performance budget

One server Review Unit selection for Code. The original phase estimates below predate TestDesign. Use its measured predecessor and parity receipts for the finalized CP-1 budget. `Antiphon.Tests` builds against the existing `Antiphon.Server` reference and the repository's existing runner, test support and tool dependencies. The change adds no project edges. Other server consumers and the repository invariants remain on the ordinary rc qualification path. [Performance standards](../../testing-and-build.md#performance-standards)

| Phase | Provisional budget and ownership |
|---|---|
| Admission and build | Report lease wait independently, 45 s median and 421 s p90 in the historical proxy. Use a 10 min finite admission wait on the single-row form. The plan launcher uses its inherited 45 min admission limit and a separate derived execution budget. Budget about 9 min for each isolated, slot-leased build. |
| Test runner startup, prep, body and teardown | Budget about 1 min per selection including startup and TRX finalization. Target under 3 s per new method including its in-process fixture and disposal, and under 25 s total body time for the green class on the managed lane. Share normal assembly startup once. Reset only lightweight per-case walk/model state. No container, readiness polling, web host, database, migrations, snapshot/restore/clone or session startup is needed. |
| External calls and limits | Zero real model, HTTP, DB, Git CLI, shell or review-session starts in the new methods. Record the in-process provider/context fake spans when collecting phase timing. Retain filesystem and test runner costs in their proper phases. No new per-test sleep or timeout. Model result, cache-key material and timestamps are deterministic test inputs. |
| Batch and elapsed run | About 10 min per red and green checkpoint, 20 min combined active machine work across separate committed source tips, plus slot waits. Provisional `20m` per-row override is about 2x the 10 min estimate and currently covers the checkpoint's build/test deadline. Report actual separately from estimates. |

The Nov. 24-30 Linux mixed-load census has 105 `Antiphon.Tests` builds (median 507 s, p90 784 s) and small-row startup and execution medians of 12 s and 9 s. Its historical build sources vary. Its separately pinned desktop scratch build used `14f6931eb`. CARD-2082 offers older Linux checkout-guard timings for lane, fixture cleanup and selection. These are proxies. Plan measured no comparable CP-1 or per-method p95. TestDesign records the first comparable checkpoint observations below. Retain the two authorized receipts and use up to five comparable observations as they become available through scheduled runs under CARD-2298. Avoid extra ordinary reruns for measurement. Record pinned source SHA, platform, host/load, exact class/method group, build/slot/runner timing and UTC run identity in ignored checkpoint receipts and phase records under `.antiphon/checkpoints/`. Use fresh TRX durations plus the existing phase recorder where available, with unknown phases and unattributed remainder identified separately. Derive future timeouts near 2x comparable measured p95. Any selection, batch or run expected or observed over 30 min goes to Debug with phase evidence. [Developer-loop timing census](../../investigations/2026-11-30-dev-loop-speed.md) [CARD-2082 class timing](2026-11-26-card-2082-class-timing.md) [Phase timing instructions](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514)

## Round 2 review repairs

Review `deb84fa8` identified the six boundaries below on `e95436d63219124c3f5abcb7f1b0e5e2cfd89ea1`. This section extends the Round 1 decisions and verification inventory.

- **D-6. Commit spent attempts with the shutdown handoff.** The Verify node persists its ordered decision-call prefix and increments its aggregate tokens/cost and the run cost in the same transaction that returns the node and run to Pending and Queued. Resumption appends the new attempts to the same execution, and charges the run only for the new delta. The existing prefix cap and omitted count apply to the combined audit. Aggregate cost includes every charged attempt even when the audit display cap is exceeded. No migration.
- **D-7. Reserve time on the current executor lease.** The lease is refreshed on the Running transition. There is no in-flight renewal seam. One deadline starts from that transition and ends 15 seconds before lease expiry, at 285 seconds for the default 300-second lease. The budget covers context, every completion entry and the provider artifact path. It leaves time for seat cancellation (up to ten seconds) and the terminal database transition. Expiry uses the authored exhaustion action and retains accrued spend. Per-provider limits still apply.
- **D-8. Carry reported HTTP usage on unusable OpenAI-compatible chat replies.** Parse usage, resolved model and the cost header or price-table value before rejecting empty, output-limited or missing-choice replies. The same completion-chain ledger includes these schema failures and the winning answer.
- **D-9. Order scorer calls ahead of verifier calls.** Combine usage chronologically. Only the admitted completion supplies the execution's verifier identity, which stays empty on exhaustion. Requests and cache-key inputs remain byte-identical.
- **D-10. Keep unsupported declarations visible to the ABF parser.** A declared major that cannot be represented, or is negative or unsupported, is recognized as a header and yields an unsupported-version error. Headerless repair remains available for an omitted header.
- **Seat acceptance.** Follow the actual Verify fallback through the real seat adapter, task gateway and artifact-bound task creation. Supply the selected session at the dispatch assignment boundary and run the real queue with its fake recipient TUI. Inject a queue-save fault while the recipient is busy, resume the same intent, reopen the queue services over the same database, and require one complete transcript-confirmed `UserPrompt` with the persisted task identity. Supply that task’s answer at settlement and verify the applied verdict and combined cost. This exercises durable dispatch brief recovery and recipient observation in Integration. Unit covers the adapter's create/read/cancel contract and has no persisted task, live queue or recipient transcript. The integration fixture stands in for fleet seat selection, the native TUI and agent settlement.

| Case | Method | Acceptance and regression oracle |
|---|---|---|
| V-5 / R-5 | `Shutdown_during_fallback_preserves_paid_attempt_exactly_once_on_resume` | Cancel the executor after the billed first reply while the fallback waits. Read Pending/Queued and $0.0042 from a fresh DB scope. Resume through a second executor and require the same node ID, $0.0052 total, one billed malformed call, one canceled call and one later accepted call in order. |
| V-6 / R-6 | `Verify_exhausts_before_the_lease_when_individually_valid_attempts_take_too_long` | Fake time admits a 90-second primary and starts a fallback that would answer after 220 more seconds. Require exhaustion and commit before 300 seconds, retained first spend and no winner. |
| V-7 / R-7 | `Production_chat_schema_failure_contributes_to_the_persisted_run_total` and `Billed_chat_schema_failure_keeps_usage_and_cost_in_the_fallback_chain` | A stub handler returns billed empty and length-limited OpenAI-compatible replies. Assert actual adapter use, ledger usage/model/cost and full persisted run total after fallback. |
| V-8 / R-8 | `Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity` | A successful, paid context score precedes two malformed verifier calls. Assert selection reaches Verify, its call is first, the total includes all three, and all verifier identity fields are absent. |
| V-9 / R-9 | `Unsupported_document_major_cannot_drop_a_finding` and `A_declared_unsupported_major_is_never_repaired_as_headerless` | Document majors 2, 99999999999 and -1 cannot contribute a verdict. The parser rejects them and the valid fallback keeps the finding the first reply would have dropped. |
| V-10 / R-10 | `Seat_fallback_reaches_one_durable_recipient_after_enqueue_failure_and_queue_restart` | Require a persisted task linked to this Verify node, a failed initial enqueue with zero submissions, one persisted pending brief while busy, the same row after reopening the queue, one complete matching `UserPrompt`, and one applied seat verdict. |

### Round 2 positive controls

Every entry remains pending for SourceLanding Mutation. The integration methods are in `Antiphon.Tests.Review.ReviewVerifierRecoveryTests`; the others are in `Antiphon.Tests.Review.ReviewVerifyUnitsTests`.

| PC | Compiling defect | Exact method and decisive assertion |
|---|---|---|
| PC-12 | In `ReviewWorkflowExecutor.ReleaseAsync`, omit the interrupted usage and ledger writes. | `Shutdown_during_fallback_preserves_paid_attempt_exactly_once_on_resume`. The resumed total is $0.001 instead of $0.0052. |
| PC-13 | In `ReviewWorkflowExecutor.RecordUsage`, add the cumulative node charge to the run instead of the current usage delta. | `Shutdown_during_fallback_preserves_paid_attempt_exactly_once_on_resume`. The resumed total double-counts the interrupted charge. |
| PC-14 | In `ReviewWorkflowExecutor.StartVerifyDeadline`, return an uncanceled source with no timer while preserving the time-remaining calculation. | `Verify_exhausts_before_the_lease_when_individually_valid_attempts_take_too_long`. The admitted 180-second fallback reaches its late reply at 310 seconds and the deadline-exhaustion assertion fails. |
| PC-15 | In `CompletionChain.CompleteAsync`, zero the failure call’s reported tokens and cost. | `Production_chat_schema_failure_contributes_to_the_persisted_run_total`, empty/stop and truncated/length. The persisted total omits $0.0042. |
| PC-16 | In `VerifyAsync.Usage`, use the merged usage identity when no verifier was admitted. | `Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity`. The scorer is recorded as the verifier. |
| PC-17 | In `VerifyAsync.Usage`, put the verifier before selection in the usage merge while preserving the explicit identity override. | `Exhausted_verifier_keeps_scorer_spend_in_order_without_borrowing_identity`. The scorer is third instead of first. |
| PC-18 | In `AbfParser.Build`, check the declared major only when it fits in an integer, so a null major proceeds to `Fill`. | `Unsupported_document_major_cannot_drop_a_finding`, 99999999999. The first response drops C1. |
| PC-19 | In `AbfParser.Build`, substitute the consumer's major for a negative declared major before applying the support check. | `Unsupported_document_major_cannot_drop_a_finding`, -1. The first response drops C1. |

## Round 3 review repairs

Final Review `0aa7fb32` reviewed `77c75f3e1a96cb966a47c4f12556eaea055f81ea`. The lease admission invariant is that each Verify completion starts only while its full timeout fits before the current cutoff. The accounting invariant is one charge per returned billed response. The response integrity invariant is that only an admitted ABF answer contributes a verdict. The seat invariant is one transcript-confirmed brief and one applied verdict from the durable assignment after the first insert fails.

| Case | Exact method or variant | Acceptance and regression oracle |
|---|---|---|
| V-6 / R-6 | `Verify_does_not_start_a_fallback_that_cannot_fit_the_lease`, 300 s and 60 s leases | Fake time leaves 195 s and 15 s for entries configured for 240 s and 20 s. The seat is never invoked, the billed primary is the only ledger row, and Verify settles before expiry. A second executor cannot claim the active run and finds no work after expiry. The companion timer test starts an entry whose timeout fits and still proves the outer deadline cancels a late response. |
| V-7 / R-7 | `Production_chat_schema_failure_contributes_to_the_persisted_run_total`, array, scalar and empty object. `Scorer_http_failure_preserves_reported_billing_once_through_fallback`, those bodies, known parsed usage, a malformed scorer answer with reported usage, and a transport failure. | The primary's HTTP 200 cost header yields $0.0042 even for an unusable body. Both production chain ledgers reach $0.0052 with the fallback, without duplicate spend. Known token usage and model survive the scorer wrapper. A failure with no response yields $0 for the primary. |
| V-7 / R-7 | `Production_chat_schema_failure_contributes_to_the_persisted_run_total`, readable partial ABF with content filter, refusal or safety finish, and message refusal. | The fallback supplies the verdict despite readable facts in the primary body. The primary is a billed schema failure, and its usage and cost remain in the ledger. |
| V-9 / R-9 | `Explicit_malformed_abf_declaration_cannot_be_repaired_as_headerless`, space, tab, BOM, case, later line, malformed version token, and omitted header. | Explicit malformed declarations yield fallback and the finding is kept. A genuinely headerless response still drops the finding through tolerant repair in one call. Canonical unsupported majors and the full conformance corpus remain covered. |
| V-10 / R-10 | `Seat_fallback_reaches_one_durable_recipient_after_enqueue_failure_and_queue_restart` | Inject the first insert failure, dispose the queue graph and assert zero rows. Production `AgentSessionService.ResumeInterruptedLaunchAsync` recovers the brief from the durable running assignment in a fresh graph. Repeating recovery yields one queue receipt and one complete, matching prompt. Resolve the delivered spill, check its payload against the durable goal, and require the seat verdict and exact combined spend. |

V-5's graceful shutdown and resume still records the completed paid attempt exactly once. Crash durability across abrupt loss or a second cancellation, scorer batch interruption in Units mode, commit-before-status fencing, wall-clock takeover fencing and older-executor rollback resume remain deferred to the follow-up card. This slice makes no promise of crash recovery.

### Round 3 positive controls

All controls await SourceLanding Mutation. PC-18 and PC-19 now exercise version admission after a canonical header is recognized. The original scanner mutations also reach the new malformed-declaration guard, which rejects the response before headerless repair.

| PC | Compiling defect | Exact method and decisive assertion |
|---|---|---|
| PC-20 | Remove the remaining-budget check in `CompletionChain.CompleteAsync`. | `Verify_does_not_start_a_fallback_that_cannot_fit_the_lease`, 300 s and 60 s. The fallback is invoked. |
| PC-21 | Clear the captured header cost on the non-object JSON failure in `CompletionHttp.SendAsync`. | `Production_chat_schema_failure_contributes_to_the_persisted_run_total`, array and scalar. The ledger charges $0.001 instead of $0.0052. |
| PC-22 | Drop the copied billing fields when `ChatDecisionModel.DecideAsync` replaces the completion exception. | `Scorer_http_failure_preserves_reported_billing_once_through_fallback`, array, scalar, empty object and known parsed usage. The scorer ledger omits $0.0042. |
| PC-23 | Drop the failure billing fields from the call built by `DecisionChain.TryEntryAsync`. | `Scorer_http_failure_preserves_reported_billing_once_through_fallback`, array, scalar, empty object, known parsed usage and malformed scorer answer. The scorer ledger omits $0.0042. |
| PC-24 | Bypass the finish-reason and explicit refusal checks in `OpenAiChatCompletionModel.SendAsync`. | `Production_chat_schema_failure_contributes_to_the_persisted_run_total`, content filter, refusal and safety finish, and message refusal. The primary supplies the verdict. |
| PC-25 | Bypass the malformed declaration check in `AbfParser.Select` before headerless repair. | `Explicit_malformed_abf_declaration_cannot_be_repaired_as_headerless`, space, tab, BOM, case, later line and malformed version token. The first response drops C1. |
| PC-26 | In `AgentSessionService.RecoverRunningDispatchBriefAsync`, ignore assignments with a non-null `ReviewerRunId` when looking up the running task. | `Seat_fallback_reaches_one_durable_recipient_after_enqueue_failure_and_queue_restart`. The real resume path cannot reach the injected queue insert for a durable reviewer assignment. |
| PC-27 | In `AbfParser.Select`, also return `MissingDocument` in the guarded mode when there is no declaration. | `Explicit_malformed_abf_declaration_cannot_be_repaired_as_headerless`, omitted header. The primary is rejected and the finding is kept instead of dropped. |
| PC-28 | In `ChatDecisionModel.DecideAsync`, permit the scorer answer parser to throw its original uncharged exception. | `Scorer_http_failure_preserves_reported_billing_once_through_fallback`, malformed scorer answer with reported usage. The scorer ledger omits $0.0042. |

## Risk and activation

- A malformed entry advances to the next configured entry once. The completion attempt ceiling is the configured chain length per Verify execution. Provider deadlines and outer cancellation remain in effect. A readable first response still costs one attempt and the single-entry failure makes one attempt. There is no added loop, same-entry repair, escalation, fan-out, timeout increase or absolute dollar limit. Incremental spend comes from reached successors and their existing adapter pricing. Operational sizing uses chain length and provider deadlines/output budgets.
- Parse and accepted-answer state are local to the sequential call. Independent walks retain existing concurrency, and cache discard targets rejected text inside the existing step scope. Verify measures the remaining budget with the same time provider as its deadline and preserves the configured 15-second reserve. Graceful host cancellation commits the completed paid prefix through the executor release path. Regular settlement owns the terminal verdict.
- The run's Verify execution is the diagnostic surface for malformed exhaustion. The existing PR summary can still use its generic skipped-verification wording on continue. Changing Publish wording/templates, cost-footer aggregation, approval rules, default workflow policy or graph is outside S1. So are partial-answer fallback, FixVerify, new audit schema, provider routing/config changes, migrations, cache key stabilization, and production replay.
- Restart designation **SERVER** on activation. The Code slice is server application logic. Activate via the ordinary qualified release and confirm the running server SHA. Publishing the plan has no activation step.

## Operator decisions

- No decision blocks TestDesign. D-3 keeps the configured continue/stop contract. A global stop, mandatory human gate, or PR-summary change after all entries reject an answer would be a separate product decision.
- Use the existing configured provider ladder. Selecting a default stronger provider, setting a distinct dollar/latency cap, or revising cost presentation for mixed-basis attempts is separate from response admission.

## Verification design

### Inspection

- `ReviewVerifyUnitsTests` and its `VerifyWorld`, `ScriptedCodeHost` and `ScriptedCompletions` exercise the actual Verify node and completion chain, from the collated finding through applied verdict and node output. The in-process adapter records calls at the invocation seam. V-1 through V-4 cover the boundaries changed by D-1 through D-5.
- `AbfParser.ParseDecisionResponse`, `AbfTypeRules.DecisionResponse` and `ToAnswer` define tolerant parsing, request identity, folded last-answer precedence, and synthesized refusals. V-1 and V-3 observe admission through provider order and the applied result.
- `CompletionChain.CompleteAsync`, `DecisionChainException.SummarizeCalls`, `NodeUsage.From` and `Add`, `NodeDecisionFields.StoredOutput` and `ReadCalls`, `ReviewWorkflowExecutor` result handling, and `ReviewTraceExport.StoredCalls` connect the accepted completion and paid attempts to their consumer. V-1 and V-2 use the executor's real serializer and reader. Inspection covers the unchanged executor mapping to `FailedContinued` or `Failed`, the single run cost addition, and how trace export consumes the serialized calls.
- `ReviewModelCacheKey.Completion` and `Hash` define the provider-specific canonical keys. V-4 pins the exact serialized request and canonical keys. The cache transaction and the existing rejection/cancellation seams remain covered by the existing `ReviewModelCacheTests` and `CompletionModelTests` in qualification.

### Delivery inventory

Verify hands one request to the existing sequential `CompletionChain`. Validation newly makes a configured successor reachable. Its destination, adapter request bytes, task creation, persistence, retry and recovery stay on the existing adapter paths. For HTTP, the received response is the adapter's awaited completion. For a seat, `DelegationCompletionModel` creates an existing review-completion task, uses the returned task ID to read its terminal report, and cancels the task on timeout. The adapter binds a terminal report to the durable task ID at that boundary. The matching complete `UserPrompt` in the recipient transcript remains the evidence for session-input delivery. The scripted adapter stands in for both transports here. Provider invocation establishes reachability, and the applied `C1` verdict and corresponding audit row establish answer consumption by Verify. These tests make no claim about live task dispatch, session-input delivery, queue persistence or crash recovery. Round 2 adds the Integration acceptance witness documented above.

### Proves it works now

Each case creates a fresh in-process `VerifyWorld` and executes the actual node. The replay report supplied the cheap-first and strong-fallback shape. The test response text is synthetic because the issue supplies no replay payload bytes. [GitHub #151](https://github.com/michal-ciechan/Antiphon/issues/151)

| ID | Recipe and variant | Case and test | Oracle and reachability | Classification |
|---|---|---|---|---|
| V-1 | Default workflow, diff context, real completion chain with a scripted HTTP entry then a scripted Seat entry | `Malformed_verifier_response_falls_back_with_both_calls_accounted`. Empty, whitespace, bare prose, legacy JSON, truncated JSON, wrong ABF schema, unsupported ABF syntax, foreign response ID, truncated ABF, unknown `noul` literal, unknown question, empty answer set, and overwritten refusal. | Every payload reaches the first successful adapter return. The second entry drops C1 at facts 0.1, retains the assessment and reason, and has no degradation. Require cheap then strong at the adapter and in `ReadCalls`, `SchemaFailure` then `ok`, the strong provider attribution, UTC starts, and exactly 2100 input tokens, 140 output tokens, and $0.0072 with the two cost bases. | Unit, baseline red, 13 independent results |
| V-2 | Same two-entry fixture with both replies unreadable, default continue and configured stop | `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | Two invoked entries, ordered `SchemaFailure` entries, no winning verifier, total billed once. Require `Verifier failed: no readable decision-response/1.0`, both aliases and failure classes, C1 retained as unverified, no assessments or drops, and typed stop output even without context. | Unit, baseline red, 2 independent results |
| V-3 | Cheap response only, with strong available and its invocation treated as an error | `Readable_verifier_response_preserves_verdict_and_single_call`. Complete, wrapped with missing end, a readable facts record with a truncated tail, worth-only, explicit refusal, effective refusal after a folded duplicate, and one finding omitted. | Every readable shape reaches the original verdict loop, uses one call, and matches the captured UTF-8 result and audit bytes. The snapshot omits stopwatch latency, checked independently, and keeps the pinned UTC start. Existing severity and two-finding tests cover kept and summary-only outcomes as well. | Unit, baseline green, 7 independent results |
| V-4 | Fixed run ID, pinned diff and ordered synthetic evidence, each provider independently reachable as a sole entry at base | `Verifier_completion_request_and_cache_key_match_baseline` | Compare exact serialized request bytes and the canonical cache key to independently pinned fingerprints per provider. V-1 repeats the same fingerprints for actual fallback and compares both requests byte-for-byte. | Unit, baseline green, 2 independent results |

### Guards the regression

- R-1. A successful transport carrying unusable text must reach the fallback and apply its readable answer. V-1 requires verified C1, its drop record, and independent invocation order.
- R-2. Wholly unreadable exhaustion cannot masquerade as a verdict or lose paid attempts. V-2 asserts both policy variants, retained unverified C1, and the two-call typed audit and usage.
- R-3. Repairable, partial, and explicitly refused answers keep their existing results. V-3 compares the stable serialized result and one-call audit to the captured baseline.
- R-4. Validation must preserve cache identity. V-4 checks both provider keys and V-1 checks those same keys and request bytes on the real fallback path.

### Guard inventory

| Guard | Plan reference and invariant | Positive control |
|---|---|---|
| G-1 | D-1 invokes admission inside the completion chain, so unusable transport successes advance. | PC-1 |
| G-2 | D-2 binds the ABF response to the requested identity and answers. | PC-2 |
| G-3 | D-2 rejects synthesized refusals and superseded explicit refusals. | PC-3 |
| G-4 | D-2 admits a surviving requested probability despite a repair or missing question. | PC-4 |
| G-5 | D-2 admits the last effective explicit refusal on a requested answer. | PC-5 |
| G-6 | D-3 loud exhaustion carries its ordered failure diagnostic. | PC-6 |
| G-7 | D-3 honors the authored continue/stop policy and leaves findings explicitly unverified. | PC-7 |
| G-8 | D-3 returns typed terminal output without context so the execution records the ledger. | PC-8 |
| G-9 | D-4 attributes successful fallback spend and winner to the ordered chain ledger. | PC-9 |
| G-10 | D-4 spends the exhaustion ledger once even with no winning verifier. | PC-10 |
| G-11 | D-5 leaves the original provider-specific cache identity and request bytes intact. | PC-11 |

### Positive controls

The source links identify the guard statements in the pushed Code revision. The Code report records its full SHA. Rebind those statements to the landed snapshot before running controls. All methods are in `Antiphon.Tests.Review.ReviewVerifyUnitsTests`. Mutation uses the exact method filter and verifies the named variant's decisive assertion before restoring and rerunning that same method green. Other variants may also fail under a control. This Code stage runs V/R and leaves every control pending.

| PC | Compiling defect | Exact method, variant and expected red assertion |
|---|---|---|
| PC-1 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L630). Break G-1 by calling the chain overload without validation, then evaluating the existing validator on the returned text and returning the unverified result on false. | `Malformed_verifier_response_falls_back_with_both_calls_accounted`, bare prose. `output.Verified` is false. |
| PC-2 | [ABF request-ID check](../../../server/Application/Review/Abf/AbfTypeRules.cs#L178). Break G-2 by removing the ABF parser’s request-ID mismatch rejection while preserving the requested question schema. | `Malformed_verifier_response_falls_back_with_both_calls_accounted`, wrong response identity. The model seam sees only `cheap` and fails the exact invocation-order assertion. |
| PC-3 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L622). Break G-3 by admitting a refusal from any raw answer record with the requested folded name, regardless of the last effective record. | `Malformed_verifier_response_falls_back_with_both_calls_accounted`, overwritten refusal. `output.Verified` is false. |
| PC-4 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L619). Break G-4 by requiring every requested answer to have a probability or written refusal. | `Readable_verifier_response_preserves_verdict_and_single_call`, facts survive truncated tail. The fallback adapter is invoked and the one-call reachability oracle fails. |
| PC-5 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L619). Break G-5 by keeping only the usable-probability admission arm. | `Readable_verifier_response_preserves_verdict_and_single_call`, effective refusal. The fallback adapter is invoked and the one-call reachability oracle fails. |
| PC-6 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L649). Break G-6 by replacing the malformed-exhaustion prefix with the old generic `No verifier answered`. | `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend`, continue. The diagnostic prefix assertion fails. |
| PC-7 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L527). Break G-7 by routing the configured stop through the same degraded success as continue. | `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend`, stop. The `NodeResultKind.Failed` assertion fails. |
| PC-8 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L529). Break G-8 by restoring null stop output when there are no context selections. | `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend`, stop. The `VerifyOutput` assertion fails before `ReadCalls` could lose the ledger. |
| PC-9 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L655). Break G-9 by passing only the winning call to the successful Usage calculation.From`. | `Malformed_verifier_response_falls_back_with_both_calls_accounted`, bare prose. The `2100/140/0.0072` totals assertion fails. |
| PC-10 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L652). Break G-10 by passing selection usage alone to the unverified result on chain exhaustion. | `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend`, continue. The non-null usage assertion fails. |
| PC-11 | [VerifyAsync](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L590). Break G-11 by adding one trailing LF to the submitted request instructions. | `Verifier_completion_request_and_cache_key_match_baseline`, cheap. The exact request fingerprint assertion fails. |

### Round 1 scope exclusions

- CARD-2299/#150 replay-stable IDs, unanswered-only retry, FixVerify, new transport behavior, live replays and deployment.
- Database persistence and exported spans use existing consumers. Tests assert the exact serialization boundary and inspect the unchanged executor and export wiring. Provider rejection stopping, provider unavailability, cache discard/charging, and cancellation maintain their existing qualification fixtures. Mixed failure diagnostic precedence and context-selection spend in the terminal branch are inspected at Code review. The direct exhaustion cases deliberately omit context to reach the output-retention branch.

### Round 1 tests affected

`ReviewVerifyUnitsTests` was the only product test class changed in Round 1. The repository guard selections are `TestLaneCategoryGuardTests`, `TestFixtureCleanupGuardTests`, and `PlanCheckpointClassSelectionGuardTests`, including its `C2082_Repository_readers_belong_to_the_invariant_namespace` method. No migration, public DTO/route, operation label, remote script function, or statement budget changes.

### Predecessor and parity evidence

Server2 ran the exact class once with the unchanged verifier at `5e75db73b8f4c97634c639a595487658a0df1cd8`. The 66-result TRX has 49 passes, 17 failures and zero skips. All 13 V-1 cases failed at `output.Verified` with expected `True` and actual `False`. Both V-2 cases failed at the exhaustion prefix. The actual message was `The verifier's answer is not a decision-response/1.0 for verify-11111111111111111111111111111111-1: missing-document`. Seven V-3 cases and all 42 existing cases passed. The two initial V-4 cases hit a fixture assumption about input names. The recorded request JSON contains `findings`, `pr-description` and `diff`, in that order. The pinned tests retain those bytes, including the run-scoped request ID.

```text
CHECKPOINT CP-1-base commit=5e75db73b8f4c97634c639a595487658a0df1cd8 build=ok filter=/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/* executed=66 passed=49 failed=17 skipped=0 trx=/work/worktrees/ws-09-d2/.antiphon/checkpoints/c2298-base/CP-1-base-20261206-070245-dd51/run.trx slot=granted waited=0s dirty=0 source=5e75db73b8f4c97634c639a595487658a0df1cd8 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1-base EXIT CODE: 1
```

The row recorded red and exit 1. The standalone top-level summary labels non-green rows `source_ineligible` even with a clean, verified row source. Use the raw TRX and the row's source and build identities for predecessor evidence. The readable snapshots came from that TRX. A local capture probe loaded the same provenance-bound test assembly and ran its Verify fixture to record the exact request bytes and keys before pinning the digests. The CRLF key alternative is derived from the unchanged multiline instructions for CRLF checkouts and is unmeasured on Windows.

The correction run selected only the two parity methods at `990c39b68a80dc6c72cc3e8caafca5ad56616a56`. All seven readable snapshots and both provider request/cache fingerprints passed against the unchanged verifier. Its separate isolated build was required to correct the input-name assumption and execute the pinned assertions. The full class was not repeated.

```text
CHECKPOINT TD-parity commit=990c39b68a80dc6c72cc3e8caafca5ad56616a56 build=ok filter=/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/(Readable_verifier_response_preserves_verdict_and_single_call*)|(Verifier_completion_request_and_cache_key_match_baseline*) executed=9 passed=9 failed=0 skipped=0 trx=/work/worktrees/ws-09-d2/.antiphon/checkpoints/c2298-parity/TD-parity-20261206-071911-9281/run.trx slot=granted waited=0s dirty=0 source=990c39b68a80dc6c72cc3e8caafca5ad56616a56 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT TD-parity EXIT CODE: 0
```

### Qualification guard evidence

All nine requested guard cases passed from the assembly built at `990c39b68a80dc6c72cc3e8caafca5ad56616a56`. The guard assembly hashes matched the parity build ledger before and after execution.

| Guard | Exact selected scope | Passed | Evidence |
|---|---|---:|---|
| Test lane | `TestLaneCategoryGuardTests` | 2 | `c2298-guard-recheck/main.trx` |
| Plan class selection | `PlanCheckpointClassSelectionGuardTests`, including `C2082_Repository_readers_belong_to_the_invariant_namespace` | 6 | `c2298-guard-recheck/main.trx` |
| Git fixture cleanup | `TestFixtureCleanupGuardTests.Git_fixtures_use_read_only_safe_directory_cleanup` | 1 | `c2298-fixture-cleanup/run.trx` |

The no-build main guard invocation first passed its eight TUnit cases. Its checkpoint receipt refused output custody because nested discovery created an empty `TestResults` directory in the sealed root. The build-slot-gated direct recheck ran the same two classes from the stamped assembly in 127.02 s of TUnit time. The fixture test ran from a byte-identical private copy because TUnit excludes discovery in the staged `ref-invariant-census` directory. It took 8.21 s. These are explicit TestDesign guard runs outside CP-1.

```text
CHECKPOINT TD-guards commit=990c39b68a80dc6c72cc3e8caafca5ad56616a56 build=reused filter=/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)|(PlanCheckpointClassSelectionGuardTests*)/* executed=0 passed=0 failed=0 skipped=0 trx=/work/worktrees/ws-09-d2/.antiphon/checkpoints/c2298-guards/TD-guards-20261206-072945-f6f3/run.trx slot=granted waited=45s dirty=0 source=990c39b68a80dc6c72cc3e8caafca5ad56616a56 sourceState=clean buildSource=mismatch sourceMode=head
CHECKPOINT TD-guards EXIT CODE: 2
```

### Cost

- **Ordinary Code floor** is 25 estimated minutes for CP-1, including one isolated build of `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/*`. The 60-minute total deadline is `max(30, 2 × 25 + 10)`. Slot admission is separately bounded. The 25-minute row deadline is approximately twice the slower observed Linux wall time. This two-observation budget is provisional. Take up to five comparable observations from scheduled CARD-2298 runs before replacing it with a measured p95.
- **Measured TestDesign floor.** The two checkpoints took 22.53 minutes of measured wall time. The predecessor checkpoint wall was 725.18 s, with 0 s slot wait and 493.17 s MSBuild elapsed. The recorded host spans were 8.57 s startup, 1.50 s test wall and 0.82 s teardown, or 10.89 s total. TRX per-result p95 was 1.27 s for the class. The reason and accounting fixtures use in-process fake model and host calls. Per-call preparation and teardown are uninstrumented. The remainder includes checkpoint source checks and host work outside the recorded test process. Host was Linux x86-64 with 24 reported cores, load 18.92/27.98/28.75 and SDK 10.0.404. The parity-only correction took 626.52 s checkpoint wall, with 0 s slot wait, 365.98 s MSBuild elapsed, and 9.86 s test-host wall. Startup, test wall, and teardown were 8.67, 0.55, and 0.64 s. The guard evidence above records separate timings.
- **Class cost and roster.** `refresh-nightly-class-costs` and `export-expected-duration-roster` wrote the Linux sample from the exact 66-result predecessor TRX to ignored `.antiphon/checkpoints/c2298-testdesign-class-costs.json` and `.antiphon/checkpoints/c2298-testdesign-expected-duration-roster.json`. The 33.4 s sum is per-result duration including concurrent overlap. It measures the predecessor and includes the two initial fixture failures. The canonical Windows ledger has no row for this class and the owner tool only adds new rows from the ledger's primary platform. Canonical timing awaits a Windows qualification sample.
- **Positive-control floor**, when commissioned after landing, is an estimated 22 minutes for the eleven exact method filters in the positive-control table, at one minute per incremental red or restored green leg. A separate cold build/setup is provisionally 12 minutes. Estimated total for ordinary V/R, cold mutation setup, and the red/restore/green cycles is `25 + 12 + 22 = 59` minutes. Reuse one native incremental output for sequential controls and remeasure the first leg. The one Code build saves three cold builds versus one per V-method, or 24.7 minutes at the measured 8.22-minute predecessor MSBuild time. No mutation ran during TestDesign.

The original handoff had 11 guards and 11 distinct mappings. Round 2 adds PC-12 through PC-19. Round 3 adds PC-20 through PC-28. All recipes await binding to the landed snapshot.

### Code handoff

Review the Round 3 delta from `77c75f3e1a96cb966a47c4f12556eaea055f81ea` for blockers. The caller commissions SourceLanding Mutation for PC-1 through PC-28 after ordinary Review. The original landing owner is `a7a17dd6-e19e-451f-a8e2-1716bddd107e`. Restart designation is **SERVER** on activation.
