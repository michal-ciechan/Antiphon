# CARD-2533: LookupsTab.tsx fails the client lint gate

Base `9ef4e2f912bdf36499b91f444d83daf2ea4b6bec` (origin/master at dispatch).

## Defect

`client/src/features/review/run/LookupsTab.tsx` exports three plain functions beside the `LookupsTab` component:
`lookupTarget` (line 11), `prefetchOutcome` (line 69) and `lookupSummary` (line 106). ESLint's
`react-refresh/only-export-components` rule reports each one as an error. `scripts/antiphon test-client` runs the
full-client lint gate before Vitest, so every run stops at `CLIENT LINT EXIT CODE: 1` and never starts Vitest.

## Change

- New `client/src/features/review/run/lookupsFormat.ts` holds the three helpers unchanged, as the sibling
  `summaryLayout.ts` and `gateRules.ts` modules do for their tabs.
- `LookupsTab.tsx` imports them and exports only the component.
- `LookupsTab.test.tsx` imports the helpers from `./lookupsFormat`. The assertions do not change.

No server, migration, restart or runner change.

## Verification design

- V-1: the full-client lint gate is clean: `CLIENT LINT EXIT CODE: 0` with 0 errors and 0 warnings.
- V-2: Vitest starts and `LookupsTab.test.tsx` passes with 0 failures (the helper and the tab behaviour cases).
- R-1: `CLIENT TYPECHECK EXIT CODE: 0` (the moved helpers keep their types and the test still type-checks).

Red witness: at the plan commit, before the fix, the same row reports the three
`react-refresh/only-export-components` errors at `LookupsTab.tsx` 11, 69 and 106, and `vitest was not started`.

PCs: none. The guard is the existing lint rule; moving an export back into `LookupsTab.tsx` turns V-1 red.

### Checkpoints

Run `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-15-card-2533-lookups-tab-lint-plan.md --after S1-red --expected-source-sha <committed-HEAD>` at the plan commit, then `--after S1` at the fix commit. Server2 (Linux), default runner. Client-only command rows; no .NET build.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | n/a | c2533-client-red | `pwsh -NoProfile -File scripts/test-client.ps1 LookupsTab` | red witness | typecheck 0; lint 1 with 3 errors at LookupsTab.tsx 11/69/106; vitest not started; row exit 1 | n/a | 4 |
| CP-2 | S1 | n/a | c2533-client-green | `pwsh -NoProfile -File scripts/test-client.ps1 LookupsTab` | V-1, V-2, R-1 | typecheck 0; lint 0; `CLIENT TESTS EXIT CODE: 0`, 1 file, 0 failed | n/a | 4 |
