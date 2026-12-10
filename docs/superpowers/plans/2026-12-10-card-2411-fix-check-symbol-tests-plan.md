# CARD-2411 · Fix check sees a differently named test that names the finding's symbol

origin/master `9c870a16acf9dbb41c32d95253d597012ca2b03f` still has the bug. `RelatedFiles` selects a test only when its file name is `<finding file>Tests`, `Test`, `.test`, `.spec`, `_test` or `test_<name>`, or when the finding title or body names the path. A parity test in another file never becomes evidence, so the finding is `untouched` with no model call. A later unrelated edit of the finding file asks the model and shows only that edit, and a confident `not-fixed` is reported as still present.

GitHub [#230](https://github.com/michal-ciechan/Antiphon/issues/230) matches the card. The engine cited there, `3e309545f3d332a69e986adc21e48a98eb844896`, is an ancestor of this master. `git blame` on `RelatedFiles` is still `42fbbc12e625e3eac979c732e14d402fd8523ff4` (2026-12-03). No later commit changes that method.

This is not a session that waits for input. Parking and CARD-1083 do not apply.

Lane: Unit, platform Any. No `--runner` and no `--platform`. `GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this mirror (connection refused on the local API). Do not pin a host.

## Code overlap

Serialise Code with any other task that edits these methods. This slice edits only:

| File | Methods |
|---|---|
| `server/Application/Review/ReviewFixVerifier.cs` | `VerifyAsync`, `Evidence`, `RelatedFiles`, `Citations`, `State`; add `SymbolIdentifiers` and `ClaimsFixWithSha` |
| `tests/Antiphon.Tests/Review/ReviewFixVerifierTests.cs` | add `A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` and `A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` |
| `docs/features/012-review-engine/design.md` | section 4.2.1 item 2 only |

Do not edit `ReviewAuthorChange`, `ReviewVerifyUnits`, `ReviewFixVerifySteps`, `ReviewService`, `ReviewLayer*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CliProfile*`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, `HostStats*`, or `CurrentUserMiddleware.cs`.

## Ground truth

| What the card assumes | What the code does at `9c870a16` | Consequence |
|---|---|---|
| Related files are the finding file's same-named test file, plus paths named in the finding text. | `RelatedFiles` (`ReviewFixVerifier.cs:503-526`) matches `Path.GetFileNameWithoutExtension` against `<name>Tests\|Test\|.test\|.spec\|_test\|test_<name>`, and `PathLike` hits in title and body. Anchor text is not searched. | `tests/AccrualParityTests.cs` is invisible for a finding on `src/AccrualKind.cs`. |
| No hunk in the finding file or a related file means `untouched`, with no model call. | `VerifyAsync` (`:231-235`) does that when there are no commits, or when `evidence.Hunks` is empty and the anchor is not `gone`. The note is `the author's change touches none of its files`. | Round 2 of the report: F2 untouched, no question `fix_f2`. |
| The model then sees only the finding file and those related hunks. | `Evidence` (`:451-499`) candidates are hunks of `finding.FilePath` (tags `anchor`, `original`, `file`) and related paths (tag `related`, rank 3). Default evidence budget is 6000 characters (`ReviewFixVerifySettings.EvidenceChars`). | Round 3: an unrelated producer line is the whole state, and `not-fixed` at p=0.97 sticks. |
| The author's commits already contain the other test file. | `ReviewAuthorChange.ReadAsync` (`ReviewAuthorChange.cs:180-204`) stores every file of each listed commit. `changedPaths` in `VerifyAsync` (`:205`) is those section keys. | The symbol search can run on lines already loaded. No new diff call on the interdiff or patch-id path. |
| A range fallback might also hold that test file. | `RangeAsync` (`:173-177`) keeps only the paths the caller passed, which `VerifyAsync` (`:204`) sets to the findings' own files. `Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used` pins that. | A differently named test stays invisible when the host lists no commits or the commit cap trips. This slice does not widen that fallback. The reported incident used a commit listing. |
| A thread reply or PR comment that claims a fix with a SHA should also avoid `untouched`. | Replies copied into evidence (`:493-496`) are non-bot `finding.Events` only, and only matter if the model is asked. Conversation comments are listed by the poller for `/antiphon` commands (`ReviewPoller.HandleCommentsAsync`) and are not on the finding. `ReviewThreadSync.Classify` (`ReviewThreadSync.cs:232-242`) already reads "fixed" / "done" / "addressed" / "resolved", and rejects "not fixed". | A thread event is already in memory. A PR comment needs one best-effort listing, and only as the backstop when the finding would otherwise be untouched. |
| #107 unit ranking could choose evidence across the whole author change. | `ReviewVerifyUnits` scores structural units with head file text and a decision model. Design 4.2.1 names it for callers and callees of the anchored symbol. The fix check does not call it. | Out of this slice. The missing hunk is already in the commit diff. |

Existing tests affected for migrations, public DTOs or routes, operation labels, remote script functions and statement budgets: none.

`tests/derived-impact-index.json` lists extra classes against `ReviewFixVerifier.cs` (including `ReviewEndToEndApiTests` and several unrelated unit classes at the `ReviewFixVerifier.cs` entry). This slice does not change their contracts. The behavior witness is `ReviewFixVerifierTests` only. That class name has no suffix collision.

## Decisions

- **D-1. A changed test file is related when an added line names a finding symbol.** Symbols are the backticked identifiers (length at least 2) in the title, body and anchor, plus any other identifier there of length at least 4 that contains `_` or both a lower-case and an upper-case letter. Match a symbol on an added line only, case-sensitive, bounded by a character that is not a letter, digit or underscore. Cap 24 symbols, longest kept, ordinal. Cap 8 matching test paths, ordinal path order; further matches set `Truncated`. A path is a test when `ReviewFileClassifier.Default.Classify` returns `Test` (built-in globs, so `tests/AccrualParityTests.cs` matches and a snapshot or generated path does not). Keep today's name match and path-named match. Rejected: all-lowercase English words such as `producer` and `classification`, which would attach unrelated tests. Rejected: threading `Review:Files` settings into the verifier. Rejected: scanning removed lines or context lines, which would treat a pre-existing mention as a new fix.
- **D-2. Symbol-test hunks outrank an unrelated edit of the finding file, and their added lines are citable.** Ranks become anchor 0, original 1, symbol-test 2, other finding-file hunks 3, name-or-path related 4. A file that is both name-matched and symbol-matched uses rank 2. Tag stays `related`. `Citations` lists symbol-test added lines first, then the finding file's added lines, still `Take(MaxCitations)` (12). The final hunk list stays in commit order. Rejected: a new tag, which would change the prompt contract for every finding. Rejected: leaving symbol hunks at rank 3, which lets a medium unrelated edit consume the 6000-character budget before the parity test.
- **D-3. A fix claim that names a SHA is not `untouched`, and it is not an automatic `fixed`.** `ClaimsFixWithSha` is true when `ReviewThreadSync.Classify` returns `Fixed` and the body matches `[0-9a-fA-F]{7,40}` on an identifier boundary. Strip a trailing `(code host comment …)` marker with `ReviewThreadSync.ReplyBody` before classifying. A non-bot thread event on that finding is enough. A PR conversation comment counts only when `PrNumber` is this target, the author is not `ReviewWalk.BotLogin` and does not end with `[bot]`, and the body also contains the finding key as a whole token, the finding path, or one symbol. List comments once, only for findings that would otherwise be untouched and have no thread claim. `since` is the earliest such `CreatedAt` as UTC, or Unix epoch when `CreatedAt` is default. Catch `CodeHostException` and continue with no comments, so a local git host (`Unsupported`) does not fail the whole check inside `ReviewService.FixCheckAsync`. Put the claim first in `Replies`, then existing replies, `Take` 5. `State` labels that block `Replies:` instead of `Thread replies:`. The model still judges; empty hunks stay `(none in its files)`. Rejected: waking every finding for a bare "Fixed." with no SHA. Rejected: treating the claim as a rule verdict. Rejected: listing comments on every fix check, including ones that already have hunks.
- **D-4. Do not use #107 unit ranking, and do not widen the range fallback.** `ReviewVerifyUnits` needs head text and a model. The incident's test is already in the commit sections. Widening `RangeAsync` would drop the pin that the fallback is limited to the findings' files and could pull a large diff into the path used because the change was already too big. The reported rounds were an interdiff.

No new setting, schema, migration, or process restart. The next server process that loads this assembly applies it on the next fix check. A master land is not activation.

## Slices

### S1 · Red witness

Commit only the two tests in `tests/Antiphon.Tests/Review/ReviewFixVerifierTests.cs`. Do not change production yet.

`A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` builds an interdiff the way `Host()` already does. Finding `F2` on `src/AccrualKind.cs`, anchor `public static bool IsAccrual(this Kind kind) =>` still present at the head (same line, so the gone shortcut does not fire). The title is the card's F2 title, with `IsAccrual` in backticks for both the producer and the consumer. The body is: Keep one definition, or add a test that checks the two lists match for every enum member. One commit adds `tests/AccrualParityTests.cs` with an added line `Assert.True(Producer.IsAccrual == Consumer.IsAccrual);` and adds `tests/UnrelatedTests.cs` with `Assert.True(true);`, and does not touch `src/AccrualKind.cs`. The model would answer `fix_f2` = `fixed` at 0.95.

The red assertion, first in the test:

```csharp
verdicts["F2"].Evidence!.Hunks.ShouldContain(h => h.Path == "tests/AccrualParityTests.cs" && h.Tag == "related");
```

On `9c870a16` that fails: `Hunks` is empty. The same run's `verdicts["F2"].Verdict` is `untouched`, and `model.Requests` has no `fix_f2`. `tests/UnrelatedTests.cs` must stay absent after the fix. A second call in the same test adds a later commit that changes one unrelated line of `src/AccrualKind.cs`; the decision `State` must contain both `tests/AccrualParityTests.cs` and `IsAccrual`. On master that state has only the producer hunk.

`A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` uses a commit that changes only `docs/README.md`. `F2` has no thread event. `ScriptedCodeHost.Comment(7, "c-pr", "dana", "OWNER", "Fixed F2 in abcdef1.")` is the PR comment. The red assertion:

```csharp
verdicts["F2"].Verdict.ShouldNotBe(FixVerifyVerdicts.Untouched);
```

On master the verdict is `untouched` and `Requests` is empty. In the same test, a finding whose only reply is `Fixed.` (no SHA) stays `untouched`, and a comment by `antiphon[bot]` that names another finding and `abcdef1` does not wake `F2`.

Run this red witness with `scripts/antiphon build-slot` and `dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence'`, then the same for `A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk`. Native output. No `-o`. This run is unlisted: it is the red witness before the fix, and it is committed in S1 before it runs. Do not checkpoint S1.

### S2 · Evidence rule

Edit only the methods in the overlap table, plus the 4.2.1 item 2 sentence in `docs/features/012-review-engine/design.md`: related files also include a changed test file whose added lines name a symbol from the finding; a finding is not untouched when such a hunk exists, or when a non-bot thread reply or this PR's conversation comment claims a fix and names a 7–40 hex SHA; the range fallback stays limited to the findings' files; #107 ranking is not used on this path.

`RelatedFiles` takes the author commits (it is only called from `Evidence`) and keeps the current name and path rules. `SymbolIdentifiers` and `ClaimsFixWithSha` are internal static on `ReviewFixVerifier`.

## Performance budget

No measured p95 for `ReviewFixVerifierTests`. The figure below is provisional. TestDesign may replace it from a receipt of this class. Do not add a second `### Checkpoints` heading.

- Selection: `tests/Antiphon.Tests`, filter `/*/*/ReviewFixVerifierTests/*`. One class. No app batch and no downstream project. The class is in-memory (`ScriptedCodeHost`, `ProviderDecisions`). No container, migration, snapshot or host startup.
- Phases: build of `tests/Antiphon.Tests` is the row; test body is the scripted host. Slot wait is not part of `EstimatedMinutes`. Record build and test durations from the checkpoint receipt. External calls in the test: none. Production fix check, outside this row: the new comment listing is at most one `ListConversationCommentsAsync`, and only when a finding would otherwise be untouched (`GitHubCodeHost.MaxListingPages` 10, page size 100). A `CodeHostException` ends that listing.
- Setup: the existing test host. No fresh process per test. No new `[Timeout]`.
- Timeouts: none added. The row uses the checkpoint tool's derived deadline. Provisional wall for CP-1 is 8 minutes (build plus a class that is seconds today: 17 `[Test]` methods, three of them with two `[Arguments]`, 20 results, plus 2 new methods = 22). That is under 30 minutes, so no Debug task. A later measurement replaces this 8; until then it is not a p95 and not a 2× timeout claim.

### Cost

Ordinary Code floor is 8 minutes, the sum of `EstimatedMinutes`. Authoring is extra. `--expect-about` for Code is that floor plus authoring.

## Verification design

TestDesign confirms this table in place. The row is already closed.

V-1. A changed test file that is not the finding file's same-named test, whose added lines contain a symbol from the title, body or anchor, is a `related` hunk, the finding is not `untouched`, and the model is asked. An added line with no symbol is not.

V-2. With no matching hunk, a non-bot PR comment or thread reply that classifies as fixed and contains a 7–40 hex SHA keeps the finding out of `untouched` and puts the text in `Replies:`. `Fixed.` with no SHA stays `untouched`. A bot comment does not count. The model answer is still required; the claim is not a rule `fixed`.

R-1. Name-matched `<File>Tests` still counts. The range fallback still drops every file that is not a finding file (`Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used` stays green without an edit).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2411/` | fix-symbol-tests | `/*/*/ReviewFixVerifierTests/*` | V-1, V-2, R-1 | all listed, 0 failed | 22 | 8 |

`Min` is 22 TUnit results: the class's 20 current results plus the two new methods. It is not the assertion count and not the 8 minutes.

## Mutation pack

Post-land, method-scoped, on the bound pack. Not part of CP-1.

| PC | Mutation | Filter | Red assertion |
|---|---|---|---|
| PC-1 | Drop the symbol-test branch inside `RelatedFiles` so only the name and path rules remain | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `Hunks` does not contain `tests/AccrualParityTests.cs` |
| PC-2 | Ignore `ClaimsFixWithSha` in the untouched gate | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `F2` is `untouched` |

Restore both mutations and rerun those two filters green. A zero-test or build failure is not red.
