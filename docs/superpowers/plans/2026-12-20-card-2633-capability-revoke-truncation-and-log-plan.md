# CARD-2633 plan: capability cascade revoke, truncation check and warning log

Card: CARD-2633 (Antiphon board). Source: Review 106111fc of CARD-2315 (Clean, SHA caf45362). Plan
task 5d17afa0. Both gaps are non-blocking follow-ups to CARD-2315
([plan](2026-12-19-card-2315-plan.md)). KEEP IT SIMPLE (CARD-2590): one slice, two small fixes,
three checkpoint rows.

## Recheck on current master (`cea43182e0`, 2026-12-20)

The defect is still present. No later land touches either site. CARD-2537, 2619, 2631, 2635, 2630,
2626 and 2627 did not change these files. `git log origin/master` for the migration,
`ProjectCascadeStore.cs` and the migration test shows only the CARD-2315 commits (`41f3e06f3c` red,
`5f2aa6743b` green) since `b16269b8be` (CARD-1729). The task branch base `5366d37544` has the same
bytes for all three files.

- Gap 1: `server/Migrations/20261219170741_RestrictCapabilityScopeDelete.cs:28` still reads
  `AND length(e."Detail") < 4000`.
- Gap 2: `ProjectCascade.cs:76` and `:87` discard the revoked count that
  `ProjectCascadeStore.cs:172-199` returns. The store, `ProjectCascade`, `BoardRuntimeStore` and
  `ProjectRuntimeStore` have no logger, so no log line is written.

## Root cause

1. **Truncation check counts code points while the writer caps UTF-16 units.**
   `DelegationCapabilityEventDetail.cs:19-21` cuts the detail at `DelegationCapabilityEvent.DetailMaxLength`
   (4000) **UTF-16 code units** (`string.Length`). The column is `character varying(4000)`, and Postgres
   `length()` counts **code points** (`AppDbContextModelSnapshot.cs:7012-7015`). Each character outside
   the BMP, such as an emoji, takes 2 UTF-16 units but counts as 1 code point. So a detail that C# cut at 4000 units
   measures below 4000 in SQL. The migration's "intact Issued" branch (`:25-29`) then accepts it.
   Suppose the cut lands exactly after `; projectId=`, on a grant whose `ProjectId` was later cleared
   by SET NULL. The tail regex then reads "issued without a project". The widened-grant branch
   (`:30-34`) sees `m[2] = ''` and does not fire, so the grant stays live. A cut anywhere else is
   already safe. A cut inside `boardId=` fails the tail regex, so the history counts as unknown and the
   grant is revoked. A cut inside the project GUID leaves `m[2]` non-empty, so the widened branch
   revokes the grant.
2. **The cascade revoke count is never logged.** `ProjectCascadeStore.RevokeBoardCapabilitiesAsync` /
   `RevokeProjectCapabilitiesAsync` return `revoked.Count`, but the static `ProjectCascade` methods
   return `Task` and drop it. CARD-2315 plan D-1 says "the revoke log line is a warning", and no code
   writes it.

## Ground truth (card assumption vs code)

| Card says | Code on `cea43182e0` | Consequence |
|---|---|---|
| Migration uses `length("Detail") < 4000` | Yes, `20261219170741_RestrictCapabilityScopeDelete.cs:28`, in the intact-Issued `NOT EXISTS` branch only | Change that one predicate |
| C# truncation is 4000 UTF-16 units | Yes, `DelegationCapabilityEventDetail.cs:19-21` (`detail[..room]`); the column is `varchar(4000)`, which counts code points | The C# writer stays unchanged (D-1) |
| Cut exactly after `projectId=` leaves a cleared project grant live | Yes. Other cut points are already fail-closed (see Root cause 1) | One crafted-row witness is enough |
| No test covers it | Yes. Seed row (vi) of `RestrictCapabilityScopeDeleteMigrationTests` pads with ASCII `x`, so units equal code points | Add row (viii) with supplementary-plane padding |
| Cascade revoke in `ProjectCascadeStore.cs:170-212` writes audit, no warning | Yes. The count is returned and dropped at `ProjectCascade.cs:76,87` | Carry the count up and log it after commit (D-3) |
| Production had 0 widened grants | Not re-measured (the review measured it). The migration is on master only: `rc/2026-12-17` (`8f8c2f3ad3`), the newest rc, does not contain `5f2aa6743b`, so no deployed database has run it | Editing the migration in place is safe (D-2) |

## Decisions

- **D-1 (recommended): use `octet_length(e."Detail") < 4000` in the intact branch.** In UTF-8 the byte count
  is always at least the UTF-16 unit count: 1-3 bytes per BMP unit and 4 bytes per surrogate pair. So
  any detail that C# capped measures `>= 4000` and counts as possibly truncated. The check can only
  over-flag. A non-ASCII detail under 4000 units but at or over 4000 bytes counts as unknown, and only
  a live grant with a null scope is ever a candidate. The result is a fail-closed revoke the operator
  can reissue.
  - *Rejected: an exact UTF-16 count in SQL* (`length(d) + count of [\U00010000-\U0010FFFF]`). It is
    more SQL for an exactness that buys nothing, because the over-flag fails closed.
  - *Rejected: make the C# writer cap by code points or bytes.* It changes every future event and
    adds surrogate-split handling. It does nothing for rows already written, and those rows are what
    the migration reads.
  - Assumes the database encoding is UTF8, which is the repo's Postgres default. Code's witness asserts
    the precondition by checking that SQL `length` is below 4000 while C# `Length` is 4000. That
    proves the row reproduces the defect without the fix.
- **D-2 (recommended): edit the migration's `Up` SQL in place.** No new migration.
  `20261219170741` is on master only. No rc contains it, so no deployed database has applied it. The
  edit changes no model or snapshot. Before committing, Code runs
  `git branch -r --contains 5f2aa6743b | grep rc/`. If an rc has picked it up by then, keep the
  in-place edit anyway. A database that already ran the old text had 0 widened grants, and the
  Restrict FKs stop any new widening, so a second repair migration would find nothing.
  - *Rejected: a follow-up repair migration* (new Designer, snapshot churn, a second migration test
    class, all to re-run a repair over a set that is already empty).
- **D-3 (recommended): log after commit, in the two runtime stores.** `ProjectCascade.DeleteBoardsAsync`
  and `DeleteProjectEvidenceAsync` return `Task<int>`, the store's revoked count (0 for an empty
  board list). `BoardRuntimeStore` and `ProjectRuntimeStore` keep the counts in locals set inside the
  `SessionStateDeletion.RunAsync` lambda. That lambda commits inside `RunAsync`
  (`SessionStateDeletion.cs:30-31`) and is not retried, so the stores log after it returns. A delete
  that rolls back logs nothing.
  - Each store takes a new last optional constructor parameter, `ILogger<BoardRuntimeStore>? logger = null`
    and `ILogger<ProjectRuntimeStore>? logger = null`. It must be the generic `ILogger<T>`: DI resolves
    a registered `ILogger<T>` for an optional parameter (`AntiphonComposition.cs:1002,1019`). A
    non-generic `ILogger?` would silently stay null in production (guard G-3).
  - *Rejected: a logger on `ProjectCascadeStore`.* The log would fire inside the transaction, so a
    delete that later fails, such as the Restrict refusal on a raced grant, would log a revoke that
    never happened.
  - *Rejected: log in `BoardService`/`ProjectService`.* It needs the return types of
    `IBoardRuntimeStore.DeleteCascadeAsync` (`bool`) and `IProjectRuntimeStore.DeleteCascadeAsync`
    changed, which is more surface for the same line.
- **D-4 (recommended): one `LogWarning` per non-zero revoked count.** Use one structured template
  everywhere: `"Deleting {DeletedKind} {DeletedId} revoked {RevokedCount} live delegation capabilities (reason {Reason})"`.
  `DeletedKind` is `board` or `project`. `DeletedId` is the deleted entity's id. `Reason` is
  `board-deleted` or `project-deleted`, the same strings as the audit events.
  - Board delete: one line for the board, `board`/`board.Id`/`board-deleted`. When the delete empties
    the project, a second line for the project, `project`/`board.ProjectId`/`project-deleted`.
  - Project delete: `project`/`id`/`board-deleted` for the boards' grants, then
    `project`/`id`/`project-deleted`.
  - A zero count writes nothing.
  - *Rejected: Information level.* CARD-2315 D-1 says warning.
  - *Rejected: one line per grant id.* The audit events already carry per-grant detail.

## Smallest fix (one slice, S1)

- `server/Migrations/20261219170741_RestrictCapabilityScopeDelete.cs`: `length(` -> `octet_length(` on line 28.
  Update the comment at lines 13-17: "a detail at the 4000-byte cap counts as possibly truncated: the C#
  writer caps UTF-16 units, and bytes are never fewer".
- `server/Application/Services/ProjectCascade.cs`: `DeleteBoardsAsync` returns `Task<int>`, returning
  0 on the early exit and otherwise the `RevokeBoardCapabilitiesAsync` result.
  `DeleteProjectEvidenceAsync` returns `Task<int>`, the `RevokeProjectCapabilitiesAsync` result.
- `server/Composition/BoardRuntimeStore.cs`, `server/Composition/ProjectRuntimeStore.cs`: add the
  optional `ILogger<T>` parameter, capture the counts, and log after `RunAsync` returns (D-3/D-4). A
  private static helper in each file, or one shared `internal static` helper in `server/Composition/`,
  holds the template. Code picks whichever reads shorter.
- No change to `IProjectCascadeStore`, `ProjectCascadeStore`, the DTOs, the routes or the model.

## Slices

One slice, two commits (git-common: the failing test is committed before its fix).

- **S1-red:** add tests T-1, T-2 and G-1 below. The only production edit is the compiling stub: the
  optional `ILogger<T>? logger = null` constructor parameter on both runtime stores, unused. Run CP-1
  to CP-3 red as specified.
- **S1-green:** the migration predicate and comment, the `ProjectCascade` return values, and the
  runtime-store logs. Run CP-1 to CP-3 green.

## Verification design

### Proves it works now (witnesses, red before green)

- **T-1 (migration, `RestrictCapabilityScopeDeleteMigrationTests`).** Add seed row (viii)
  `c2315-viii-truncated-astral`: live, `BoardId = board.Id`, `ProjectId = null`. Its Issued detail is
  `name=..; roots=/r` padded with U+1F600 (2 UTF-16 units each, whole pairs only, never a lone
  surrogate) and then ASCII `x` so that the C# `Length == 4000` exactly. It ends `; boardId={b0}; projectId=`.
  - Implement it as a `padChar` string parameter on the existing `Grant` helper, defaulting to `"x"`.
  - Seed preconditions, asserted in `SeedAsync`: C# `Detail.Length == 4000`, the detail ends with the
    tail, and SQL `SELECT length("Detail")` for that event is `< 4000` (non-vacuity: the old predicate
    would accept it).
  - `C2315_Up_...`: add `seed.TruncatedAstral` to the revoked set. It gets exactly one `Revoked`
    event with the standard detail.
  - `C2315_Down_...`: the revoked count goes from `5` to `6` ("five repaired plus the already revoked
    grant").
  - Red at S1-red: the Up test fails because (viii) stays live. The Down test fails on `6` vs `5`.
  - Rows (i) and (iv) staying live already guard against an always-true predicate.
- **T-2 (cascade log, `DelegationCapabilityTests.C2315.cs`).** New test
  `C2315_Cascade_revokes_log_one_warning_per_reason_after_commit`.
  - Seed project P with boards B, S and E. Issue two grants scoped to board B, one grant scoped to
    board S, and one grant scoped to project P with no board.
  - Delete E through `BoardService` with `new BoardRuntimeStore(db, logger: rec)`. Expect zero Warning
    entries.
  - Delete B. Expect exactly one Warning, with state `RevokedCount = 2`, `DeletedKind = "board"`,
    `DeletedId = B`, `Reason = "board-deleted"`.
  - Delete P through `ProjectService` with `new ProjectRuntimeStore(db, logger: rec2)`. Expect exactly
    two Warnings: (`project`, P, 1, `board-deleted`) and (`project`, P, 1, `project-deleted`).
  - Assert on the `RecordingLogger<T>` state values (`tests/Antiphon.Tests.Support.Core/TestHelpers/RecordingLogger.cs`),
    not on message text.
  - The existing `C2315Boards`/`C2315Projects` helpers gain an optional logger argument.
  - Red at S1-red: zero Warnings where one or two are expected.

### Guards the regression

- **G-1 (post-commit placement).** In the existing
  `C2315_A_grant_issued_during_the_board_delete_is_never_detached_and_fails_the_delete`, pass a
  recording logger and assert that it holds no Warning after the refused delete. It is green before
  and after the fix and is proved by PC-3.
- **G-2.** Existing rows (i)-(vii) of the migration test stay as they are. Rows (i) and (iv) stay
  live, (vi) is still revoked, and `octet_length` of an ASCII 4000-character detail is 4000.
- **G-3 (inspection, Review).** The new constructor parameters are `ILogger<BoardRuntimeStore>?` and
  `ILogger<ProjectRuntimeStore>?`, so DI resolves them. A non-generic `ILogger?` would be null in
  production. No cheap test reaches the DI-built store, so Review checks this by reading the diff.

### Positive controls (for Mutation)

| PC | Mutation | Expected red |
|---|---|---|
| PC-1 | `octet_length(` -> `length(` in the migration | CP-2 Up (viii live) and Down (5 vs 6) |
| PC-2 | Delete the board-store warning call | CP-1 T-2 (zero vs one) |
| PC-3 | Log inside the `RunAsync` lambda, right after `DeleteBoardsAsync` | CP-1 G-1 (a warning on a rolled-back delete) |
| PC-4 | Drop the `> 0` check | CP-1 T-2 (a warning on the empty board E) |
| PC-5 | Return 0 from `ProjectCascade.DeleteProjectEvidenceAsync` | CP-1 T-2 (one project Warning vs two) |

### Existing tests affected

- Migration: `RestrictCapabilityScopeDeleteMigrationTests`, which gains a seed row and a changed Down
  count. No new migration and no snapshot change.
- `ProjectCascadeUnitTests` (5): it awaits `DeleteBoardsAsync`/`DeleteProjectEvidenceAsync`, and a
  `Task<int>` still awaits, so no edit is needed. It runs as CP-3 because `ProjectCascade` changes.
- Public DTOs/routes, operation labels, remote script functions, statement budgets: none. The log
  adds no SQL statements.
- About 40 runtime-store construction sites in `tests/` (for example `ProjectDeletionTests.cs:622`,
  `SessionStateWarmupTests.cs:339-343`) pass positional or named arguments before the new last
  optional parameter, so they are unchanged.
- impacted-classes (CARD-1782): the `server/Migrations/**` edit selects the `persistence-model-checks`
  row and the downgrade selector, whose `.Down(`/`MigrateAsync(<target>)` caller is
  `RestrictCapabilityScopeDeleteMigrationTests`. Merge resolves them with
  `scripts/antiphon impacted-classes --merge-subset --range <base>..<tip>`. No model change, so
  `PendingModelChanges` stays green.

### Checkpoints

Lane: server2 (Linux), platform Any, no runner pin (runner default `server2`, operator 2026-09-26). Two
builds. CP-3 reuses CP-1's build. Roster checked on `5366d37544`: `DelegationCapabilityTests` has 27
methods (19 + 8 in `.C2315.cs`), `RestrictCapabilityScopeDeleteMigrationTests` has 2, and
`ProjectCascadeUnitTests` has 5. None has `[Arguments]` rows. Each class name is unique under `tests/`,
the filters are exact single-class filters with no trailing `*`, so no suffix collision is possible.

S1-red expectations: CP-1 28 executed, 1 failed (T-2), 27 passed, G-1 passing. CP-2 2 executed,
2 failed. CP-3 5 passed. S1-green expectations: all rows green.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2633-tests/` | cap-scope | `/*/*/DelegationCapabilityTests/*` | T-2, G-1, changed class | 28 executed, 0 failed/skipped | 28 | 2 |
| CP-2 | S1 | `tests/Antiphon.Migrations.Tests -> bin-c2633-migrations/` | migration | `/*/*/RestrictCapabilityScopeDeleteMigrationTests/*` | T-1, G-2 | 2 executed, 0 failed/skipped | 2 | 3 |
| CP-3 | S1 | CP-1 | cascade-unit | `/*/*/ProjectCascadeUnitTests/*` | `ProjectCascade` return-type change | 5 executed, 0 failed/skipped | 5 | 1 |

Total `EstimatedMinutes` = 6, so the derived run total is `max(30, 2*6+10) = 30` min, with no override.

### Out of scope (notes)

- `DelegationCapabilityEventDetail.For` can cut between the halves of a surrogate pair, leaving a lone
  high surrogate. Whether Npgsql's strict UTF-8 encoder then throws on the event INSERT, failing the
  Issue or revoke closed, is **unverified**. File a follow-up only if someone measures it. Note only.

## Performance budget

- **Selection:** three single-class rows (above), with no category batches. Downstream coverage: the
  `persistence-model-checks` impacted row at Merge.
- **Measurement source:** CARD-2315 Cost, measured on server2 (Linux) on 2026-12-19 at SHA
  `cf0e7e0db2`, load average 22-29.
  - `DelegationCapabilityTests`, 27 tests: 25 / 32 / 39 s wall, 1.4-4.8 s per test, p95 about 40 s.
    Adding 1 test of the same shape (four deletes, about 3-6 s) gives p95 about 45 s, so the row budget is
    2 min (about 2x).
  - Migration class, 6 tests: 65 / 81 s wall, dominated by the once-per-process template build (about
    60-70 s). A clone takes seconds. Two tests give p95 about 80 s, so 3 min.
  - `ProjectCascadeUnitTests`: in-memory fakes, well under 10 s, budgeted at 1 min.
  - TestDesign/Code replace these with this run's numbers if they differ by more than 2x.
- **Phases:**
  - Builds (reported separately from rows): cold `Antiphon.Tests` about 11.5 min, incremental
    test-only about 3 min, cold `Antiphon.Migrations.Tests` about 2 min.
  - Migrations: the predecessor template is built once per process and shared; each test clones it.
  - Data preparation: per-test `Harness.CreateAsync` isolated schema (existing).
  - Test body: seconds. Teardown: schema/clone dispose (existing).
  - No container start: shared dev Postgres.
- **Shared setup and isolation:** unchanged. The migration template is once per process, and per-test
  isolation is a clone or an isolated schema. No fresh-start witness is needed.
- **Child processes:** zero per test on Linux and on Windows, in setup, product code and teardown.
- **Product deadlines and clocks:** no product deadline is exercised. Cascade time comes from
  `FakeTimeProvider(C2315Now)` (existing). The migration uses `now()`, and the assertions compare
  against a `before` timestamp, not a wall-clock bound.
- **Artifacts:** checkpoint run folders under the run's isolated output, `bin-c2633-*`, gitignored.
- **Timeouts:** no new test timeouts. Row budgets are 2 / 3 / 1 min, each about 2x p95 (above). Run total
  30 min (derived). No duration over 30 minutes, so no Debug task.
- **Code floor:** about 6 min of rows plus 2 builds (about 14 min cold, less warm), per red/green
  pass, excluding slot wait.

## Sessions that wait for input

None. The plan adds and changes no session that waits for input.

## Risks

- **Data integrity, custody: none introduced.** The migration change can only revoke more,
  fail-closed. Only live grants with a null scope and a non-ASCII Issued detail of at least 4000 bytes
  are newly affected. The log is read-only.
- **Availability: minor.** An over-flagged grant issued unscoped with long non-ASCII roots is
  revoked by the migration, and its holder gets 403 until the operator reissues it. Expected count: 0.
- **Ordering:** if the next rc cut picks up `5f2aa6743b` before this lands, D-2 still holds (see D-2).
- **Window guard:** `MigrationWindowGuardTests` keeps `20261219170741` in the recent window (the last 5,
  or within 7 days of the newest, `20261220021509`) until migrations dated after about 2026-12-26 push
  it out. If this lands after the window moves, the guard requires deleting the migration test class.
  CP-2 would then be retired under `tests/checkpoint-retired-selections.json`, and the migration edit
  becomes moot for fresh databases. Land promptly.
- **Authorization:** none. Secrets: none, and the log carries only ids, a count and a reason.
- **Read-side confidentiality:** none (note only).
- **Source-area overlap:** the orchestrator checks in-flight Code on `server/Composition/*RuntimeStore.cs`
  and `DelegationCapabilityTests.C2315.cs` before dispatch.

## Next stage

`next: code`. The Verification design and the closed Checkpoints table are in this plan, so Build can
execute it directly.
