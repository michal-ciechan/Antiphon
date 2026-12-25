# CARD-2556 · Review stats digest corrections

Base `a1fc1058354978a035d1e1e2be54bc0c89ef05a1`. The card and gap check d6a543b5 narrow #298 to these five changes.

- Resolve the same schedule and team settings for linked pages, preview and send. Compare spend explicitly at zero.
- Give each distinct code owner and resolved layer team one copy of the run in its stats. Use a gate's explicit team first.
  Discover teams whose only activity is an older gate. Keep #276's first-owner grouping and the viewer's read scope.
- Count only external findings with an identifiable person. Linked comments remain attached to the original finding.
- Record the host outcome in approval output. A posted or already confirmed bot approval on the head counts once per run.
  A human decision takes precedence. Unsupported hosts and unsuccessful steps provide no approval.
- Show remaining period changes, comparing ranks by identity and omitting comparisons with unavailable observations.

## Verification

- V-1 · ReviewStatsTests.C2556_zero_cap*, ReviewEndToEndApiTests.C2556_linked* and C298_* cover spend, layered limits,
  both kinds of linked pages, a custom interval, the waiting threshold and the scheduled delivery.
- V-2 · ReviewEndToEndApiTests.C2556_daily* exercises owner, second owner, overlap, layer only, stored policy,
  dry-run exclusion and gate-only discovery over HTTP and a scheduled pass with recorded chat messages.
- V-3 · ReviewStatsTests.C2556_only_imported* separates people, bots, service accounts, missing identity and linked findings.
- V-4 · ReviewEndToEndApiTests.C2556_bot* checks historical and structured outcomes in PostgreSQL and the API split.
  C298_* checks the live workflow's stored output using the scripted host.
- V-5 · ReviewStatsTests.C2556_rank* and The_digest* pin exact team and personal text and ranked changes.
- V-6 · ReviewStatsPage.test.tsx checks the linked period, limits, personal and team changes, missing measurements and reordered ranks.
- R-1 · Other ReviewStatsTests methods cover first-review and gate rules, costs, exclusions and settings.
- R-2 · C298_* preserves #276 parity, preview, opt-in, delivery, event and empty suppression. No migration, OS branch or manual acceptance.
- SourceLanding Mutation owns any controls. No new PC IDs commissioned. CARD-2539's plan is separate.

## Performance budget

One isolated Antiphon.Tests build per group with the existing shared API factory, per-test reset and scripted host.
One client command per group. Estimates are provisional from CARD-2539, to be checked against both runs on this card.
Keep checkpoint timings, TRX and command logs. No timeout changes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2556-red/` | c2556-red | `/*/*/ReviewStatsTests/*` | V-1, V-3, V-5, R-1 | 9 executed, 4 failed | 9 | 10 |
| CP-2 | S1 | CP-1 | c2556-red | `/*/*/ReviewEndToEndApiTests/(C2556_*)\|(C298_*)` | V-1, V-2, V-4, R-2 | 4 executed, 4 failed | 4 | 4 |
| CP-3 | S1 | n/a | c2556-red | `pwsh -NoProfile -File scripts/test-client.ps1 ReviewStatsPage.test.tsx` | V-6 | 5 executed, 4 failed | n/a | 5 |
| CP-4 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2556-green/` | c2556-green | `/*/*/ReviewStatsTests/*` | V-1, V-3, V-5, R-1 | 9 executed, 0 failed | 9 | 10 |
| CP-5 | S2 | CP-4 | c2556-green | `/*/*/ReviewEndToEndApiTests/(C2556_*)\|(C298_*)` | V-1, V-2, V-4, R-2 | 4 executed, 0 failed | 4 | 4 |
| CP-6 | S2 | n/a | c2556-green | `pwsh -NoProfile -File scripts/test-client.ps1 ReviewStatsPage.test.tsx` | V-6 | 5 executed, 0 failed | n/a | 5 |
