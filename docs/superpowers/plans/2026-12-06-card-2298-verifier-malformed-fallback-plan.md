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
- **D-4. Use the chain ledger once.** On success use `NodeUsage.From(answered.Calls, answered.CostUsd)`; on failure use the exception calls and their summed cost. Merge context-selection usage once with `NodeUsage.Add` and let the executor write the node and increment run cost once. Preserve each attempt's returned tokens, cost and basis (`actual` for billed HTTP, `api-equivalent` where reported), provider alias, entry, configured transport, resolved model, outcome, latency and UTC start. Cache hits retain the wrapper's zero charged cost and tokens. Unavailable/skipped entries carry their existing accounting. The node's served-by attribution comes from the admitted completion using existing `NodeUsage` behavior. Exhaustion has no winning verifier; any context-selector usage remains independently identifiable in its calls. Per-attempt basis is authoritative for mixed providers. The legacy node-level basis, PR cost rollup and cache savings rollup retain their existing semantics. Changing them globally or adding totals from both traces and node usage would misstate historical or current spend.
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

Use the real Verify step and `CompletionChain` with the in-process `ScriptedCodeHost` and `ScriptedCompletions` already used by `VerifyWorld`. Use the default workflow and collated major-severity `C1` at `Lease.cs:2`. For the one-finding fixtures pin run ID `11111111-1111-1111-1111-111111111111`, iteration `1`, the default facts threshold `0.5`, and chain `completions-cheap`. Use provider aliases `cheap` (entry 0, Http, `cheap-resolved`) and `strong` (entry 1, Seat, `strong-resolved`). They return respectively `(1200, 80, 0.0042m, actual)` and `(900, 60, 0.003m, api-equivalent)` for (input tokens, output tokens, cost, basis). Assert actual invocation order at the model seam, independent of persisted trace observations. Keep each method one TUnit result.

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
| V-1 `Malformed_verifier_response_falls_back_with_both_calls_accounted` | First pass bare prose, then separately the rejected forms from the response-admission table using a fresh world for each. `strong` returns the fixture above. Expect `C1` dropped, `Verified=true`, matching assessments/reasons, no degradation, exactly two invocations and two persisted `decisionCalls` in order (`SchemaFailure`, `ok`). Assert winning provider/transport/model, each cost basis and timing metadata, totals `2100/140/0.0072m`, and no third call. Round-trip the result via `NodeDecisionFields.StoredOutput` and `ReadCalls`. | The first scenario's fallback call is absent and the verdict remains unverified. This is the single required red execution. |
| V-2 `Malformed_verifier_chain_exhaustion_reports_failure_and_keeps_spend` | First return the same prose. Second return matching ABF header and response ID with `=== answer facts_c1\nvalue:` and EOF. Exercise continuing and stop policy. Require the specific exhaustion reason, retained `C1`, no assessments or drops, `Verified=false`, and `unverified` decision. Assert two `SchemaFailure` traces including on stop without context, combined usage once and no winning verifier. For continue assert the degraded result consumed as `FailedContinued`; for stop assert `NodeResultKind.Failed`. Verify executor mapping by inspection of its existing result handling. | Only the first provider ran. The specific terminal reason, two failed trace entries, and complete spend assertions fail. Run V-2 in green with V-1 under the single-witness policy. |
| V-3 `Readable_verifier_response_preserves_verdict_and_single_call` | Return the accepted fixture from `cheap` and make `strong` fail the test if invoked. Pin serialized `VerifyOutput`, summary, degradation, winner and usage against the base with fixed inputs. Include separate fresh fixture cases for a truncated tail after a complete facts score, explicit `refused: true` with a reason, and a valid C1 pair with C2 omitted. Confirm the existing kept, dropped, summary-only and unverified outcomes through this test and the existing class roster. | Green compatibility witness. |
| V-4 `Verifier_completion_request_and_cache_key_match_baseline` | Capture the actual request on the base using the fixed identity, context/diff and fake provider options. Freeze the base UTF-8 request material and SHA-256 key from `ReviewModelCacheKey.Completion` and `Hash` before editing production. Assert the same bytes/key for the first provider after the change, the same request bytes supplied to the fallback, and its independently keyed provider material. Pin the baseline key in test data, rather than recomputing the expected hash from the post-edit request. | First-provider parity is green at base. Fallback request parity is exercised after V-1 makes that call reachable. |

Require the intended product assertion on red in a fresh TRX. Inspect the run trace path from `NodeDecisionFields.ReadCalls` into `ReviewTraceExport` and the run cost write in `ReviewWorkflowExecutor`. The scripted fixtures run entirely in process. TestDesign specifies the baseline byte capture and refines the assertions and cost estimate.

### Checkpoints

Portable server Review Unit lane. Both placement GETs returned 200. The effective global default resolves to an eligible Linux runner, with no kind overrides. Re-read placement at dispatch and omit `--runner` and `--platform`. The single direct class has 26 source methods expanding to 42 results at base, plus four planned methods. Exact namespace/class segments need no OR. The intended class and method names have no suffix collisions in the source roster.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2298-verifier-green/` | portable-review-verifier | `/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/*` | V-1, V-2, V-3, V-4 | 46 passed, 0 failed or skipped | 46 | 10 |

Commit and push tests before red and the fix before green. Bind each run to its committed HEAD. Use an isolated single-row invocation for the exact V-1 red method and inspect its fresh TRX before editing production. For green use the checkpoint plan launcher with CP-1 and wait through exit 75 until terminal. If the plan launcher receives HTTP 422 before execution, record the refusal and run the same selection through the supported single-row command. The row takes the same host build slot, and a slot timeout is a row not run. Keep the unedited CHECKPOINT lines, exact SHAs and method identities.

```sh
scripts/antiphon checkpoints row --name CP-1-red --project tests/Antiphon.Tests \
  --output-path bin-c2298-verifier-red/ \
  --filter '/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/Malformed_verifier_response_falls_back_with_both_calls_accounted' \
  --min-executed 1 --expect Malformed_verifier_response_falls_back_with_both_calls_accounted \
  --results-root .antiphon/checkpoints/c2298-red --row-timeout 20m --slot-wait-minutes 10 \
  --expected-source-sha "$(git rev-parse HEAD)"

scripts/antiphon checkpoints run \
  --plan docs/superpowers/plans/2026-12-06-card-2298-verifier-malformed-fallback-plan.md \
  --rows CP-1 --row-timeout 20m --results-root .antiphon/checkpoints/c2298-plan \
  --expected-source-sha "$(git rev-parse HEAD)"

# Green after a plan launcher HTTP 422
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests \
  --output-path bin-c2298-verifier-green/ \
  --filter '/*/Antiphon.Tests.Review/ReviewVerifyUnitsTests/*' \
  --min-executed 46 --expect ReviewVerifyUnitsTests \
  --results-root .antiphon/checkpoints/c2298-green --row-timeout 20m --slot-wait-minutes 10 \
  --expected-source-sha "$(git rev-parse HEAD)"
```

### Qualification guard rows

These requested guard rows belong to the repository invariant qualification lane and use its built test artifacts. The brief's later testing policy limits ordinary execution to the direct changed class. These remain qualification rows outside the Code checkpoint manifest. Counts come from current unparameterized source methods. Times are provisional execution-only estimates after build.

| Guard | Project | Exact class filter | Expected | Estimate |
|---|---|---|---|---|
| Hosted pump cancellation | `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/*` | 10 pass, 0 fail/skip | 1 min |
| Test lane | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | 2 pass, 0 fail/skip | 30 s |
| Fixture cleanup | `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | 1 pass, 0 fail/skip | 45 s |
| CARD-2082 reader and selection guard | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` | 6 pass, 0 fail/skip | 2 min |
| CARD-2082 historical selection | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/HistoricalCheckpointCaseSelectionTests/*` | 1 pass, 0 fail/skip | 30 s |

## Performance budget

One server Review Unit selection and one exact-method red within it. `Antiphon.Tests` builds against the existing `Antiphon.Server` reference and the repository's existing runner, test support and tool dependencies. The change adds no project edges. Other server consumers and the repository invariants remain on the ordinary rc qualification path. [Performance standards](../../testing-and-build.md#performance-standards)

| Phase | Provisional budget and ownership |
|---|---|
| Admission and build | Report lease wait independently, 45 s median and 421 s p90 in the historical proxy. Use a 10 min finite admission wait on the single-row form. The plan launcher uses its inherited 45 min admission limit and a separate derived execution budget. Budget about 9 min for each isolated, slot-leased build. |
| Test runner startup, prep, body and teardown | Budget about 1 min per selection including startup and TRX finalization. Target under 3 s per new method including its in-process fixture and disposal, and under 25 s total body time for the green class on the managed lane. Share normal assembly startup once. Reset only lightweight per-case walk/model state. No container, readiness polling, web host, database, migrations, snapshot/restore/clone or session startup is needed. |
| External calls and limits | Zero real model, HTTP, DB, Git CLI, shell or review-session starts in the new methods. Record the in-process provider/context fake spans when collecting phase timing. Retain filesystem and test runner costs in their proper phases. No new per-test sleep or timeout. Model result, cache-key material and timestamps are deterministic test inputs. |
| Batch and elapsed run | About 10 min per red and green checkpoint, 20 min combined active machine work across separate committed source tips, plus slot waits. Provisional `20m` per-row override is about 2x the 10 min estimate and currently covers the checkpoint's build/test deadline. Report actual separately from estimates. |

The Nov. 24-30 Linux mixed-load census has 105 `Antiphon.Tests` builds (median 507 s, p90 784 s) and small-row startup and execution medians of 12 s and 9 s. Its historical build sources vary. Its separately pinned desktop scratch build used `14f6931eb`. CARD-2082 offers older Linux checkout-guard timings for lane, fixture cleanup and selection. These are proxies. No comparable CP-1 or per-method p95 was measured during Plan. Retain the two authorized receipts and use up to five comparable observations as they become available through scheduled runs under CARD-2298. Avoid extra ordinary reruns for measurement. Record pinned source SHA, platform, host/load, exact class/method group, build/slot/runner timing and UTC run identity in ignored checkpoint receipts and phase records under `.antiphon/checkpoints/`. Use fresh TRX durations plus the existing phase recorder where available, with unknown phases and unattributed remainder identified separately. Derive future timeouts near 2x comparable measured p95. Any selection, batch or run expected or observed over 30 min goes to Debug with phase evidence. [Developer-loop timing census](../../investigations/2026-11-30-dev-loop-speed.md) [CARD-2082 class timing](2026-11-26-card-2082-class-timing.md) [Phase timing instructions](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514)

## Risk and activation

- A malformed entry advances to the next configured entry once. The completion attempt ceiling is the configured chain length per Verify execution. Provider deadlines and outer cancellation remain in effect. A readable first response still costs one attempt and the single-entry failure makes one attempt. There is no added loop, same-entry repair, escalation, fan-out, timeout increase or absolute dollar limit. Incremental spend comes from reached successors and their existing adapter pricing. Operational sizing uses chain length and provider deadlines/output budgets.
- Parse and accepted-answer state are local to the sequential call. Independent walks retain existing concurrency, and cache discard targets rejected text inside the existing step scope. Keep the current lease, supersession, cancellation and commit rules. The spend assertions cover completed responses and chain exhaustion. Host cancellation follows the existing executor release path and has no new durable node settlement.
- The run's Verify execution is the diagnostic surface for malformed exhaustion. The existing PR summary can still use its generic skipped-verification wording on continue. Changing Publish wording/templates, cost-footer aggregation, approval rules, default workflow policy or graph is outside S1. So are partial-answer fallback, FixVerify, new audit schema, provider routing/config changes, migrations, cache key stabilization, and production replay.
- Restart designation **SERVER** on activation. The Code slice is server application logic. Activate via the ordinary qualified release and confirm the running server SHA. Publishing the plan has no activation step.

## Operator decisions

- No decision blocks TestDesign. D-3 keeps the configured continue/stop contract. A global stop, mandatory human gate, or PR-summary change after all entries reject an answer would be a separate product decision.
- Use the existing configured provider ladder. Selecting a default stronger provider, setting a distinct dollar/latency cap, or revising cost presentation for mixed-basis attempts is separate from response admission.
