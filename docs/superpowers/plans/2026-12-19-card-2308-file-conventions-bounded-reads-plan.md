# CARD-2308: file conventions read bounded, binary first, and an unreadable base is unverified

Card: CARD-2308 (found by Final Review 6f42b3e8 of CARD-2296 S1). Code task d1a1412b, branch `feat/card-task-d1a1412b`,
base `8fb23c71488179c03422c19458bf40053fba9fb5`. Restart designation: server on activation.

## Problem

`server/Application/Review/ReviewFileConventions.cs` (`CheckAsync`, the per-file loop):

1. Availability. The head and base of every changed file were read whole (`ICodeHost.ReadFileAsync`) before the
   declared-binary check, and `MaxFileChars` was applied only after the text was buffered, cached and split. A small head
   replacing a 100 MB base buffered the whole base. Both hosts read the full body on this path.
2. Integrity. A refused or missing base of a modified, renamed or copied file became "no baseline", the file was treated
   as added, and it was still counted as checked. The summary then said `No file-convention findings in 1 files` even though
   the line-ending flip and final-newline removal checks could not run.

## Fix

- `ICodeHost.ReadBoundedFileAsync(target, sha, path, maxChars, ct)` returns `CodeHostBoundedFile(Text, TooLarge)`.
  The default reads whole and then applies the cap, so fakes and other hosts keep working.
  - `GitHubCodeHost` refuses a declared `Content-Length` over `MaxBytes(maxChars)` before it reads the body. It stops an
    undeclared body one byte past that budget, then decodes and applies the character cap. It shares `ReadRawAsync` with
    `ReadFileBytesAsync`. Review e01fa2a7 D-1: the read is conditional through `CodeHostResponseCache`, under the same key as
    `ReadFileAsync` (host id, raw media type, URL), so re-reviewing an unchanged file costs a 304, as before this card. A 304
    returns `CodeHostBoundedFile.Of(cached, maxChars)`, so the cap still applies to the cached text. Only an in-cap 200 with an
    ETag is kept. `ReadFileBytesAsync` stays uncached.
  - `LocalGitCodeHost` runs `git cat-file -s` before `git show`.
  - `ReviewAuditedCodeHost` and `ReviewDryRunCodeHost` forward the call.
  - `MaxBytes(maxChars)` is `maxChars * MaxUtf8BytesPerChar`, where `MaxUtf8BytesPerChar` is 3. One UTF-16 character is at
    most 3 UTF-8 bytes. The cap itself is the existing `MaxFileChars`. There is no new tuning number.
- The step resolves the declared standard first (`ConventionReader.DeclaredAsync`). A binary file is skipped before its
  head or base is read. Then it reads the head and the base with `ReadBoundedFileAsync(MaxFileChars)`.
- A missing or refused base is unverified. The head-only checks still run, so their findings are kept. The step adds one
  warning per file, naming the file and the reason. The warning goes to `ReviewerOutput.Warnings` and to the walk warnings.
  The summary counts the file as unverified and never says `No file-convention findings` while any file is unverified.
  A binary or over-cap base keeps its existing meaning (no inherited conventions, `A_base_over_the_text_size_limit_*`).

- Sibling and repository samples (inference and stored line endings) are read through the same bounded read with the
  existing `MaxSampleChars`, once each (`ConventionReader.ReadSampleAsync`). The repository sample includes the changed
  file's own base, which V-1 caught being read whole at the first S2 commit `ee49d712` (CP-1 72/73).

## Verification

| ID | Kind | Test | Asserts |
|---|---|---|---|
| V-1 | red-first | `ReviewFileConventionsTests.C2308_a_head_or_base_over_the_cap_is_read_bounded_never_whole` | an over-cap head or base is never read whole, the repository line-ending sample included; the step's reads use `MaxFileChars` |
| V-2 | red-first | `ReviewFileConventionsTests.C2308_a_declared_binary_file_is_skipped_before_any_read_of_it` | no read of a `.gitattributes` binary file; `1 skipped` |
| V-3 | red-first | `ReviewFileConventionsTests.C2308_an_unreadable_base_is_unverified_and_never_a_clean_summary` | a missing or refused base gives `1 of 1 files unverified`, never `No file-convention findings`; one warning naming the file and reason, also on the walk |
| V-4 | red-first | `ReviewFileConventionsTests.C2308_a_refused_base_keeps_head_only_findings_and_reports_unverified` | the head-only line-endings finding stays; `1 unverified`; warning names the file and reason |
| V-5 | red-first | `GitHubCodeHostTests.C2308_a_bounded_read_refuses_a_body_over_the_cap_before_buffering_it` | a declared length over budget reads 0 body bytes; an undeclared body is read at most 31 bytes for a 10-char cap; chars over cap, 404 missing |
| V-6 | red-first | `GitHubCodeHostTests.C2308_a_bounded_read_is_conditional_and_a_304_is_answered_from_the_cache_under_the_cap` | an in-cap 200 is cached; the repeat sends `If-None-Match` and the 304 is answered from the cache; a smaller cap on the cached text is over; an over-cap 200 is not cached (Review e01fa2a7 D-1) |
| R-1 | regression | `ReviewIntakeGitTests.C2308_the_local_host_bounded_read_caps_by_blob_size_and_characters` | local host text / over (bytes) / over (chars) / missing. Green under the default too: it guards the override's answers, not its pre-check |
| R-2 | regression | the rest of `ReviewFileConventionsTests`, `ReviewRegexCheckTests`, `ReviewShippedRangeSelectionTests`, `ScriptedCodeHostTests`, `GitHubCodeHostTests`, `ReviewCodeHostAuditTests` | unchanged behaviour of the step, collate, the fake and both host decorators |
| R-3 | guard | `C1729LayeringGuardTests`, `TestLaneCategoryGuardTests`, `TestFixtureCleanupGuardTests` | the impacted-classes rows the diff selects (layering-guard, test-lane-category, test-fixture-cleanup) |

Red evidence (S1, not manifest rows): `CP-1-red` at `f0840c77d8` gave executed=5, passed=1 (R-1), failed=4 (V-1..V-4),
each at its decisive assertion. `CP-3-red3` at `808998264645` gave executed=1, failed=1 (V-5 at `declared.BytesRead.ShouldBe(0)`).
V-6 red at the D-1 red commit (repair task ef44a717): the second read sent no `If-None-Match`.

Positive controls, pending for SourceLanding Mutation:

- PC-1: in the step, move the `DeclaredAsync` binary check back after the head read. V-2 goes red.
- PC-2: in the step, read the head or base with `ReadFileAsync`. V-1 goes red.
- PC-3: drop the `Unreadable` branch, so the base is treated as added and counted clean. V-3 and V-4 go red.
- PC-4: in `GitHubCodeHost.ReadRawAsync`, drop the `ContentLength` pre-check. V-5 goes red at `BytesRead` 0.
- PC-5: in `ReadRawAsync`, read whole 80 KB chunks instead of `remaining + 1`. V-5 goes red at `<= 31`.
- PC-6: in `LocalGitCodeHost`, the `cat-file -s` pre-check. Known gap: no test observes it, because R-1 is behavioural.
- PC-7: in `ConventionReader.ReadSampleAsync`, read samples with `ReadAsync` (whole). V-1 goes red (the base's repository sample).
- PC-8: in `GitHubCodeHost.ReadBoundedFileAsync`, pass `null` instead of the cached entry. V-6 goes red at the sent `If-None-Match`.
- PC-9: in `ReadBoundedFileAsync`, return the cached text on a 304 without `Of(..., maxChars)`. V-6 goes red at the cap-2 read.
- PC-10: cache an over-cap 200 too. V-6 goes red at the second `wide.yaml` read.

### Checkpoints
Lane: server2 (Linux). Two isolated builds (Server.Review.Tests, Antiphon.Tests) and one for Invariants. CP-2 reuses CP-1's build.
Min is the `[Test]` count. `[Arguments]` cases make the executed count higher.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Server.Review.Tests -> bin-c2308-review/` | conventions | `/*/*/(ReviewFileConventionsTests*)\|(ScriptedCodeHostTests*)\|(ReviewRegexCheckTests*)\|(ReviewShippedRangeSelectionTests*)/*` | V-1, V-2, V-3, V-4, R-2 | 0 failed/skipped | 73 | 8 |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2308-review-rw-cp-2/` | local-host | `/*/*/ReviewIntakeGitTests/C2308_*` | R-1 | 0 failed/skipped | 1 | 2 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2308-tests/` | hosts | `/*/*/(GitHubCodeHostTests*)\|(ReviewCodeHostAuditTests*)\|(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)/*` | V-5, V-6, R-2, R-3 | 0 failed/skipped | 66 | 20 |
| CP-4 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2308-inv/` | guards | `/*/*/TestFixtureCleanupGuardTests/*` | R-3 | 0 failed/skipped | 1 | 4 |

- `run`: `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-19-card-2308-file-conventions-bounded-reads-plan.md --expected-source-sha <HEAD>`,
  then `wait` until the exit is not 75.
- Cost: on loaded server2 the `Antiphon.Tests` build took about 10 min for the red run, and the Server.Review.Tests build
  about 2 min.
