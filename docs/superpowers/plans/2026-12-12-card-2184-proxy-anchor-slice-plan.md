# CARD-2184 proxy host anchor, real-line note, and outdated-host Fixed guard

Plan for the remaining GitHub #93 slice. Investigate `3fa77e94` recorded the audit at [docs/investigations/2026-12-12-card-2184-proxy-anchor-threads.md](../../investigations/2026-12-12-card-2184-proxy-anchor-threads.md) on this branch at `da41b9590b8b9743cc006666f994a44efa0b55cc`. Acceptance points 1 and 3 are already met (rules-only proxy posting, header and permalink, `off|same-file|any-file`, selection and second-round tests). This slice closes points 2, 5, and 6, and keeps point 4's default. The cheap-model tie-break stays out.

Complexity is small. Two commits: S1 red, S2 green. One additive nullable jsonb column. Verification is in this plan. There is one `### Checkpoints` heading.

`GET /api/runner-defaults` and `GET /api/session-runners` from this runner mirror both refused the connection on `127.0.0.1:17202` (HTTP 000). The plan does not name a fleet host. Checkpoints omit `--runner` and `--platform`. The card platform is Any.

This slice does not add a session that waits for input.

This is not a new shared seam. `ReviewProxyAnchor` already owns host choice, the header, and the permalink. The stored host and the two new predicates live on that type. Publish and thread sync call them. Inlining either predicate would make each caller reimplement "is this the host line" and "is the anchor in the diff".

## Decisions

D-1. Store the proxy host on the finding as nullable jsonb `HostAnchorJson`. The property is `string? HostAnchorJson` on `ReviewFinding`, next to `PostingMode`, with no JSON attribute and no `HasColumnName`. The column type is `jsonb`, nullable, with no index and no backfill. The migration name is `AddReviewFindingHostAnchor`. Its id must sort after `20261211011808_AddReviewGateReasonDetails`. If master has a newer migration when Code scaffolds, remove the unpublished migration and re-scaffold. `Up` is one `AddColumn`. Keep the scaffolded `Down` `DropColumn`, the same shape as `AddReviewGateReasonDetails`. The previous server ignores the column.

No existing finding column fits. `Flags` is a required `text[]` of flag tokens (`ReviewEngine.cs` 496, snapshot 9437) and `IsClaimedFixed` reads `ExternalFlag` from it. `Placement` is `varchar(16)` for `inline|summary|below-bar` (`ReviewEngineModel.cs` 536). `Hunk` is the unified-diff text. `Anchor`, `FilePath`, and `LineStart` stay the real subject. `PostingMode` stays `[NotMapped]` and still reaches only `review.finding.posted` (`ReviewOutboxCapture.cs` 114).

The JSON object is the card's hostAnchor. `ReviewHostAnchor` is an Application record: `ReviewHostAnchor(string Path, int Line, string Rule, string? NotedHeadSha = null, int? NotedLine = null)`. `ReviewProxyAnchor.Write` and `Read` use `JsonSerializerDefaults.Web` and `WhenWritingNull`, the same options as `ReviewGateReasons`. Property names are camelCase: `path`, `line`, `rule`, `notedHeadSha`, `notedLine`. Null noted fields are omitted. There is no `model` field. `Read` of null, empty, or invalid JSON returns null and does not throw. Assigning `HostAnchorJson` is always a new string so EF sees the change.

Write the JSON only in the publish loop that records the proxy comment id (`ReviewReviewSteps.cs` 1466–1474), and only when `proxyHost` is set and `ExternalCommentId` was just set. A proxy post that came back without a comment id leaves the column null.

Rejected: overloading `Anchor`, `Hunk`, `Placement`, or `Flags`. Rejected: reading publish node output from `ReviewThreadSync.Apply`, which is pure and does not see node output. Rejected: a public DTO field, an outbox field, or persisting `PostingMode`.

D-2. "The real line is now in the diff" is `ReviewDiffAnchors.Locate(diff, finding.FilePath, finding.Anchor)` with no file text (`ReviewDiffAnchors.cs` 72–86). A non-null result is in the diff. Its `Line` is the line the note names, which can differ from stored `LineStart`. Exact trimmed match wins over `Contains`. A context line and an added line both count. A miss returns null.

`ReviewProxyAnchor.Note(ReviewHostAnchor host, int? realLine, string path, string? blobRoot, string headSha)` returns the reply body when `realLine` is non-null and `host.NotedHeadSha` is null. Otherwise it returns null. The body starts with the same info mark as `Header` and names the located `path:line`, with a permalink from the existing `BlobRoot` plus head sha when `blobRoot` is known. The body is:

```text
ℹ️ The line this thread is about, `path:line`, is now in this PR's diff ([view](url)). The conversation stays on this thread. This host line is still not the subject.
```

Omit the view link when `blobRoot` is null, as `Header` does (`ReviewProxyAnchor.cs` 113–118). Do not change `Header`, `Rank`, `FilePath`, `LineStart`, or `Anchor`. Do not clear the host after the note. Do not post a second inline comment. One note per finding, not one per head. `NotedHeadSha` and `NotedLine` are written only after `ReplyToThreadAsync` returns.

Rejected: treating `LineStart` equality as "in the diff". Rejected: passing file text into `Locate`, which would count a line that is only in the file.

D-3. The note runs inside `PublishAsync`, on findings that were already posted before this publish creates new ones. Snapshot them from `TrackedFindingsAsync` (`ReviewReviewSteps.cs` 1250) before the create loop adds findings at 1296. A finding posted in this same publish is not noted in this pass.

A candidate is `Posted`, has `ExternalCommentId`, `Read` returns a host whose `NotedHeadSha` is null, and `Status` is `Open`, `WillFix`, or `Disputed`. `Fixed`, `Accepted`, `Dismissed`, `Outdated`, and `Deferred` are skipped. A claimed Fixed is status `Fixed`, so it is not noted. The outdated-host guard still applies to it at sync time.

Fetch `walk.DiffAsync(walk.WholeRange)` once and share that string with the proxy pick when the pick also runs. A diff fetch that throws is the existing publish failure. Do not catch it. When `CanReplyToThreads` is false or the run has no PR number, add a walk warning and leave every candidate unnoted. Call `walk.Host.ReplyToThreadAsync` with the stored `ExternalCommentId`. On `CodeHostException` only, add a warning and leave that finding's `NotedHeadSha` null so the next publish retries. Do not fail the node. Do not swallow other exceptions. Do not list threads to dedupe. A process death after the reply and before save can post the note twice. That is accepted.

The current `ProxyAnchor` value does not suppress the note. The pass runs when the new-review post block is skipped. `simple-change[simple]` skips publish entirely (`pr-review.yaml` 51), so the note waits for a later round that runs publish. Do not edit the workflow.

When at least one note was sent, append to the publish summary: `Noted the real line is now in the diff: F1, F2`. Leave the `Proxied` list as it is. `ReviewService` (`ReviewService.cs` 2540–2541) still takes the finding key from `Proxied` with `Split(' ', 2)[0]`.

Rejected: a `Pending` finding event through `ReviewFindingSync`. That path posts status replies and can resolve the thread. Rejected: putting the note in `ReviewFixVerifySteps`. Fix-verify judges the real file and line, can be off, and is skipped on the first iteration. Both replies can exist. Fix-verify usually runs first. The e2e must not require the note to be the only reply.

D-4. In `ReviewThreadSync.Apply` (`ReviewThreadSync.cs` 117–125), skip the bot Fixed confirmation when `ReviewProxyAnchor.OutdatedLineIsProxyHost(finding.HostAnchorJson, thread.Path, thread.Line)` is true. The helper returns false when `Read` returns null, including invalid JSON, so a finding with no stored host keeps today's confirmation. It returns true when a host is stored and `thread.Path` is null or `thread.Line` is null. It returns true when the path is ordinal-equal to the stored host path and the line equals the stored host line. Otherwise it returns false, and today's confirmation stands, including a comment GitHub reports on a different line. GitHub's thread line is `line` else `originalLine` (`GitHubCodeHost.cs` 630–634), so an outdated thread still carries the original host line.

The `trustAuthor` path is unchanged (the existing `if` already requires `!trustAuthor`). The external outdated path (`ReviewThreadSync.cs` 297–301) is unchanged. Fix-verify remains the confirmation of a real fix of the real anchor.

Rejected: adding a move-comment operation to `ICodeHost`. The interface has reply, list, and resolve (`ICodeHost.cs` 81 and 119–123) and no move. Rejected: confirming Fixed whenever the thread is outdated and a host happens to be stored, which would also suppress a comment that no longer sits on the host line.

D-5. Do not edit `ReviewService.cs`, `ReviewDtos.cs`, `client/src/api/reviewEngine.ts`, the outbox payload, `pr-review.yaml`, `ICodeHost.cs`, `ReviewFixVerifier`, `ReviewIdentity*`, `ReviewSelectionSteps`, `ReviewViewer`, or `CurrentUserMiddleware`. The run page keeps inferring "proxied" from publish output. `ReviewFindingPlacementView` stays fed by those `Proxied` strings. New proxy rows still emit them.

D-6. `ReviewPolicySettings.ProxyAnchor` stays `"off"` (`ReviewPolicySettings.cs` 203–208). Do not change `Rank` (`ReviewProxyAnchor.cs` 98–108). Update the `ProxyAnchor` paragraph in `docs/features/012-review-engine/getting-started.md` (line 1822) in S2: the host is stored on the finding; one reply is posted when the anchor later appears in the diff; an outdated host line does not confirm Fixed; the default stays `off`; the model is not built. Leave `kafka-events.md` unchanged. The outbox payload is unchanged.

D-7. Parked, outside this slice: a cause-file preference, a distinct section-header rank, a distinct first-line-of-new-file rank, moving the GitHub comment, persisting `PostingMode`, and exposing hostAnchor on the finding DTO. `#` already counts as a comment (`ReviewProxyAnchor.cs` 103–105).

## Cheap-model tie-break (not in this slice)

`Rank` then line number is a total order (`ReviewProxyAnchor.cs` 91–95 and 98–108): blank, then comment or closing bracket, then the first line in the diff, then any line, then the smaller line number. Two eligible lines do not tie. A completion call would add a cost and a failure path for a choice the rules already make unique. The owner left this unbuilt. This slice does not add it, does not add a cost cap, and does not flip the default. The C2110 publish tests pin legacy placement under `off`.

## Ground truth

Citations are this base, `da41b9590b8b9743cc006666f994a44efa0b55cc`.

| Premise | What the code does | This slice |
|---|---|---|
| A finding already in the diff is posted on its own line. | The proxy loop skips `candidate.InDiff` at `ReviewReviewSteps.cs` 1376–1380. | Unchanged. |
| The host path, line, and rule are not stored. | `PostingMode` is `[NotMapped]` at `ReviewEngine.cs` 536–537. Publish sets it at 1474. The outbox copies it at `ReviewOutboxCapture.cs` 114. `ProxyHosts` live only on `PublishOutput` (278, 1507–1512). | D-1. |
| The comment names the real location and links the reviewed head. | `ReviewProxyAnchor.Header` 113–118 and `BlobRoot` 122–128. | Unchanged. |
| The default is `off`. | `ReviewPolicySettings.cs` 208. `ReviewPolicyLayering` accepts `off\|same-file\|any-file`. | D-6. The initializer stays `"off"`. |
| An outdated thread confirms a person's Fixed. | `ReviewThreadSync.cs` 117–125, for every non-external claimed finding. `IsClaimedFixed` requires status `Fixed` and a person's Fixed event (`ReviewRoundsPolicy.cs` 66–72). | D-4 adds the host exception. |
| The host can reply on a thread and cannot move one. | `ICodeHost.ReplyToThreadAsync` at `ICodeHost.cs` 81. Resolve is at 123. | D-3 uses reply. No new operation. |
| A later round keeps the proxy thread. | `A_second_round_keeps_the_proxy_thread_and_does_not_reuse_its_line` pushes `FixDiff`, which does not contain the constructor, and asserts one WillFix reply on `c1`. | That test stays the negative witness. |
| The picker has no remaining tie. | `Rank` 98–108, then `ThenBy` line at 93. | D-7 and the cheap-model section. |
| Fix-verify judges the real anchor. | It uses `BlobRoot` only for a moved-line link. | Unchanged. |

## Slices

S1, red, compiles. The snapshot stays valid because the new property is `[NotMapped]`.

- Add `HostAnchorJson` with `[NotMapped]` beside `PostingMode`.
- Add `ReviewHostAnchor`, `Write`, and `Read`. Both return null.
- Add `RealLine` returning null, `Note` returning null, and `OutdatedLineIsProxyHost` returning false.
- Do not change `Apply`. Do not change `PublishAsync`. Do not add a migration.
- Add the tests named below. The four red witnesses fail. The three negative controls pass on these stubs.

S2, green.

- Remove `[NotMapped]`. Map `HostAnchorJson` as nullable jsonb in `ReviewEngineModel.cs`.
- Scaffold `AddReviewFindingHostAnchor` through the build slot, after `dotnet tool restore`:

```text
scripts/antiphon build-slot --label migration-scaffold -- dotnet ef migrations add AddReviewFindingHostAnchor --project src/Antiphon.Server.Persistence --startup-project server --output-dir ../../server/Migrations
```

- Review `Up`. It is one nullable jsonb `AddColumn`. If the scaffold adds anything else, remove the migration and re-scaffold. Do not hand-edit the designer.
- Replace the stubs. `Write` and `Read` round-trip. `RealLine` is `Locate` without file text. `Note` is D-2. `OutdatedLineIsProxyHost` is D-4, and `Apply` calls it inside the existing `if` before `AddBotEvent`.
- Wire the publish write and the note pass (D-1, D-3).
- Update the `ProxyAnchor` paragraph in `getting-started.md`.

## Files

Code touches these files:

- `server/Domain/Entities/ReviewEngine.cs` — plain nullable string.
- `server/Infrastructure/Data/ReviewEngineModel.cs` — jsonb map.
- `server/Migrations/<id>_AddReviewFindingHostAnchor.cs`, its designer, and `server/Migrations/AppDbContextModelSnapshot.cs`.
- `server/Application/Review/ReviewProxyAnchor.cs` — record, `Write`, `Read`, `RealLine`, `Note`, `OutdatedLineIsProxyHost`.
- `server/Application/Review/Execution/ReviewReviewSteps.cs` — write the JSON when the proxy comment id is recorded; note pass.
- `server/Application/Review/ReviewThreadSync.cs` — the `if` at 117–125.
- `tests/Antiphon.Tests/Review/ReviewProxyAnchorTests.cs`
- `tests/Antiphon.Tests/Review/ReviewThreadRulesTests.cs`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.ProxyAnchor.cs`
- `tests/Antiphon.Server.Persistence.Tests/Migrations/AppDbContextModelTests.cs`
- `docs/features/012-review-engine/getting-started.md` — the `ProxyAnchor` row only.

The `ReviewThreadSync` hunk is lines 117–125. No plan file on this tree names CARD-2225 or CARD-2338. The CARD-2183, CARD-2185, CARD-2187, and CARD-2188 plans name other files and leave `ReviewThreadSync` and `ICodeHost` alone. Code re-checks `git diff` overlap on `ReviewThreadSync.cs` 117–125 before editing. A later edit of that `if` is the conflict hunk. There is no shared hunk with `ReviewService.cs`, `ReviewIdentity*`, or `ReviewSelectionSteps`.

## Tests

Names are the contract. On this base the new names have no suffix sibling. `ReviewProxyAnchorTests`, `ReviewThreadRulesTests`, and `AppDbContextModelTests` each occur once. `An_outdated_proxy_host_line_does_not_confirm_a_persons_fixed*` does not match `An_outdated_thread_confirms_a_persons_fixed_once_and_leaves_an_open_finding_open`. Code re-greps before freezing a starred filter.

`ReviewProxyAnchorTests`, `[Category("Unit")]`, 8 methods today, 12 after S1. No `[Arguments]`.

- `Host_anchor_json_round_trips_path_line_and_rule` — red on S1 because `Write` returns null. After S2, `Read(Write(host))` equals the host, null noted fields are omitted, and invalid JSON reads as null.
- `A_right_side_anchor_is_the_real_line_now_in_the_diff` — red on S1 because `RealLine` returns null. After S2, a right-side context line whose trimmed text is the anchor returns that line number.
- `A_diff_that_misses_the_anchor_does_not_count_as_the_real_line` — passes on the null stub and must still pass after S2. A diff that does not contain the anchor returns null. This is the width check. It is not a red witness.
- `A_noted_host_is_not_noted_again` — passes on the null stub and must still pass after S2. A host with `NotedHeadSha` set yields a null body even when `RealLine` would hit. Width check. Not a red witness.

`ReviewThreadRulesTests`, `[Category("Unit")]`, 10 methods today, 13 after S1. No `[Arguments]`. Build on `Claimed` and `Finding` (status `Fixed`, person Fixed event, `FilePath` `src/Lease.cs`). The thread the host matches uses that path and line.

- `An_outdated_proxy_host_line_does_not_confirm_a_persons_fixed` — calls `Apply`. Red until `Apply` consults the host. Host JSON is the thread's path and line, `IsOutdated` is true, the finding is claimed Fixed. Expect no bot Fixed event.
- `A_missing_thread_line_on_a_stored_host_does_not_confirm` — calls `Apply`. Red on S1. A stored host and a thread whose line is null do not confirm.
- `An_outdated_line_that_is_not_the_stored_host_still_confirms` — passes on the stub, because `Apply` confirms every claimed finding, and must still pass after S2. The thread line differs from the stored host line, so the bot Fixed event is still added. Width check. Not a red witness.
- The existing `An_outdated_thread_confirms_a_persons_fixed_once_and_leaves_an_open_finding_open` stays the null-host control. Do not duplicate it. It is in the S2 class row.

`AppDbContextModelTests`, namespace `Antiphon.Tests.Migrations`, `[Category("Unit")]`. Ten `[Test]` methods today. `Legacy_optional_columns_remain_nullable` has 12 `[Arguments]`, so the class executes 21 results. Plus the new method is 22. Recount if the class changed before freezing `Min`.

- `Review_finding_host_anchor_is_nullable_jsonb` — red on S1 because a `[NotMapped]` property is absent from the EF model (`FindProperty` is null). After S2, the property is nullable, the column name is `HostAnchorJson`, and the column type is `jsonb`.

`ReviewEndToEndApiTests`, `[Category("Integration")]`, `[NotInParallel("ReviewEndToEnd")]`. Add the method on the existing `ProxyAnchor` partial. New PR number 2353. Do not reuse 113, 2350, 2351, or 2352.

- `A_later_diff_containing_the_real_anchor_replies_on_the_proxy_thread` — red on S1. The failure is the missing reply body `is now in this PR's diff`. A setup failure does not count. Round 1 is the same-file proxy family: constructor `public Lease(IDbContext db)` outside `Diff`, thread on the closing bracket, `ProxyAnchor` `same-file`, file text `LeaseFile`. Round 2 pushes a new head whose whole-PR diff contains that constructor as a right-side line (a context line is enough). `FileContents` at that head still contain the constructor, so the finding stays open. Use the same still-present decision script as the existing second-round test. Do not push `FixDiff`. Assert a reply on the round-1 comment id whose body contains `is now in this PR's diff` and `src/Lease.cs`. Do not assert it is the only reply. F1's external thread stays the round-1 thread. There is no second F1 inline comment on the constructor line. The round-2 publish summary contains `Noted the real line is now in the diff`.
- `A_second_round_keeps_the_proxy_thread_and_does_not_reuse_its_line` is unchanged. `FixDiff` does not contain the constructor, and `Replies.ShouldHaveSingleItem` fails if a note is posted. It is in the S2 e2e row only.

## Existing tests affected

The migration selects the `migrations` row in `tests/impacted-classes.json` because of `server/Migrations/**` and `server/Infrastructure/Data/**/*Model.cs`. Resolve it at Merge with `scripts/antiphon impacted-classes --range <base>..<tip> --json`. Ordinary Code scope is the closed checkpoint table. Do not run `WholeMigrationHistoryTests` or `tests/Antiphon.Migrations.Tests` in that scope. Do not add a `[MigrationTarget]` test. `MigrationWindowGuardTests` keeps the newest five migrations and any migration within seven days of the newest. If a later migrations-row failure names a test to delete, delete only that named test.

No public DTO, route, operation label, or remote script changes. `tests/impacted-classes.json` does not name `ReviewEngine.cs`, `ReviewThreadSync.cs`, or `ReviewProxyAnchor.cs`. The `getting-started.md` edit is an evidence-diff change with no checkpoint row.

`A_major_outside_the_diff_is_posted_in_full_in_the_summary` (PR 114) asserts an empty comment list while `ProxyAnchor` is `off`. It is PC-4. It is not a checkpoint row. This slice does not edit the initializer, so the test stays green.

## Verification design

S1 runs the red rows on the S1 commit only. Each red row exits 1 (`FailedTests`). A red row that exits 0 is a stub and does not count. A zero-test TRX does not count. Do not rerun CP-1 through CP-4 after S2. They would pass and stop being the red witness.

The negative controls pass on the S1 stubs by construction. They are in CP-5 so the real helpers are checked for width: a miss must stay null, a noted host must stay silent, and an outdated line that is not the stored host must still confirm. They are not red witnesses of the old production line.

CP-4 and CP-6 are `Serial` because the class is `[NotInParallel("ReviewEndToEnd")]` and uses Postgres. The e2e factory is paid twice on purpose, once red and once green, so the reply call site has a red-before-green witness. CP-6 also runs the existing `FixDiff` test, which must stay a single WillFix reply.

Run two invocations per commit so each invocation's `EstimatedMinutes` sum stays under 30. Head mode. `--expected-source-sha` is that commit's full HEAD. The checkpoint tool takes its own build slot. Do not wrap it in `build-slot`. Start a run only when the one-minute load is below 16. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`. Direct builds use native `bin/` and `obj/`. Checkpoint output paths are the `bin-c2184-*/` cells below.

S1:

```text
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-12-card-2184-proxy-anchor-slice-plan.md --expected-source-sha <S1 sha> --rows CP-1,CP-2,CP-4
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-12-card-2184-proxy-anchor-slice-plan.md --expected-source-sha <S1 sha> --rows CP-3
```

The first S1 invocation exits non-zero because CP-1, CP-2, and CP-4 fail their tests. The second exits non-zero because CP-3 fails. That is the witness.

S2, after the green commit, both invocations exit 0:

```text
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-12-card-2184-proxy-anchor-slice-plan.md --expected-source-sha <S2 sha> --rows CP-5,CP-6
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-12-card-2184-proxy-anchor-slice-plan.md --expected-source-sha <S2 sha> --rows CP-7
```

Lane: CP-1, CP-2, and CP-5 are Unit. CP-3 and CP-7 are Unit on `Antiphon.Server.Persistence.Tests`. CP-4 and CP-6 are Integration. No new `[Slow]`. No new `[Timeout]`. The existing e2e step timeout stays. Do not widen a timeout or loosen an assertion to turn a red row green.

### Guard roster

These are named checks. They are not checkpoint rows. The historical layering union is not ordinary Code scope.

- `C1729LayeringGuardTests`. The new logic stays in Domain, Application, and Infrastructure. The Domain property is a plain string. S1 may use the `[NotMapped]` attribute already present on `PostingMode`. S2 removes it. No new project reference. No `System.Text.Json` attribute on the entity.
- `TestLaneCategoryGuardTests`. The new unit methods stay on the existing `[Category("Unit")]` classes. The e2e method stays on the existing Integration partial. The model assertion stays on the Unit model class.
- Fixture cleanup. This slice adds no git fixture and no temp repo. The e2e uses the existing factory disposal. `TestClassificationGuardTests` is untouched because there is no new `[Slow]`.

### Positive controls

Method-scoped, for a later Mutation. Not executed in Code. Each cycle uses `--treenode-filter "/*/*/ClassName/ExactTestMethod"`.

- PC-1. Force `RealLine` to return null. `A_right_side_anchor_is_the_real_line_now_in_the_diff` fails.
- PC-2. Delete the `OutdatedLineIsProxyHost` call in `ReviewThreadSync.Apply`, leaving the helper in place. `An_outdated_proxy_host_line_does_not_confirm_a_persons_fixed` fails because a bot Fixed event appears.
- PC-3. Publish does not call `ReplyToThreadAsync` for the note. `A_later_diff_containing_the_real_anchor_replies_on_the_proxy_thread` fails.
- PC-4. Change the `ProxyAnchor` initializer from `"off"` to `"same-file"`. `A_major_outside_the_diff_is_posted_in_full_in_the_summary` fails because the comment list is no longer empty. This control is outside the table because this slice must not edit the initializer.

### Checkpoints

Closed list. One build per producing row. CP-2 and CP-4 reuse CP-1 because all three are `After` S1 and the same project. CP-6 reuses CP-5 because both are `After` S2. CP-3 and CP-7 are the other project, so each has its own directory. `Min` is the TUnit executed-result floor. Failed tests count as executed. `EstimatedMinutes` is wall-clock. Counts: `ReviewProxyAnchorTests` 8+4 and `ReviewThreadRulesTests` 10+3, no `[Arguments]`, so CP-5 is 25. `AppDbContextModelTests` is 21+1, so CP-7 is 22. Recount both if those classes changed before freezing the filters.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2184-red/` | red-anchor | `/*/*/ReviewProxyAnchorTests/(Host_anchor_json_round_trips_path_line_and_rule*)\|(A_right_side_anchor_is_the_real_line_now_in_the_diff*)` | D-1, D-2 | 2 failed, 0 passed; exit 1 | 2 | 8 | false |
| CP-2 | S1 | `CP-1` | red-host-fixed | `/*/*/ReviewThreadRulesTests/(An_outdated_proxy_host_line_does_not_confirm_a_persons_fixed*)\|(A_missing_thread_line_on_a_stored_host_does_not_confirm*)` | D-4 | 2 failed, 0 passed; exit 1 | 2 | 4 | false |
| CP-3 | S1 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2184-model-red/` | red-column | `/*/Antiphon.Tests.Migrations/AppDbContextModelTests/Review_finding_host_anchor_is_nullable_jsonb` | D-1 | 1 failed, 0 passed; exit 1 | 1 | 8 | false |
| CP-4 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2184-red-rw-cp-4/` | red-e2e | `/*/*/ReviewEndToEndApiTests/A_later_diff_containing_the_real_anchor_replies_on_the_proxy_thread` | D-3 | 1 failed, 0 passed; exit 1; the missing reply text | 1 | 12 | true |
| CP-5 | S2 | `tests/Antiphon.Tests -> bin-c2184-green/` | green-unit | `/*/*/(ReviewProxyAnchorTests*)\|(ReviewThreadRulesTests*)/*` | D-1, D-2, D-4 | 25 passed, 0 failed | 25 | 8 | false |
| CP-6 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2184-green-rw-cp-6/` | green-e2e | `/*/*/ReviewEndToEndApiTests/(A_later_diff_containing_the_real_anchor_replies_on_the_proxy_thread*)|(A_second_round_keeps_the_proxy_thread_and_does_not_reuse_its_line*)` | D-3 | 2 passed, 0 failed | 2 | 12 | true |
| CP-7 | S2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2184-model/` | green-model | `/*/Antiphon.Tests.Migrations/AppDbContextModelTests/*` | D-1 | 22 passed, 0 failed | 22 | 8 | false |

## Performance budget

No p95 was measured for these methods on this dispatch. The cited sample is `docs/investigations/2026-11-30-dev-loop-speed.md`: a one-line `Antiphon.Tests` edit compiled in 217 seconds, and 176 seconds with analyzers off, on that investigation's desktop, not this runner. Checkpoint builds turn analyzers off. EstimatedMinutes 8 on a producing `Antiphon.Tests` or Persistence row is about twice that 217-second sample, rounded up. It is provisional until CP-1 records a receipt. CP-2's 4 minutes is host start on a reused build. The unit methods construct records and call pure helpers. They start no process.

CP-4 and CP-6 are 12 minutes of execution on a reused build. That figure is a judgment from the sibling two-round proxy test: one class-scoped Postgres factory, one TestServer, and two workflow rounds. It is not a measurement. `3 * 12 = 36`, under the 45-minute importer advisory. Derived row ceilings are `max(15, 3 * EstimatedMinutes)`: 24, 15, 24, 36, 24, 36, and 24 minutes. Do not set `totalTimeoutMinutes`.

The e2e uses the existing factory: one web host, one Postgres, one scripted code host. Do not shell out per test. Shared setup is `SharedType` per class, so CP-6 starts the factory once for its two methods. CP-4 starts it once for its one method. Unit rows have no shared fixture.

Phases are build and test. Record the checkpoint TRX, phase lines, and slot lines under the row's results root. Slot wait and `BUILD SLOT` stay outside `EstimatedMinutes`.

Sequential sums: S1 first invocation 8+4+12 = 24, S1 second invocation 8, S2 first invocation 8+12 = 20, S2 second invocation 8. The table sum is 60. No row is over 30 minutes. A receipt over 30 minutes is a Debug task for that row. Do not raise the column to hide it.

`checkpoints: docs/superpowers/plans/2026-12-12-card-2184-proxy-anchor-slice-plan.md@<full plan commit sha> section "### Checkpoints"`.
