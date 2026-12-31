# CARD-2896: delete old tasks safely (mark first, delete later)

Plan only. No product code until the orchestrator answers. Base: `a945f5ed7a`.
Deletion stays off (`Retention:TaskRetentionDays=0`) through every slice. Only the user turns it on.
It builds on `feat/card-task-9a9f1a69` (tip `c287df312b`), which is not landed. That branch has the reference
projection, the 50-task cap per transaction, two partial indexes and tests for the five cases from review
93a332e2. Those tests and that projection are reused below. Its delete path is replaced.

## What changes from the direction

1. **Mark first, delete later.** Agreed, with one correction: a mark alone does not remove the race. It moves
   the slow, wide reference search out of the delete transaction. The delete transaction is then short and
   rare, and it touches only trees that nothing has used for at least the waiting time. What is left of the
   race is described in its own section below.
2. **No writer has to remove the mark.** Each mark stores a fingerprint of its tree: member count, newest
   `COALESCE(CompletedAt, CreatedAt)`, newest event id, note count and a hash of the sorted incoming
   references. The delete pass recomputes it. Any difference (a reopen, a new event, a new note, a new
   reference) removes the mark and the tree waits for a new one. The 62 fields without a foreign key keep
   their writers unchanged, so no writer needs a new lock or call.
3. **The copy lives in the database, in the same transaction as the delete.** A file written beside the delete
   can be lost or half written while the rows are already gone. A `TaskRetentionArchives` row (compressed
   bytes) commits or rolls back with the delete and goes into the normal PostgreSQL backups. An export to a file
   can follow later if it is wanted.
4. **The deleter always gives way.** The delete transaction sets a short `lock_timeout` (setting, default 1 s)
   and locks the member rows in `Id` order before its fresh check. If a writer holds any of them, the
   deleter stops and retries on the next sweep, so a writer never waits more than that time. This answers the
   lock-order finding of bc8270a0 without changing the writers.
5. **Waiting time 30 days: agreed as the default.** It is a setting (`TaskRetentionGraceDays`). The cutoff
   (`TaskRetentionDays`) and the waiting time are added, so with a 90-day cutoff a tree goes after at least
   120 days.

## Slices

| Slice | Content | Product effect while off |
|---|---|---|
| S1 inventory | One executable list, `TaskReferenceInventory`: one entry per field that names a task (column or JSON path), with a decision: `KeepsTarget` (the target tree stays while the owner exists), `GoesWithTree`, `ToleratesMissing` (history keeps the id), `HoldsWhileOpen` (an open obligation). The reference SQL is generated from this list, so the list and the query cannot drift. It is seeded from the 79 fields in the branch inventory. | none |
| S2 mark pass | `TaskRetentionMarks` (RootTaskId key, MarkedAt, DeleteAfter, Fingerprint, InventoryVersion). New mode setting: `Off` (default), `DryRun` (counts and reasons only, writes nothing), `Mark`, `Delete`. The mark pass reuses the branch's whole-tree eligibility and projection, with a wall-clock budget per sweep (`TaskRetentionSweepSeconds`). Counts and the five most common reasons for keeping go into the existing sweep report. | none (mode Off) |
| S3 archive and delete | For each due mark, in one transaction of at most 50 tasks: lock members (lock timeout), fresh check of the inventory edges and open obligations, compare the fingerprint, then write the archive (`to_jsonb` of every row that the delete removes, cascaded rows included, plus the rows that a SetNull foreign key will change), read it back, check row counts and a SHA-256 per table, then delete and commit. Any mismatch rolls back and removes the mark. | none (mode Off) |
| S4 restore | `antiphon task-retention restore --root <id>`: one transaction, parents first, original ids, SetNull columns put back. It refuses if any id already exists or the archive comes from a newer migration than the database. `--list` shows the archives. Archives have their own retention setting, default 365 days. | none |
| S5 later, optional | `NOT VALID` foreign keys (Restrict) on the typed edge columns (about 15, listed by S1). They check only new rows, so old dangling ids do not block them. Then PostgreSQL itself refuses a delete of a task that something has just started to name. Its own slice, because a writer that today stores a dangling id would start to fail. First count dangling ids on a restored backup copy, never on production. | behaviour change: own decision |
| S6 later | Page with counts, next candidates and the reasons for keeping: Storybook screens first, the user chooses. | none |

S1 to S4 are the first delivery. The stop switch is mode `Off`, read live from the database settings, and it is
checked between transactions.

## What is left of the race after point 1

- **Typed columns and owned rows:** a new reference is caught by the fresh check if it was committed before the
  delete transaction's snapshot. One written during the delete transaction itself (milliseconds, at most 50
  tasks) is not seen. Before S5, that row then names a task that no longer exists. It can only happen to a
  tree that has been finished for longer than the cutoff, carries a mark and has had no change for 30 days.
  S5 closes it for typed columns, because then the database refuses the delete.
- **References inside JSON and text** (`WorktreeBasePreviewJson`, `VerificationAdmissionJson`,
  `CompletionSnapshotJson`, the subject in a stored Review report): S5 cannot cover them. Same window as
  above. The way back is the restore command. Closing it for good would mean moving them into typed columns,
  which is outside this card.
- **Reopen or a new event during the delete:** covered. The deleter holds row locks on every member, so the
  writer waits at most `lock_timeout`, or the deleter gives way. A reopen after the deleter took its locks
  finds the rows gone, which is the same as a reopen of a task deleted a minute earlier.
- **Deadlocks:** the deleter locks in `Id` order and gives up after the lock timeout. A deadlock rolls back
  the deleter only. The mark stays and it is tried again on the next sweep.

## Tests (PostgreSQL, Testcontainers, on this laptop)

- **Inventory guard (Unit):** walks the EF model. Any `Guid`/`Guid?` property named `*TaskId`, or with a
  foreign key to `AgentTask`, that the inventory does not list turns it red. A second check does the same for the
  types serialized into the JSON columns the inventory names. With no decision, the default is `KeepsTarget`.
- **The five review cases**, ported to mark-then-delete: the 181-day Review subject and a reopen at admission,
  chains and cycles across page boundaries, the legacy Review landing subject recorded only in a stage
  outcome, the subject of an unbound Final Review report, and no dangling reference after a sweep.
- **Marks:** dry run writes nothing. A mark is removed by a new reference, a new event, a reopen or a new
  note. A tree is not deleted before `DeleteAfter`. A stale inventory version removes marks.
- **Archive:** round trip (delete, restore, `to_jsonb` equal for every table, cascaded and SetNull rows
  included). A forced read-back mismatch means no delete. Restore refuses existing ids and a newer migration.
  Restore after an added column works.
- **Locks and limits:** a writer holding a member row makes the deleter give up within `lock_timeout` without
  blocking the writer (reusing the branch's blocked-writer probe). The time budget stops a sweep. Mode `Off`
  stops between transactions. The branch's 20,000-task backlog case runs through mark and delete within its
  60 s budget.
- **Off by default:** `TaskRetentionDays=0` or mode `Off` touches nothing. Settings binding and live override.
- **Selector-chosen callers** and the invariants, as usual. The branch's checkpoint list (CP-2 to CP-39) gives
  the starting set, refreshed with `impacted-classes`.

## Estimate (honest)

| | Days |
|---|---|
| S1 inventory, generated query, guard | 0.5 to 1 |
| S2 marks, modes, dry run report | 0.5 |
| S3 archive, locked fresh check, delete | 1 |
| S4 restore and round-trip tests | 0.5 |
| Checks, rebase, landing gate (branch plan measured about 2 h of selected rows) | 0.5 |
| **S1 to S4** | **3 to 3.5** |

I read the approved "2 to 3 days" as the effort budget. It fits S1 to S3 for sure. S4 fits if the inventory
guard finds no fields beyond the 79 already listed. If it finds many, the guard stays red with the new fields
set to `KeepsTarget` (keep), and I report them instead of extending the deadline. S5 and S6 are not in the
estimate.

## Open questions for the orchestrator

1. Archive in the database (proposed) or as files?
2. Should a mark need the waiting time from its first mark, or does a fingerprint change restart it?
   Proposed: restart.
3. Should S5 (`NOT VALID` foreign keys) come into this card after S4 or go to a new card?
