# CARD-2561 per-PR deck readiness

The current iteration's categorise and select decisions must be ready before a lazy open, cache hit, generation or rebuild. A 409 names the head, iteration, stage and missing inputs and tells the caller to refresh and retry. The Deck tab and standalone current link can retry a refused open. Historical reads and deliberate workflow skips stay available.

## Performance budget

Provisional for CARD-2561, collect both checkpoint samples. The server row allows for a cold Antiphon.Tests build (8 min) and the shared ReviewEndToEndApiTests host and Postgres fixture with resets (2 min). The client row allows 4 min for install, typecheck and scoped lint and 1 min for both Vitest files. No new child processes per test, timeouts or sleeps. Use the run reports and TRX or client log for timings. Budget excludes slot admission.

## Verification design

- V-1 exercises the HTTP refusal, no model calls or writes, same-head retry with categorisation and a seeded question, cache reuse and refusal on the next iteration.
- V-2 checks each missing decision, empty output and a newer in-progress execution across release, generate and rebuild.
- V-3 covers explicit retry on the tab and standalone link, preserving kind and leaving disabled errors alone.
- R-1 covers a deliberate simple-change bypass and the six existing single-PR deck cases, including auto, never, updated heads and prompt cache.
- PC-1 (pending Mutation) bypass readiness before cache lookup or accept prior iteration decisions.
- PC-2 (pending Mutation) drop either decision requirement, ignore status or accept empty output.
- PC-3 (pending Mutation) skip the explicit generate or rebuild check.
- PC-4 (pending Mutation) remove tab or standalone retry or offer it on disabled conflicts.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2561-red/` | deck-red | `/*/*/ReviewEndToEndApiTests/(C2561_*)\|(C217_Deck_*)\|(C218_*)\|(C218i_Deck_*)\|(C219_Reviewer_*)` | V-1, V-2, R-1 | 5 intake failures, 7 passing | 12 | 10 |
| CP-2 | S1 | n/a | retry-red | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx` | V-3 | 2 missing retry controls | n/a | 5 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2561-green/` | deck-green | `/*/*/ReviewEndToEndApiTests/(C2561_*)\|(C217_Deck_*)\|(C218_*)\|(C218i_Deck_*)\|(C219_Reviewer_*)` | V-1, V-2, R-1 | 12 passed | 12 | 10 |
| CP-4 | S2 | n/a | retry-green | `sh scripts/antiphon test-client --lint-path client/src/features/review/deck DeckTab.test.tsx DeckStandalonePage.test.tsx` | V-3 | 12 passed | n/a | 5 |
