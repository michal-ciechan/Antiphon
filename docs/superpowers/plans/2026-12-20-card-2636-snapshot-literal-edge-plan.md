# CARD-2636 plan: snapshot literal edge in the derived impact index (close, no code)

Outcome: no code change. The regeneration the card predicted has already landed on master and committed the edge. The builder rule that made it is intended and already has precedent. Recommendation: close the card.

## Recheck on current master (0b0d7aeab0)

| Card assumes | Code and history show |
|---|---|
| The next landing-wave regeneration will add `server/Migrations/AppDbContextModelSnapshot.cs` -> `ImpactedClassesSelectorTests`. | It is already added. `ae8017e08d` (CARD-2526 merge regeneration, 2026-12-20 00:44 UTC) added the line. Its parent lists only `ReviewFileClassifierTests` for that path. `tests/derived-impact-index.json:52693-52698` now lists `ImpactedClassesSelectorTests` and `ReviewFileClassifierTests`. The later regeneration `fa4840c0b7` (CARD-2309) keeps it. |
| It is unclear whether an `[Arguments]` path literal should create an edge. | The rule is deliberate and not specific to attributes. `VisitString` (`tests/Antiphon.Tests/Scripts/DerivedImpactIndexBuilder.cs:647-655`) records every string of length 8 or more inside a `*Tests` class. `CollectStringTargets` (`:367-375`) adds the string as a target when it exactly equals a tracked path. `AddStringHits` (`:349-364`) writes it as a `RankPath` edge (`legacy-literal-reader`). |
| The edge looks like an unexplained extra. | The same kind of edge was already in the index. `ReviewFileClassifierTests.cs:31` has `[Arguments("server/Migrations/AppDbContextModelSnapshot.cs", ReviewFileClass.Generated)]`, and that edge has been committed since `cdfde4ae8a` (2026-12-03). 54 distinct tracked paths appear as the first `[Arguments]` literal under `tests/`, so attribute literals are a normal source of edges. |
| Selection does not change. | Confirmed by the card's source Review. The migrations row's derive patterns already select `ImpactedClassesSelectorTests` for migration paths, so the edge adds no class to any selection. |

The witness that produces the edge is `ImpactedClassesSelectorTests.C2016_migration_paths_select_contract_snapshot_tests` (`tests/Antiphon.Tests/Scripts/ImpactedClassesSelectorTests.cs:893-895`, added by `d3550845f6`, CARD-2016 S1).

## Decisions

- **D-1 (recommended: accept the edge and close).** A test that names a tracked path is treated as a reader of that path. That is the builder's literal rule working as designed. The edge is already committed, costs nothing in selection, and matches the `ReviewFileClassifierTests` precedent.
  - Rejected: excluding `[Arguments]` literals in `VisitString`. That would remove the edges for the 54 paths above, including the older `ReviewFileClassifierTests` edge. It would also need a full index regeneration and a selector-behaviour review, all to remove one harmless line. CARD-2590 (keep it simple) argues against it.
  - Rejected: excluding only paths that the derive table already covers. That makes the builder depend on the selector's table, a new cross-file coupling with no benefit.

## Risks

None. The edge is not a data integrity, availability, custody, authorization or secrets risk: it only adds over-selection that already exists.

## Existing tests affected

None. No source, test, migration, route, DTO, operation label or remote script changes.

## Verification design

None needed: there is no code change. The evidence is the two commits above (`git show ae8017e08d -- tests/derived-impact-index.json` shows the added line) and the grep at `tests/derived-impact-index.json:52693`.

## Performance budget

No tests are added or run, so the budget is zero. No phase, shared setup or timeout changes.

## Stage split

None. Close CARD-2636 citing `ae8017e08d` and D-1.
