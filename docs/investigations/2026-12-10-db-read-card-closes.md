# Database-read card closes (task 4f8cf892)

Closed on 2026-12-10 from the audit `docs/investigations/2026-12-10-database-read-optimisation-status.md` (commit `6bf2327be3513fa333a88b6b9b800e473870daa0` on `feat/card-task-63b58d9c`). Every cited shipping commit below was an ancestor of `origin/master` `2a2a7340a9ac69477e07c9dacd28051f7fbbd4b9`. Open tasks on the Antiphon board (`Queued`, `Dispatched`, `Working`, `Blocked`, checks included) did not include any card in this table.

`scripts/antiphon card close` moves a card into the board's first terminal column, which is Done. No force override was used. Each close re-read the concurrency token in the write. No bound task was settled, and none was left working.

## Outcome

| Card | Decision | Commits | Gap |
|---|---|---|---|
| CARD-1888 | Closed Done, probe scope only | `17f77aa9e98322e3ef05feb7b3ae8bc7fd2f6572`, `3c3137f04ee702f98dbb046106906fce9012cdd8`, `0c0a65858f8e18fcb9c53d8995f46c00053d311f`, `e0a290c162b9568209d52924ae8d227964825051` | None for the probe. Whole-session reads stay on CARD-1969. |
| CARD-1886 | Closed Done | `85bf80440d4758e33d684f542f93ae5519a6f9fa`, `12cd804922d5112b286dca9697828d1f354e0c3f`, `7afdaefafbef490a5458a04b5ff939651d067e85`, `e959f0b33ba5f7e07d3dbcf7587198c344d8c043` | None for the JIT disable and the claim rewrite. The later desktop measurement lane was not run. |
| CARD-1910 | Closed Done | `4eeed7cecb448b77f36ecb8818fd961a6ced0252` | None for the rescan. The five-minute trace was not repeated. |
| CARD-1912 | Left in Review | `3cdd5a4c62c417cb2cb481d0cad09dfdc085971c`, `f658c8bd6375221fd1174a2cdd12d93a9fc20484` | The 60-second JIT trace was never recorded. |
| CARD-1913 | Left In Progress | Same two CARD-1912 commits. No CARD-1913 commit. | The same 60-second JIT trace was never recorded. |
| CARD-1914 | Closed Done | `250f0289af06287972bca17e357ed6a57728cbf4`, `3adaf53cf75a362c792fd7e8208709d6801f66ae` | None for the copy. The 60-second allocation trace was not repeated. |
| CARD-1972 | Closed Done, attribution slice | `e7b49bb46640db5e84ca5fcb083890e155404171`, `b6395bb0e25ee85a5e4555be32c1bd5690478046` | None for the counter. The counter does not remove a database read. |

## What each close covered

CARD-1888 ships a verified stored-prefix memo. S2 and S3 both landed, so the unsafe S2 commit is not alone on master. S4 aggregates the idle check in SQL. The review-tip objects `513268613dcca65745519988367f506244ee5eca` and `6c1b5acb4fab817d762b52a63b3c35463aff8102` are not ancestors; the four commits in the table are the landed replays. Operator decision F-2 (2026-11-17) split the other whole-session reads onto CARD-1969. The audit measured `session-state.identity` at 1.6 queries/s and about 9 rows/call, under the card's below-10 target.

CARD-1886 turns JIT off on application connections (`-c jit=off`) and replaces the high-estimate claim with one parameterised statement that expands only that session's channel keys. The audit measured the live claim at 2.9 queries/s and 0.06 ms. The plan's later measurement lane (production `jit_functions`, a matched 10-minute Postgres CPU window, and a live EXPLAIN) was not run. That lane is not a plan action.

CARD-1910 indexes real prompts once per select (`TaskReportTurnSelector.CreateRealPromptIndex` is still the production path) and checks local command records with a span. Plan M-2, the five-minute sampled-thread-time trace, is an expected saving and not a code-stage measurement. It was not repeated.

CARD-1914 trims the named transcript-kind checks with `text.AsSpan().TrimStart()` so the prompt is not copied. Those calls are still in `SessionRunnerContracts.cs`. The plan's gate is the zero-byte allocation witnesses. The 60-second AllocationTick trace was not repeated. `IsInterruptPrompt` stays on `string.TrimStart` and was outside the slice.

CARD-1972 counts `GET /api/agent-tasks/{id}` by a bounded caller label and serves `GET /api/diagnostics/agent-task-polls`. `Record` does not query Postgres, and the list route is not counted. Caller intervals were not changed, and `scripts/delegate.ps1 -Status`, the status snapshot, the checkpoint task script, and the client task drawer still do not send `X-Antiphon-Caller`.

## Left open

CARD-1912 and CARD-1913 stay open. The identity SQL is one `unnest` shape, and the two cited CARD-1913 sites capture a local clock (`expiredAt` before the optional-work expiry update, `now` before delivery-failure recovery). Those behaviors are the CARD-1912 commits in the table. The compile-once unit witnesses are on master.

The card bodies also require a 60-second JIT trace (`Microsoft-Windows-DotNETRuntime:0x18:5`) with no `dynamicClass` loads under `HostLoadIngestService.IngestAsync`, `AgentTaskDispatcher.DispatchCoreAsync`, or `RecoverDeliveryFailureNotificationsAsync` after warm-up. That trace was not recorded. `docs/investigations/2026-11-16-cards-1912-1913-reconciliation.md` says to leave both cards open for that trace and to close them only after it is recorded. The other audited clock hoists are CARD-1946, still Backlog, and are not an open row on these two cards.

## Not done, noted

No product code changed. The untagged statement mass, the `AgentSessions` boot-column select, and `session-state.pins` were left as the audit stated them.
