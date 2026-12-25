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

Appended by TestDesign on `feat/card-task-783c3283`. The fix design above is unchanged. This stage ran zero builds, zero tests, and zero positive controls. Head mode, `--expected-source-sha` the commit under test. The two new methods do not exist yet: every payload below is unbound until Code writes them. Binding required after Code.

Classification of both new methods: `Unit`, inherited from `[Category("Unit")]` on `ReviewFixVerifierTests`. No `[Category("Integration")]`, no `[Category("Slow")]`, no `[NotInParallel]`, no new `[Timeout]`, no `[Arguments]`. One TUnit result per new method. Adding a third `[Test]` would make the closed Min 23.

No separate red checkpoint row. A row's `Expect` is 0 failed, and CP-1 is `After` S2. S1 stays the unlisted red witness in the slice above: one native build through `scripts/antiphon build-slot`, then the two method filters, committed before it runs. Exit 1 at the first assertion named below is that witness. A zero-test TRX is not. Do not put S1 in this table.

The planner's first red lines are confirmed on the current verifier.

- `A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` fails first on `verdicts["F2"].Evidence!.Hunks.ShouldContain(h => h.Path == "tests/AccrualParityTests.cs" && h.Tag == "related")`. `RelatedFiles` (`ReviewFixVerifier.cs:503-526`) only name-matches and path-matches, so `tests/AccrualParityTests.cs` is not a candidate and `Hunks` is empty. The untouched verdict still carries that evidence object (`:231-235`), so `Evidence!` does not throw. Code adds the Shouldly custom message `parityHunkRelated` and puts no assertion above this line.
- `A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` fails first on `verdicts["F2"].Verdict.ShouldNotBe(FixVerifyVerdicts.Untouched)`. `VerifyAsync` never calls `ListConversationCommentsAsync`. The only commit touches `docs/README.md`, the anchor is not `gone`, and the verdict is `untouched`. Code adds the custom message `shaClaimWakes` and puts no assertion above this line. The green continuation is sharper than `ShouldNotBe(Untouched)`: the scripted answer is `not-fixed` at 0.91, so a rule-fixed short circuit fails `claimIsNotRuleFixed` on a later line. On this base that line is not reached.

### Inspection

- `RelatedFiles` (`ReviewFixVerifier.cs:503-526`) and the untouched gate (`:231-235`). Name and path only. No symbol scan. | V-1, R-1, R-2, G-1..G-9
- `Evidence` (`:451-499`). Finding-file ranks are anchor 0, original 1, file 2. Related is 3. `MaxHunkChars` is 1500 (`:178`). Budget is `EvidenceChars`, default 6000 (`ReviewFixVerifySettings`). | V-2, G-10
- `Citations` (`:529-545`) lists the finding file's added lines, then the anchor line. `State` (`:365-398`) labels replies `Thread replies:`. | V-2, V-3, G-11, G-14
- `ReviewThreadSync.Classify` (`ReviewThreadSync.cs:232-241`) and `ReplyBody` (`:208-211`). `ReviewWalk.BotLogin` is `antiphon[bot]`. | V-3, R-3, G-15..G-24
- `ReviewFileClassifier.Default` precedence: Snapshot and Generated before Test. `**/__snapshots__/**` is Snapshot. `**/tests/**` and `**/*Tests.cs` are Test. | R-1, G-6
- `ReviewAuthorChange.RangeAsync` (`ReviewAuthorChange.cs:173-174`) keeps sections in the caller's file set. The existing test is `Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used` (`ReviewFixVerifierTests.cs:92-100`). Do not edit it. | R-5, G-26
- `LocalGitCodeHost.ListConversationCommentsAsync` (`LocalGitCodeHost.cs:155-156`) throws `CodeHostException` / `Unsupported`. | R-4, G-25
- `ScriptedCodeHost.Comment` (`ReviewEndToEndFakes.cs:82-87`) stamps `DateTime.UtcNow`. `CommentListings` (`:91`) records each `since`. `ListConversationCommentsAsync` (`:415-422`) returns comments with `CreatedAt >= since`. | V-3
- Nearest fixture, already in the class: `Host`, `Diff`, `Commit`, `Scope`, `Verifier`, `Finding` (`ReviewFixVerifierTests.cs:497-577`). The class has 17 `[Test]` methods. `Extension_verdict_is_audited_and_refusals_fall_back_to_the_model`, `A_rejected_recheck_of_a_persons_fixed_reopens_the_finding_with_a_reply`, and `ReplyOnUnverified_off_or_a_higher_floor_keeps_the_unverified_note_off_the_thread` each have two `[Arguments]`. That is 20 results. | V-1..V-3, R-1..R-5
- Design 4.2.1 item 2 (`docs/features/012-review-engine/design.md:506-511`) is the sentence S2 edits. `VerifyAsync` does not call `ReviewVerifyUnits`. | exclusion, D-4

### Delivery inventory

No new session-input producer and no queue. The new read is one direct `ListConversationCommentsAsync` from `VerifyAsync`, and only for findings that would otherwise be untouched and have no thread claim.

Producer: that call. Destination: the verdict's `Replies` and the decision `State`. Persistence: none. Recovery: catch `CodeHostException` and continue with no comments (G-25). Receipt: `ScriptedCodeHost.CommentListings` has one `since`, and a qualifying comment leaves `fix_f2` on the scripted model request. A comment-list insert is not a receipt. No `UserPrompt`. Declared substitute: the scripted host. The symbol-test path does not call the listing.

### Proves it works now

Both methods use `Host()`, `Verifier(model)`, and `Scope()` the way `Confident_verdicts_fix_keep_open_or_outdate_findings_and_leave_untouched_ones_alone` does. Commits are `A`, then `L` parent `A`, then `F` parent `L`. The range `(L, F)` holds the diff under test. The head reader returns the text below for `src/AccrualKind.cs` and does not throw. `Kind.A` is only on line 3.

```
namespace Demo;
public static class AccrualKind {
    public static bool IsAccrual(this Kind kind) => kind is Kind.A;
    public static int Other() { return 1; }
}
```

Line 3 is the F2 anchor `public static bool IsAccrual(this Kind kind) =>`, `LineStart` 3, so `LocateAsync` returns `same-line`. Build diffs with the existing `Diff` helper. Its added line is cited at line 2 (`@@ -1,1 +1,2 @@`, context, then the `+` line).

Admitted symbols in the symbol-test F2 text are `IsAccrual` (backticked), `Accrual`, `Keep`, and `NamedInBody`. `classification` is a common word and is not a symbol. A one-character backtick `` `x` `` and the unbackticked token `Abc` are planted and are not symbols. Negative added lines contain none of `IsAccrual`, `Accrual`, `Keep`, or `NamedInBody`.

V-1 | `ReviewFixVerifierTests.A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence`. Recipe: one interdiff. Finding F2 on `src/AccrualKind.cs`. Title is the card's F2 title, with `IsAccrual` backticked for the producer and the consumer. Body is `Keep one definition, or add a test that checks the two lists match for every enum member.` plus `` `x` ``, the token `Abc`, and the path `tests/NamedInBody.cs`. The commit adds the files in the rows below and does not touch `src/AccrualKind.cs`. Model: `Answer("cheap", "fix_f2", "fixed", 0.95)`. Variant: the parity file is the only symbol hit that must be present. Case: the nine symbol paths, the name match, the path match, and the negative files, one `VerifyAsync`. Oracle, and the first failing assertion on this base: the `ShouldContain` above, message `parityHunkRelated`. Expected: a related hunk for `tests/AccrualParityTests.cs`. Actual: `Hunks` empty. Reachability after that line, not reached on this base: `Verdict` is `fixed`, and `model.Requests` contains question `fix_f2` (message `modelAsked`). Layer: `Evidence` / `RelatedFiles`.

| Path | Added line | Why it is in the diff |
|---|---|---|
| `tests/AccrualParityTests.cs` | `Assert.True(Producer.IsAccrual == Consumer.IsAccrual);` | the symbol hit |
| `tests/Sym01Tests.cs` … `tests/Sym08Tests.cs` | `IsAccrual` | eight more symbol hits, ordinal after the parity file |
| `tests/AccrualKindTests.cs` | `var n = 1;` | name match, no symbol |
| `tests/NamedInBody.cs` | `var n = 1;` | path named in the body, no symbol |
| `tests/UnrelatedTests.cs` | `Assert.True(true);` | no symbol |
| `tests/CommonWordTests.cs` | `var classification = 1;` | common word only |
| `tests/ShortIdTests.cs` | `var Abc = x;` | short tokens only |
| `tests/IsAccrualExtraTests.cs` | `var isaccrual = NotIsAccrual;` | case and boundary |
| `tests/ContextMentionTests.cs` | context and a removed line contain `IsAccrual`; the added line is `var ok = 1;` | not an added line |
| `tests/__snapshots__/Accrual.snap` | `IsAccrual` | Snapshot, not Test |

R-1 | same method, after `parityHunkRelated`. These paths stay out of `Hunks`: `tests/UnrelatedTests.cs` (`unrelatedStaysOut`), `tests/CommonWordTests.cs` (`commonWordStaysOut`), `tests/ShortIdTests.cs` (`shortIdentifierStaysOut`), `tests/IsAccrualExtraTests.cs` (`boundaryStaysOut`), `tests/ContextMentionTests.cs` (`contextMentionStaysOut`), `tests/__snapshots__/Accrual.snap` (`snapshotStaysOut`). On this base none of these lines run.

R-2 | same method, after the R-1 lines. `tests/AccrualKindTests.cs` is present with tag `related` (`nameMatchStays`). `tests/NamedInBody.cs` is present with tag `related` (`pathNamedStays`). Both pass on this base and are not reached. The cap of 8 is reachability, not a guard: `tests/Sym08Tests.cs` is absent and `Truncated` is true (`ninthPathStaysOut`). Nine small hunks fit in 6000 characters, so dropping the cap does not flip `fixed` versus `untouched`. No PC. The 24-symbol longest-kept rule has no PC: this fixture admits four symbols, and a shortest-kept extractor still keeps `IsAccrual`.

V-2 | same method, second `VerifyAsync`. Recipe: add commit `G` parent `F`, head `G`, raised at `L`, so `F` and `G` are both visible. `G` is five `@@` hunks of `src/AccrualKind.cs`, each one added line long enough that `Clip` leaves 1500 characters. Four such hunks fill the default 6000. The head text is unchanged, so the anchor stays `same-line`. Model answer is again `fixed` at 0.95. Oracle: `Truncated` is true and the decision `State` contains `tests/AccrualParityTests.cs` and `IsAccrual` (`paritySurvivesBudget`). Then the `fix_cite_f2` option values start with `tests/AccrualParityTests.cs:2` (`symbolLineCitedFirst`). On this base the method has already failed at `parityHunkRelated`. Layer: `Evidence` rank and `Citations`.

V-3 | `ReviewFixVerifierTests.A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk`. Recipe: the same graph, range `(L, F)` is only `Diff("docs/README.md", "+note")`. No test file. F2 uses the card title, the IsAccrual anchor, and `LineStart` 3, and has no thread event. `host.Comment(7, "c-f2", "dana", "OWNER", "Fixed F2 in abcdef1.")`. Model: `Answer("cheap", "fix_f2", "not-fixed", 0.91)`, and the same shape for `fix_thr` and `fix_sym` at 0.91. Every other finding in this method uses anchor `return 1;`, `LineStart` 4, and a lowercase title and body, so it does not inherit `IsAccrual`, `Accrual`, `Keep`, or `Title`. No comment body contains `src/AccrualKind.cs`. `Comment` stamps `DateTime.UtcNow`; finding `CreatedAt` stays the fixture clock `2026-12-03`. `since` is the earliest `CreatedAt` among findings that would otherwise be untouched, which is before that stamp. Do not pass `DateTime.UtcNow` as `since`. Oracle, and the first failing assertion on this base: `ShouldNotBe(Untouched)`, message `shaClaimWakes`. Expected: not `untouched`. Actual: `untouched`, and `Requests` is empty. Green lines next, not reached on this base: `Verdict` is `not-fixed` (`claimIsNotRuleFixed`); `State` contains `Replies:` and `Fixed F2 in abcdef1.` (`repliesSeen`); `Requests` contains `fix_f2` (`modelAsked`); `CommentListings` has one entry (`listedOnce`). A second listing returns the same comments, so `listedOnce` has no PC. Layer: the untouched gate and `State`.

### Guards the regression

- R-1: a common word, a short token, a case or boundary miss, a context or removed line, a snapshot path, and `tests/UnrelatedTests.cs` stay out of `Hunks`. | the symbol method
- R-2: `tests/AccrualKindTests.cs` and `tests/NamedInBody.cs` stay `related`. | the symbol method
- R-3: `Fixed.` with no SHA, a 6-hex token, an embedded 7-hex token, a `[bot]` author, another finding's key, a key prefix, a SHA that exists only inside `(code host comment …)`, and a comment on PR 8 stay `untouched`. | the SHA method
- R-4: `ListConversationCommentsAsync` throwing `CodeHostException` returns a verdict and leaves F2 `untouched`. | the SHA method, last call
- R-5: the range fallback still keeps only `src/A.cs`. | `Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used`, unchanged

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-1. `tests/AccrualParityTests.cs` is a `related` hunk. The finding is not left without a model question. | PC-1 |
| G-2 | D-1. `classification` does not make `tests/CommonWordTests.cs` related. | PC-2 |
| G-3 | D-1. Backtick length 1 and unbackticked length 3 do not match. | PC-3 |
| G-4 | D-1. The match is case-sensitive and stops at an identifier character. | PC-4 |
| G-5 | D-1. A context line or a removed line is not a new mention. | PC-5 |
| G-6 | D-1. A Snapshot path is not a test file. | PC-6 |
| G-7 | D-1. The six name suffixes still match. | PC-7 |
| G-8 | D-1. A path named in the body still matches. | PC-8 |
| G-9 | D-1. `tests/UnrelatedTests.cs` stays out. | PC-9 |
| G-10 | D-2. Symbol-test rank 2 keeps the parity hunk when five clipped finding-file hunks fill 6000. | PC-10 |
| G-11 | D-2. The parity added line is the first cite option. | PC-11 |
| G-12 | D-3. A non-bot PR comment with a 7-hex SHA and the finding key is not `untouched`. | PC-12 |
| G-13 | D-3. That claim is not a rule `fixed`. The scripted `not-fixed` stands. | PC-13 |
| G-14 | D-3. The claim text is in the `Replies:` block. | PC-14 |
| G-15 | D-3. `Fixed.` with no SHA stays `untouched`. | PC-15 |
| G-16 | D-3. A 6-hex token stays `untouched`. | PC-16 |
| G-17 | D-3. A 7-hex run inside a longer identifier stays `untouched`. | PC-17 |
| G-18 | D-3. An author that is `antiphon[bot]` or ends with `[bot]` does not count. The witness author is `helper[bot]`. | PC-18 |
| G-19 | D-3. A comment that names another finding, and not this key, path, or symbol, does not wake this finding. | PC-19 |
| G-20 | D-3. The key matches as a whole token. Key `AB` stays `untouched` for `Fixed ABC in abcdef1.` | PC-20 |
| G-21 | D-3. A SHA that exists only in the `(code host comment …)` marker does not count. | PC-21 |
| G-22 | D-3. A comment on another PR number does not count. | PC-22 |
| G-23 | D-3. A non-bot thread event `Fixed THR in abcdef1.` wakes that finding with no PR comment. | PC-23 |
| G-24 | D-3. A comment that names `IsAccrual` and a 7-hex SHA wakes SYM without SYM's key. | PC-24 |
| G-25 | D-3. `CodeHostException` from the listing does not fail `VerifyAsync`. | PC-25 |
| G-26 | D-4. `RangeAsync` still drops `docs/CHANGELOG.md`. | PC-26 |

26 guards, 26 controls, missing 0, no control mapped twice. `ninthPathStaysOut` and the 24-symbol cap are the reachability notes under R-2. `listedOnce` is reachability under V-3. The `Replies:` label and the claim text are one defect (G-14). The tag `related` is G-1's `ShouldContain`. A file that is both name-matched and symbol-matched is not a separate control: this fixture does not put one file under the budget. `#107` is out of scope. The epoch `since` arm is not a control: these findings have `CreatedAt`, and a `since` of `UtcNow` fails G-12.

SHA-method findings, one `VerifyAsync`, besides F2:

| Key | Claim | Message | Stays untouched |
|---|---|---|---|
| NRF | thread text `Fixed.` from dana | `bareFixedStaysUntouched` | yes |
| SHORT | PR 7, dana, `Fixed SHORT in abcdef.` | `shortShaStaysUntouched` | yes |
| EMB | PR 7, dana, `Fixed EMB in xabcdef1y.` | `embeddedShaStaysUntouched` | yes |
| BOT | PR 7, `helper[bot]`, `Fixed BOT in abcdef1.` | `botCommentStaysUntouched` | yes |
| ANT | PR 7, `antiphon[bot]`, `Fixed ANT in abcdef1.` | `botCommentStaysUntouched` | yes |
| OTH | PR 7, dana, `Fixed F9 in abcdef1.` | `otherFindingStaysUntouched` | yes |
| AB | PR 7, dana, `Fixed ABC in abcdef1.` | `keyPrefixStaysUntouched` | yes |
| MRK | thread `Fixed. (code host comment abcdef1)` from dana | `markerShaStaysUntouched` | yes |
| PR8 | PR 8, dana, `Fixed PR8 in abcdef1.` | `otherPrStaysUntouched` | yes |
| THR | thread `Fixed THR in abcdef1.` from dana, no PR comment | `threadShaWakes` | no |
| SYM | title `` `IsAccrual` ``, PR 7, dana, `Fixed the IsAccrual split in abcdef1.` | `symbolCommentWakes` | no |

`threadShaWakes` and `symbolCommentWakes` are `ShouldNotBe(Untouched)` plus the scripted `not-fixed`. The last call in this method wraps the host: a private nested type forwards `ICodeHost` to the scripted host and throws `new CodeHostException(CodeHostFailureKind.Unsupported, "list conversation comments")` from `ListConversationCommentsAsync`. Do not edit `ScriptedCodeHost` or `LocalGitCodeHost`. Oracle: the caught exception is null and F2 is `untouched` (`listingFailureStaysUntouched`). On this base the method has already failed at `shaClaimWakes`.

### Positive controls

Planner sketch, superseded by the closed table. The sketch's two rows are PC-1 and PC-12 here.

| PC | Mutation | Filter | Red assertion |
|---|---|---|---|
| PC-1 | Drop the symbol-test branch inside `RelatedFiles` so only the name and path rules remain | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `Hunks` does not contain `tests/AccrualParityTests.cs` |
| PC-2 | Ignore `ClaimsFixWithSha` in the untouched gate | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `F2` is `untouched` |

Post-land Mutation. Code runs V/R only. Review judges the pre-land tests. One method filter each. Break, red, restore, green. A zero-test result, a compile error, or a fixture error is not red. The Break cell is the mutation. The Red cell is the Shouldly custom message, except PC-26, which is the existing assertion and gains no new message. These messages are unbound until Code writes the methods.

| PC | Break | Filter | Red |
|---|---|---|---|
| PC-1 | break G-1 by deleting the symbol-test branch in `RelatedFiles` | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `parityHunkRelated` |
| PC-2 | break G-2 by treating `[a-z]{4,}` as a symbol | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `commonWordStaysOut` |
| PC-3 | break G-3 by lowering both length floors to 1 | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `shortIdentifierStaysOut` |
| PC-4 | break G-4 by matching with `Contains` and `OrdinalIgnoreCase` | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `boundaryStaysOut` |
| PC-5 | break G-5 by scanning context and removed lines as well as added lines | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `contextMentionStaysOut` |
| PC-6 | break G-6 by treating every changed path as a test | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `snapshotStaysOut` |
| PC-7 | break G-7 by deleting the six name-suffix comparisons | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `nameMatchStays` |
| PC-8 | break G-8 by deleting the path-named match | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `pathNamedStays` |
| PC-9 | break G-9 by relating every path `ReviewFileClassifier` calls Test | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `unrelatedStaysOut` |
| PC-10 | break G-10 by leaving symbol hunks at rank 3 and finding-file hunks at rank 2 | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `paritySurvivesBudget` |
| PC-11 | break G-11 by leaving `Citations` limited to the finding file | `/*/*/ReviewFixVerifierTests/A_differently_named_test_file_that_mentions_the_symbol_is_fix_evidence` | `symbolLineCitedFirst` |
| PC-12 | break G-12 by ignoring `ClaimsFixWithSha` in the untouched gate | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `shaClaimWakes` |
| PC-13 | break G-13 by returning `fixed` with `RuleProvider` when the claim matches, and not asking the model | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `claimIsNotRuleFixed` |
| PC-14 | break G-14 by not putting the claim into `Replies` | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `repliesSeen` |
| PC-15 | break G-15 by treating `Classify == Fixed` as a claim with no SHA regex | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `bareFixedStaysUntouched` |
| PC-16 | break G-16 by changing the SHA regex bound from 7 to 6 and keeping the identifier boundary | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `shortShaStaysUntouched` |
| PC-17 | break G-17 by searching for `[0-9a-fA-F]{7,40}` with no identifier boundary | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `embeddedShaStaysUntouched` |
| PC-18 | break G-18 by dropping the `BotLogin` check and the `[bot]` suffix check | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `botCommentStaysUntouched` |
| PC-19 | break G-19 by letting any non-bot Fixed-plus-SHA comment on this PR wake every untouched finding | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `otherFindingStaysUntouched` |
| PC-20 | break G-20 by using `Contains(key)` instead of a whole-token match | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `keyPrefixStaysUntouched` |
| PC-21 | break G-21 by classifying the event text without `ReplyBody` | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `markerShaStaysUntouched` |
| PC-22 | break G-22 by dropping the PR-number check | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `otherPrStaysUntouched` |
| PC-23 | break G-23 by ignoring thread events inside `ClaimsFixWithSha` | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `threadShaWakes` |
| PC-24 | break G-24 by requiring the finding key and ignoring a symbol in the comment | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `symbolCommentWakes` |
| PC-25 | break G-25 by deleting the `CodeHostException` catch around the listing | `/*/*/ReviewFixVerifierTests/A_fix_claim_that_names_a_sha_is_not_untouched_without_a_matching_hunk` | `listingFailureStaysUntouched` |
| PC-26 | break G-26 by deleting `.Where(s => wanted.Contains(s.Key))` in `RangeAsync` | `/*/*/ReviewFixVerifierTests/Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used` | `Sections.Keys.ShouldBe(["src/A.cs"])` |

PC-2 through PC-11 use the symbol-method filter from PC-1. PC-13 through PC-25 use the SHA-method filter from PC-12. Each control is one compiling edit. Assertion order in each method is the order of these messages, so the named message is the first failure for that edit. `modelAsked`, `listedOnce`, and `ninthPathStaysOut` sit after the guard they belong to and are not extra controls.

### Out of scope

- `#107` / `ReviewVerifyUnits`, and widening `RangeAsync` in production. The range pin is G-26 only.
- `ReviewAuthorChange` except the PC-26 mutation. `ReviewService`, `ReviewFixVerifySteps`, and the files the overlap table already excludes.
- A new setting, schema, migration, or process restart.
- `tests/UnrelatedTests.cs` as a product file. It exists only inside the scripted diff.
- Editing `ScriptedCodeHost`, `LocalGitCodeHost`, or the existing range test.
- A third new `[Test]`, an `[Arguments]` row, `Slow`, or `Integration`.

### Existing tests affected

`ReviewFixVerifierTests` gains the two methods. `Without_a_commit_listing_one_range_diff_limited_to_the_findings_files_is_used` stays as it is and is inside CP-1 because the filter is the class. No migration, public DTO, route, operation label, remote script, or statement budget. CARD-1782: none.

`tests/derived-impact-index.json` names other classes against `ReviewFixVerifier.cs`, including `ReviewEndToEndApiTests`. This slice does not change their contracts. They are not checkpoint rows.

### Checkpoints

The importer reads the first `### Checkpoints` heading. This is that heading. One row, one fresh build. `bin-c2411/` is absent in this worktree. The tool refuses an output that already exists. No second row reuses it.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2411/` | fix-symbol-tests | `/*/*/ReviewFixVerifierTests/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-4, R-5 | all listed, 0 failed | 22 | 8 |

`Min` 22 is the TUnit result count: 20 current results plus the two new methods. It is not the assertion count and not the 8 minutes. `EstimatedMinutes` 8 is provisional. This stage found no class receipt and did not measure a p95, so 8 is not a 2× claim. The derived row deadline is `max(15, 3 * 8)` = 24 minutes. One row derives a total of `max(30, 2 * 8 + 10)` = 30 minutes. No `totalTimeoutOverrideReason`. The class is in memory (`ScriptedCodeHost`, `ProviderDecisions`): no container, migration, or host startup. Slot wait is not part of the 8.

Run the committed S2 slice with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2411-fix-check-symbol-tests-plan.md --expected-source-sha <full HEAD> --rows CP-1`. The S1 red witness stays the two `build-slot` method runs in the slice above, native output, no `-o`, and is not this row.

### Cost

- Ordinary V/R floor (Code) = 8 minutes, the one `EstimatedMinutes`. Provisional. Unmeasured. The S1 red witness is unlisted and is not added to the floor.
- PC floor (Mutation) = 26 controls × 2 minutes = 52 minutes. Not measured. Not run here. Twenty-five controls edit `ReviewFixVerifier.cs`, so they run serially, one method filter each. PC-26 edits `ReviewAuthorChange.cs` and may run beside one verifier control. That overlap is not taken in the 52.
- Total = 8 + 52 = 60 minutes of V/R plus PC red/restore/green. The CP-1 build sits inside the 8. Do not set `--total-timeout` below 30 minutes for the one-row run.
- Savings: the class filter replaces an assembly run of about 25.5 minutes (CARD-0110's figure, not remeasured here). Batching PC-26 with PC-1 would drop one red/green pair, about 2 minutes, and the floor does not take it, so each control's red stays one assertion. No second checkpoint build.
- R10. Each new method starts zero git, dotnet, or shell processes. The host is the existing in-memory `ScriptedCodeHost`. `ReviewAuthorChange` reads that host. No database, no new timeout, no assertion that depends on host speed. The listing wrapper is in-process. No seam or budget gap sends this back to Plan.
