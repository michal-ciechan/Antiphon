# CARD-2855 publication debt mutation candidate

Code landing owner `cf1257d6-14ad-4c3e-941d-0bec70418f2b`.
This candidate awaits binding to landed bytes. Each variant A has its method-scoped
baseline, red, restore and green pending. Run the exact filter
`/*/*/SettlementSyncRecoveryTests/C2855_MasterPublicationEndsOnlyTheDebtWithoutLocalResidue`
in `tests/Antiphon.Tests` for PC-1 through PC-10. The full method runs its fourteen argument rows. The named
argument below must reach its product-state assertion. Preserve the original bytes
and follow the [mechanical contract](../../mechanical-pc-contract.md).

| Control | Argument | Production defect and expected failure |
|---|---|---|
| PC-1 A | ancestor | Suppress the ancestry result for unsettled exact SHAs in the publication reader. The debt stays Held instead of becoming Superseded. |
| PC-2 A | rewritten-with-receipt | Ignore the matching landing receipt. The debt stays Held instead of becoming Superseded. |
| PC-3 A | dirty-with-receipt | Admit a dirty checkout at the clean check. The debt becomes Superseded instead of staying Held. |
| PC-4 A | desktop-only-commit | Omit the checkout HEAD from the containment set, including the identical task tip. The debt becomes Superseded instead of staying Held. |
| PC-5 A | unpublished, rewritten | Admit a readable source without master containment or a receipt. The debt becomes Superseded instead of staying Held. |
| PC-6 A | rewritten-to-release | Remove the destination ref predicate in the recovery store. The debt becomes Superseded instead of staying Held. |
| PC-7 A | missing-commit | Treat an unreadable source as already published. The debt becomes Superseded instead of staying Held. |
| PC-8 A | missing-repository | Treat a repository read failure as successful publication for that group. The debt becomes Superseded instead of staying Held. |
| PC-9 A | detached, other-branch | Omit the task tip from the containment set when HEAD differs. Both debts become Superseded instead of staying Held. |
| PC-10 A | task-stash | Ignore the matching stash name. The debt becomes Superseded instead of staying Held. |

Use `/*/*/SettlementSyncRecoveryTests/C2855_SlowCheckoutCannotBlockItsNeighbour` for PC-11 A. Pass the outer token alone to checkout inspection. The deadline argument observes no cancellation. The Git timeout argument stays green.

Use `/*/*/SettlementSyncRecoveryTests/C2855_PacesTheWholeBatchButLimitsPublicationWork` for PC-12 A. Remove the publication selection limit. Four debts clear instead of three.
