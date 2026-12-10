# CARD-2185 shipped-range check selection

Base `8682a5129e4af9c3f72847bf07b6458f398c0d34` (`fix(CARD-2241): launch grok reviews with permission-mode dontAsk`). Investigation `de35fbda0792df079ebd0567eaaa6d342d0e122c` on `origin/feat/card-task-7a156b88` (`docs/investigations/2026-12-10-card-2185-image-version-bump-shipped-range.md`). GitHub #95 is still open. Configured YAML bumps already resolve through `RefTemplate` into the pack and the packs summary (`057b95b8a1055debf54cac208ad26f83025df217` and the follow-ups through `3e83d8bf52f9a04f958ef8701076f7b78e0cb363`, all ancestors of this base).

This plan is the first remaining slice only. One pure projection, one simple-edge gate, and one shared resolve. No new workflow node, no schema, no route, no client bundle, no new `ICodeHost` method.

`GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this runner (connection refused on port 17202). The checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

No session waits for input, so the parking release question does not apply (CARD-1083).

The change stays inside `server/Application/Review`. It does not add a project or a dependency, and it does not cross a layer boundary.

## Decisions

D-1. The resolved ranges are collected once, on the walk, and pack build reuses that collection.

`ReviewWalk.TemplateBumpRangesAsync` (`ReviewWalk.cs:664-671`) already memoizes `_templateBumpRanges` for the `bump.source_range()` template slot. `ReviewSelectionSteps.ShippedRangesAsync` (`ReviewSelectionSteps.cs:705-717`) detects and resolves again. A walk is one iteration (`ReviewWorkflowExecutor.cs:230`).

`ShippedRangesAsync` becomes `return walk.TemplateBumpRangesAsync(ct)`. `TemplateBumpsAsync` (`ReviewWalk.cs:653-661`) detects from `ListChangedFilesAsync(Binding.Target, WholeRange)`, the same `WholeRange` packs use today (`SinceSha` null). It stops calling `WholeFilesAsync`. `WholeFilesAsync` (`ReviewWalk.cs:782-784`) sets `SinceSha` to the base, and `GitHubCodeHost.ListChangedFilesAsync` (`GitHubCodeHost.cs:207-235`) then uses the compare API (at most 300 files) instead of `pulls/{n}/files`. Packs must keep the PR file list. The template slots `bump.detected()` and `bump.source_range()` (`ReviewStateTemplate.cs:192-195`) then see that same list. No test pins the old compare list.

Callers:

- `SimpleChangeAsync` calls `TemplateBumpRangesAsync` only after `ReviewSimpleChange.Evaluate` has already returned simple (after `ReviewIntakeSteps.cs:237`).
- `SelectChecksAsync` calls it before the language set and the trigger loop (`ReviewSelectionSteps.cs:123-144`).
- `BuildPacksAsync` keeps calling `ShippedRangesAsync` (`ReviewSelectionSteps.cs:415`), which is now the cache.

The first caller fills the cache. A repo with no simple-change rules returns at `ReviewIntakeSteps.cs:197-198` without resolving; select fills the cache and packs reuse it. A convention finding returns at `ReviewIntakeSteps.cs:204-210` the same way.

Rejected: a second cache beside `_templateBumpRanges`. Select and packs could then disagree, and a PR would pay two compares and two diffs. Rejected: moving pack detection onto `WholeFilesAsync`. That swaps the landed pack file list for the 300-file compare list. Rejected: a new workflow node before `simple-change`. CARD-2280 already inserts `regex-checks` on that edge, and the gate is one predicate on data the walk already resolves.

D-2. The cap stays five resolved bumps. There is no new path cap.

`ReviewShippedChanges.MaxResolvedBumps` (`ReviewShippedChanges.cs:77`) stays 5. An over-cap range (`ShippedRange.OverCap`, `Comparison` null) contributes no paths and does not refuse the simple edge. The section's `Take(100)` (`ReviewShippedChanges.cs:150`) stays a display cap. Selection uses every file on a resolved comparison, including a migration past the hundredth displayed line.

Rejected: raising the cap. Each resolved bump is still a compare plus a diff, and the pack text budget is unchanged. Rejected: feeding selection only the 100 displayed paths. The display orders schema files first, then stops; a later migration would not select SEED-0003.

D-3. A migration or schema path is `ReviewShippedChanges.IsSchemaOrMigration` (`ReviewShippedChanges.cs:186-189`).

The predicate stays: a `/migrations/` segment, a `.sql` suffix, a `.proto` suffix, or a path containing `schema`, all ordinal-ignore-case. `NormalReason` uses it. SEED-0003 is not edited. Its globs stay `**/Migrations/**`, `**/migrations/**`, and `**/*.sql` (`SEED-0003.md:8`).

Selection adds every changed path from a resolved comparison, not only predicate hits. `Trigger` is unchanged (`ReviewSelectionSteps.cs:735-755`). SEED-0003 becomes a candidate when one of those paths matches its globs. A `.proto` file and a path that only contains `schema` refuse the simple edge and do not select SEED-0003 unless a glob also matches or categorise later tags `persistent-data`.

Rejected: widening SEED-0003's globs to `.proto` and `*schema*`. That would select SEED-0003 for an ordinary PR that is not a shipped bump. Rejected: adding only predicate hits to the file list. A `.cs` file in the source repo would then not match a `**/*.cs` glob such as SEED-0002 (`SEED-0002.md:8`).

D-4. An unresolved range leaves selection and the simple edge as they are today. The packs summary line already says so, and this slice does not change that line.

A range with `Failure` set, `Comparison` null, or `OverCap` contributes no paths and does not refuse simple. `Notes` (`ReviewShippedChanges.cs:179-184`) stays the packs summary: `source range not resolved (<failure>)` on `ShippedRange.Note`, and `N more bumps not resolved (over the cap of 5 per PR)` for the over-cap count. When the rules match and no resolved range has a predicate hit, the outcome stays `simple`, packs do not run, and that line is absent, which is today's simple path. When the run does reach packs, the line is still appended at `ReviewSelectionSteps.cs:511`.

A mix is per range. One resolved comparison with a migration refuses simple and feeds that comparison's paths. A sibling unresolved bump adds nothing and does not, by itself, refuse simple. Its note is on the packs summary because the normal path runs.

Rejected: treating an unresolved bump as not simple. The brief keeps today's behaviour for that case. The owner's 2026-11-30 note on #95 wanted a bump to be simple only when the resolved range shows nothing risky; an unread range is not that proof, and this slice does not fail closed on it.

D-5. File conventions stay in front of this gate and keep their sentence. This slice does not run them on the source repo.

`simple-change` already returns normal when the conventions output has findings (`ReviewIntakeSteps.cs:204-210`), before rules are evaluated. That block is not edited. The shipped gate runs only after the rules have returned simple, so a convention finding is still `file conventions` and the three-title sentence. The normal review then reaches select, which adds the range paths. `FileConventions` keeps reading the deployment PR. A migration that exists only in the source repo is not a convention finding.

Rejected: folding the shipped predicate into the conventions block. CARD-2280 replaces those lines with `DeterministicNormalReason`, and a convention finding would start reporting the shipped sentence. `ReviewEndToEndApiTests.FileConventions` pins the current sentence.

D-6. `pr-review.yaml:50` stays `simple-change[simple] -> needs-human-approval`. This slice does not edit the graph.

The edge is not taken when the node outcome is `normal`. `SimpleChangeAsync` returns `NodeResult.Ok("normal", ...)` with `SimpleChangeOutput.Broken` set to `shipped range`, and the summary is the `NormalReason` sentence plus the existing policy suffix. The matching rule ids and files stay on the verdict (`verdict with { Simple = false, Broken = "shipped range" }`). The success status `Simple change (...): no model review` is set only on the `simple` return (`ReviewIntakeSteps.cs:242`).

Rejected: deleting or retargeting the edge. A bump whose resolved range has no predicate hit, and a bump whose range did not resolve, still use it.

D-7. The trigger diff stays the deployment PR diff. Languages are recomputed from the union.

`SelectChecksAsync` keeps `diff` from `walk.DiffAsync(scope, ct)` (`ReviewSelectionSteps.cs:118`) and passes it to `Trigger`. Symbol triggers (SEED-0004, SEED-0005) do not see the shipped diff. The shipped diff stays in the pack section. The language set at `ReviewSelectionSteps.cs:123-124` is built from `FilesForSelection`'s result, so a `.cs` path adds `csharp` for a check that triggers on language. SEED-0002 matches `**/*.cs` by glob before language matters.

`FilesForSelection` appends resolved comparison files after the PR files and drops a path already present (`StringComparer.Ordinal`). The PR file object wins, so `Trigger`'s `FirstOrDefault` still names the PR path when both sides share it. Paths are not prefixed with the source repo: a prefix would stop `**/migrations/**` from matching.

Rejected: concatenating shipped diffs into `Trigger`'s diff argument. That selects symbol checks from another repo's diff and grows the applies prompt. The reviewer already sees that diff in the pack.

## Ground truth

| What this slice assumes | What the code does on `8682a5129` |
|---|---|
| Selection can see the shipped range | `SelectChecksAsync` builds languages and calls `Trigger` from `scope.Files` and the PR diff only (`ReviewSelectionSteps.cs:117-144`). The range is appended later, inside packs (`ReviewSelectionSteps.cs:414-418`). |
| One resolve feeds select and packs | `TemplateBumpRangesAsync` caches a resolve for template slots (`ReviewWalk.cs:664-671`) from `WholeFilesAsync` (compare API when `SinceSha` is set). `ShippedRangesAsync` resolves again from `WholeRange` (PR files when the target has a PR number). |
| A migration in the range selects SEED-0003 | SEED-0003 matches its globs or the `persistent-data` tag (`SEED-0003.md:8`). The shipped e2e already puts `src/Orders/Migrations/20261101_AddOutbox.cs` on the comparison (`ReviewEndToEndApiTests.ShippedChanges.cs:36-40`) and answers `applies_seed_0003` at 0.05 (`ReviewEndToEndApiTests.cs:369`), under `SelectThreshold` 0.5 (`ReviewPolicySettings.cs:88`). That answer is not a candidate today, because the PR file is `values.yaml`. |
| A `.cs` file in the range selects SEED-0002's glob | SEED-0002's globs include `**/*.cs` (`SEED-0002.md:8`). The same e2e comparison includes `src/Orders/Publisher.cs`, and `Applies` answers `applies_seed_0002` at 0.1 in that test. Below 0.5, so it is not selected. |
| Simple-change ignores the range | `SimpleChangeAsync` (`ReviewIntakeSteps.cs:193-249`) can return `simple` without reading `ShippedSources`. The default edge is `pr-review.yaml:50`. Docs tell operators to keep shipped keys out of simple-change rules (`getting-started.md:2465-2469`). |
| The predicate exists | `IsSchemaOrMigration` orders pack lines. It is not an input to select or simple-change. |
| The incident ran categorise and select | CARD-2185 Seen: one tag line, categorise said infra / persistent-data, select picked 2 of 35, and the range's two migrations were not inputs. This slice adds those paths on that normal path. The simple-edge gate is the separate case where rules would skip categorise and select. |
| Unresolved is already a packs line | `ShippedRange.Note` and `Notes` (`ReviewShippedChanges.cs:19-21`, `179-184`). |

## Exact behaviour

Deployment PR files: `tenants/orders/prod/values.yaml` only. Resolved comparison files, in order: `src/Orders/Publisher.cs`, `src/Orders/Migrations/20261101_AddOutbox.cs`. No categorise tags. Empty symbol diff.

`FilesForSelection` returns the values file, then `Publisher.cs`, then the migration. `Trigger` on a check with SEED-0003's globs and an empty tag set returns `glob matched src/Orders/Migrations/20261101_AddOutbox.cs`. `Trigger` on a check with glob `**/*.cs` returns `glob matched src/Orders/Publisher.cs`. `NormalReason` returns `shipped range contains a migration or schema path (src/Orders/Migrations/20261101_AddOutbox.cs): the normal review`. The simple-change outcome is `normal`, `Broken` is `shipped range`, and the edge at `pr-review.yaml:50` is not taken.

The same PR with only `Publisher.cs` on the comparison: that path is in the selection list, SEED-0003's trigger is null, `NormalReason` is null, and a matching simple-change rule still returns `simple`.

The same PR with `Failure` `Not Found`, or with `OverCap` and no comparison: the selection list is the values file only, `NormalReason` is null, and a matching rule still returns `simple`. `Notes` for the unresolved range still contains `source range not resolved (Not Found)`. `Notes` for one over-cap range still ends with `1 more bumps not resolved (over the cap of 5 per PR)`.

`db/migrate.sql` matches SEED-0003 and refuses simple. `proto/orders.proto` and `src/Orders/schema/User.cs` refuse simple and do not match SEED-0003's globs. A path that is already on the PR is not duplicated; the PR file object is the one `Trigger` sees.

No `ShippedSources`, `CanReadFiles` false, or zero bumps: the cache is an empty list, selection files stay the PR files, and simple-change is unchanged.

## Serialisation with CARD-2280

CARD-2280's plan is `docs/superpowers/plans/2026-12-10-card-2280-kind-regex-plan.md` at `076e387756` on `origin/feat/card-task-aa12e774`. It inserts node `regex-checks` (`run: RegexChecks`) on `fix-verify -> conventions -> regex-checks -> simple-change`, and it rewrites the conventions return in `SimpleChangeAsync`.

Shared files and methods:

| File | Method or site | CARD-2280 | This slice | Order after both have landed |
|---|---|---|---|---|
| `server/Application/Review/Execution/ReviewIntakeSteps.cs` | `SimpleChangeAsync` | Replaces `ReviewIntakeSteps.cs:204-210` with `DeterministicNormalReason` (conventions win, then regex). | Inserts the shipped gate after `if (!verdict.Simple) return` (`ReviewIntakeSteps.cs:237-239`), before the `simple` success return. Does not edit lines 204-210. | No rules, then open findings, then `DeterministicNormalReason`, then rule evaluation, then `NormalReason`. |
| `server/Application/Review/Execution/ReviewSelectionSteps.cs` | `SelectChecksAsync` | Inserts `EvaluatedInCode` at the top of the foreach (`ReviewSelectionSteps.cs:132`). | Builds `FilesForSelection` before the loop and passes that list to the language query and to `Trigger` (`ReviewSelectionSteps.cs:123-124` and the `scope.Files` argument at line 141). Does not add a skip inside the loop. | File union first. Inside the loop, the regex skip runs, then the bar, then `Trigger` on the union. |
| `server/Application/Review/Workflows/pr-review.yaml` | intake edge and `simple-change[simple]` | Inserts `regex-checks` before `simple-change`. Leaves line 50's edge text. | Does not edit this file. The edge is skipped because the outcome is `normal`. | `regex-checks` still sits before `simple-change`. Line 50 still routes outcome `simple`. |
| `docs/features/012-review-engine/getting-started.md` | different regions | Replaces the unbuilt `kind: regex` sentence near line 2321 and the field list near 2602-2615. | Replaces the shipped paragraph at 2465-2469. | Either order. The regions do not overlap. |

Also edited by CARD-2280 and not by this slice: `docs/features/012-review-engine/examples/pr-review-with-overview.yaml`, `ReviewWorkflowSteps.cs` (the conventions registration), `ReviewReviewSteps` collate and verify, `ReviewCheck`, `ReviewCheckParser`, `ReviewCheckCatalogue`, and `NeedsHumanApproval` in `ReviewDecideSteps`. This slice does not edit them.

Either card can land first. This slice must not rewrite the conventions block or the inside of the select foreach beyond the file argument. CARD-2280 must not edit `FilesForSelection`, `NormalReason`, `TemplateBumpsAsync`, or the rule-verdict return.

## Out of scope

Later slices, named here and not designed:

- OCI label resolver (`org.opencontainers.image.revision`).
- CI build lookup resolver.
- A release-notes link in the PR body.
- Non-YAML bump detection (`*.csproj`, lock files, submodule gitlinks) and delta-step detection. Bumps stay resolved when simple-change, select, or packs ask, not inside `DeltaAsync`.
- A commit list in the pack section (`ListCommitsAsync`). `CodeHostComparison` still has counts and files.
- Deployment-specific checks: rollback, config keys added or removed, other services pinned to the same build, deployment strategy, soak. `IsSchemaOrMigration` stays a predicate, not a new seed.

## Slices

S1. Red witness. Add `tests/Antiphon.Tests/Review/ReviewShippedRangeSelectionTests.cs`, `[Category("Unit")]`, namespace `Antiphon.Tests.Review`, with the two methods below. Add the two stubs. Do not edit `SelectChecksAsync`, `SimpleChangeAsync`, or `TemplateBumpsAsync` in this commit. The existing shipped tests stay green.

```csharp
internal static IReadOnlyList<CodeHostChangedFile> FilesForSelection(
    IReadOnlyList<CodeHostChangedFile> pullRequestFiles,
    IReadOnlyList<ShippedRange> ranges) =>
    ranges.Count < 0 ? [] : pullRequestFiles;

internal static string? NormalReason(IReadOnlyList<ShippedRange> ranges) =>
    ranges.Count < 0 ? "" : null;
```

`FilesForSelection` lives on `ReviewSelectionSteps`. `NormalReason` lives on `ReviewShippedChanges`. The `Count < 0` arm is how the stub names its parameter under warnings-as-errors. It is current behaviour: range files are ignored, and nothing refuses simple.

`A_resolved_migration_path_is_a_seed_0003_trigger` builds the values file plus a resolved comparison of `src/Orders/Publisher.cs` and `src/Orders/Migrations/20261101_AddOutbox.cs`, calls `FilesForSelection`, then `Trigger` with SEED-0003's globs, an empty language set, an empty tag set, and an empty diff. The check is a `ReviewCheck` from the positional constructor (`ReviewCheck.cs:24-37`); `Trigger` reads `Triggers` only.

The failing assertion, on the stub, is:

```csharp
reason.ShouldBe("glob matched src/Orders/Migrations/20261101_AddOutbox.cs");
```

`Trigger` returns null, and Shouldly fails `ShouldBe` on that null. The same method then asserts that a comparison of only `Publisher.cs` is present in `FilesForSelection` and that SEED-0003's trigger on that list is null. The stub fails at the `ShouldBe` above, so the second assertion is not reached until the first passes. A passing CP-1 is a stub.

`A_resolved_migration_path_refuses_the_simple_edge` calls `NormalReason` on that same migration range. The failing assertion is:

```csharp
ReviewShippedChanges.NormalReason(ranges).ShouldBe(
    "shipped range contains a migration or schema path (src/Orders/Migrations/20261101_AddOutbox.cs): the normal review");
```

The stub returns null. Shouldly fails `ShouldBe` on that null.

S2. Replace both stubs. `FilesForSelection` appends resolved files as D-3 and D-7. `NormalReason` returns the sentence for the first predicate hit and null otherwise, skipping `Failure`, null `Comparison`, and `OverCap` (D-4). Wire the three callers (D-1, D-5, D-6, D-7). Replace `getting-started.md:2465-2469`: a resolved migration or schema path takes the normal review and the range's paths enter check selection; an unresolved range does not; the packs summary line is unchanged; OCI, CI, release-notes, non-YAML detection, the commit list, and deployment checks are still not built. Delete the advice to keep `ShippedSources` keys out of simple-change rules, and delete "a separate check catalogue selection for the range" from the not-built list.

Add these seven methods to the same class, still with no `[Arguments]` rows:

3. `An_unresolved_range_adds_no_path_and_keeps_simple` — `Failure` `Not Found`, selection files are the values file only, `NormalReason` is null, `Notes` contains `source range not resolved (Not Found)`.
4. `An_over_cap_bump_adds_no_path_and_keeps_simple` — `OverCap` true, `Comparison` null, selection files are the values file only, `NormalReason` is null, `Notes` contains `1 more bumps not resolved (over the cap of 5 per PR)`.
5. `A_proto_path_refuses_simple_without_selecting_SEED_0003` — `proto/orders.proto` makes `NormalReason` name that path, and SEED-0003's trigger is null.
6. `A_schema_substring_refuses_simple_without_selecting_SEED_0003` — `src/Orders/schema/User.cs` does the same.
7. `A_sql_path_selects_SEED_0003_and_refuses_simple` — `db/migrate.sql` matches the glob and refuses simple.
8. `A_repeated_path_stays_the_pull_request_file` — the PR file and the comparison file share `src/Orders/Publisher.cs` with different statuses; the list has one entry and it is the PR file.
9. `No_ranges_leave_the_pull_request_files` — an empty range list returns the PR files and `NormalReason` is null.

Commit green. `ReviewShippedChangesTests` is not edited. Its seven methods stay green and are in CP-3 because `ReviewShippedChanges.cs` gains `NormalReason`.

## Checkpoints

Code runs CP-1 and CP-2 on the S1 commit and CP-3 on the S2 commit, each through the checkpoint tool in this worktree with `--expected-source-sha` set to that commit. Lane is Unit. One isolated build per build cell, one filter per row. CP-2 reuses CP-1 because both rows are After S1. The closed importer table is the only `### Checkpoints` heading, under Verification design. This roster is the slice intent.

### Slice roster

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2185-red/` | red-select | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_is_a_seed_0003_trigger` | D-3 red witness | 1 failed, 0 passed | 1 | 8 |
| CP-2 | S1 | `CP-1 (-NoBuild)` | red-simple | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_refuses_the_simple_edge` | D-3 D-4 red witness | 1 failed, 0 passed | 1 | 4 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2185-green/` | green | `/*/*/(ReviewShippedRangeSelectionTests*)\|(ReviewShippedChangesTests*)/*` | D-1 through D-7 | 16 passed, 0 failed | 16 | 10 |

CP-1 is red only while `FilesForSelection` ignores range files. CP-2 is red only while `NormalReason` returns null. CP-3's 16 is 9 methods on `ReviewShippedRangeSelectionTests` plus 7 on `ReviewShippedChangesTests`. Neither class uses `[Arguments]`. The CP-3 operands are parenthesized and each ends with `*`. `ReviewShippedChangesTests*` does not select `ReviewShippedRangeSelectionTests`: the only class with the `ReviewShippedChangesTests` prefix on this base is `ReviewShippedChangesTests` itself. A pipe inside the table cell is escaped as the checkpoint importer requires.

### Slice cost

Ordinary Code floor is 8 + 4 + 10 = 22 minutes. The closed cost is under Verification design. The slice roster's Covers cells name decisions. The closed table's Covers cells are the V/R ids.

## Performance budget

Selection is the CP-3 filter: two Unit classes, one project `tests/Antiphon.Tests`, no sibling project, no AppHost, no container, no migration, no network, no process spawn. Each new test builds records and calls `FilesForSelection`, `NormalReason`, `Trigger`, and `Notes`. There is no per-test setup owner and no shared fixture. Data preparation, host startup, snapshot restore and teardown beyond the test host do not apply. No new `[Timeout]`. No `ParallelLimiter`.

The row cost is the `tests/Antiphon.Tests` compile. This dispatch did not remeasure it. The cited sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: 217 seconds after a one-line test edit on that investigation's desktop, 176 seconds with analyzers off, not a p95 of this host. Checkpoint inner-loop builds print analyzers off. Execution of these in-memory cases is treated as under a minute on top of the compile. EstimatedMinutes 8 on CP-1 is about twice that 217-second sample. EstimatedMinutes 4 on CP-2 is a no-build host start plus one method, above twice the unmeasured under-a-minute execution. EstimatedMinutes 10 on CP-3 is the same compile plus the 16 cases. Provisional until CP-1 records a receipt. Slot wait and BUILD SLOT time stay outside those minutes. The checkpoint importer's derived row timeout is `max(15, 3 * EstimatedMinutes)`: 24 minutes for CP-1, 15 minutes for CP-2, and 30 minutes for CP-3. That 3× is the importer default. The R5 budget remains 8, 4, and 10 minutes. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

Production cost this slice adds is on the would-be-simple path: `TemplateBumpRangesAsync` pays at most five compares and five diffs before it can return `simple`. A normal path already paid that inside packs; the cache moves it earlier and does not pay it twice. The projection assertions do not call the code host. Verification design adds in-process `ScriptedCodeHost` calls inside `No_ranges_leave_the_pull_request_files`. Those calls start no OS process. The row estimates stay 8, 4, and 10.

Record the checkpoint TRX, phase lines and slot lines under the row's results root. No external-call span. The new assertions compare trigger strings, path lists, and `Notes` substrings. They do not assert an `AppendLine` product.

## Existing tests affected

No migration, public DTO, route, operation label, remote script or statement budget. CARD-1782 has nothing to add for those kinds. Code runs `scripts/antiphon impacted-classes --range <base>..<tip>` once, read-only, and does not add a checkpoint row for it. That command is unlisted because it is a lookup, not a build or a test run.

`ReviewEndToEndApiTests.ShippedChanges` is Integration (`[Category("Integration")]` on the partial, shared Postgres factory). It is not a checkpoint row. Code does not edit it. `A_bump_puts_the_source_range_it_ships_in_every_pack_and_the_packs_summary` keeps reaching `MergeGate`: the new candidates are SEED-0003 (migration glob) and SEED-0002 (`**/*.cs` on `Publisher.cs`), and `Applies` already answers them at 0.05 and 0.1, both under 0.5, so neither is selected and SEED-0003's `requiresHuman` does not fire. The packs summary assertion and the `ShouldContain("diff")` source-read assertion stay true with one cached resolve. `A_code_host_that_reads_no_files_gives_no_shipped_section` stays on the empty cache. Do not remove the migration from that fixture to keep the test green.

`ReviewEndToEndApiTests.FileConventions` and `ReviewEndToEndApiTests.SimpleChange` are the same Integration host. This slice does not change the conventions sentence or the node list, so their tuples stay. They are not checkpoint rows.

Files this slice does not edit: `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs` (`RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`), `ReviewFixVerifier`, `ReviewThreadSync`, `pr-review.yaml`, and `ICodeHost.cs`.

## Verification design

Appended for TestDesign. Decisions D-1 through D-7, the slices, and the product out-of-scope list are unchanged. This section is the only verification design. The closed rows are the one `### Checkpoints` table below.

CARD-2280's Code lands first. Its plan commit is `1f378c305adf42ff0e3ed62bad840f555f7c1650` on `origin/feat/card-task-55d37e4e` (`docs(CARD-2280): add the kind regex verification design`). This slice's production edit, and every assertion that reaches `SimpleChangeAsync`, is written against that method after it has landed. The order is: no rules, then open findings, then `DeterministicNormalReason` (conventions win, then regex), then rule evaluation, then this shipped-range gate, then the simple success return. The gate is inserted after `if (!verdict.Simple) return`, which on that tree sits after `DeterministicNormalReason`. It is not written against the pre-2280 conventions block at `ReviewIntakeSteps.cs:204-210`. `SelectChecksAsync` still builds `FilesForSelection` before the loop. CARD-2280's `EvaluatedInCode` stays at the top of the loop. This slice does not add a skip inside the loop.

The nine methods stay nine `[Test]` methods on `ReviewShippedRangeSelectionTests`, with no `[Arguments]` rows. The negatives below are further assertions inside those methods. A tenth `[Test]` would move CP-3 off Min 16. S1 still adds only the two red methods and the two stubs. Methods 3 through 9, including the walk assertions, are S2.

### Inspection

| Bodies and fixture read | Boundary |
|---|---|
| `ReviewWalk.TemplateBumpsAsync` (`ReviewWalk.cs:653-661`) lists files through `WholeFilesAsync`. `WholeFilesAsync` (`:782-784`) passes `WholeRange` with `SinceSha` set to the base. `TemplateBumpRangesAsync` (`:664-671`) caches `_templateBumpRanges`. | Detection list. V-6, R-6. |
| `ReviewSelectionSteps.ShippedRangesAsync` (`ReviewSelectionSteps.cs:705-717`) lists `WholeRange` (`SinceSha` null) and resolves again. `SelectChecksAsync` (`:114-149`) builds languages and calls `Trigger` from `scope.Files` and the PR diff. `Trigger` (`:735-755`) returns the first glob match. | Selection. V-1, V-8, V-11, R-1, R-8, R-11. |
| `ReviewIntakeSteps.SimpleChangeAsync` (`ReviewIntakeSteps.cs:193-249`) can return `simple` without reading a shipped range. The pre-2280 conventions return is `:204-210`. | Simple edge, post-2280 order. V-12, V-13, V-14, R-12, R-13, R-14. |
| `ReviewShippedChanges.IsSchemaOrMigration` (`ReviewShippedChanges.cs:186-189`): a `/migrations/` segment, a `.sql` suffix, a `.proto` suffix, or a path containing `schema`, ordinal-ignore-case. `MaxResolvedBumps` is 5 (`:77`). `ResolveAsync` (`:90-96`) stops reading at the cap. `Notes` (`:179-184`). `Section` takes 100 displayed lines (`:150`). | Predicate, cap, display cap. V-2 through V-5, V-7 through V-10, V-15, R-2 through R-5, R-7 through R-10, R-15. |
| `GitHubCodeHost.ListChangedFilesAsync` (`GitHubCodeHost.cs:203-235`). `SinceSha` null and a PR number reads `pulls/{n}/files` page by page (`MaxPages` 30). `SinceSha` set, or no PR number, reads `compare/{from}...{head}`. `CodeHostRange.IsIncremental` is `SinceSha is not null` (`ICodeHost.cs:246-248`). `CompareAsync` (`GitHubCodeHost.cs:263-273`) documents that GitHub lists at most 300 files. This code does not truncate that array. | Which range detection passes. The 300-file cap is GitHub's compare listing. V-6. |
| `ReviewShippedChangesTests`, the whole class. Seven `[Test]` methods, no `[Arguments]`. `At_most_five_bumps_are_resolved_and_the_rest_are_listed` resolves seven bumps, counts five compares, and keeps the last two over cap. | Nearest fixture for the cap. V-5, R-5. Not edited. |
| `ReviewEndToEndApiTests.ShippedChanges`: `A_bump_puts_the_source_range_it_ships_in_every_pack_and_the_packs_summary` and `A_code_host_that_reads_no_files_gives_no_shipped_section`. Integration, shared Postgres. The comparison already contains `src/Orders/Publisher.cs` and `src/Orders/Migrations/20261101_AddOutbox.cs`. | Neighbour. Not a checkpoint row. Not edited. |
| `SEED-0003.md` triggers: `**/Migrations/**`, `**/migrations/**`, `**/*.sql`, plus tag `persistent-data`. `ReviewCheck` positional constructor (`ReviewCheck.cs:24-37`). `Trigger` reads `Triggers` only. | Glob oracle. V-1, V-8. |
| `GitHubCodeHostTests.Pull_request_and_paged_files_map_from_rest_with_the_token_and_enterprise_base_url` lists 102 files across two `pulls/42/files` pages. | Existing pagination proof. Not in CP-3. |
| `ReviewFileConventionsTests.CheckAsync` (`ReviewFileConventionsTests.cs:503-552`) builds the scripted walk: `ScriptedCodeHost`, `ReviewCodeHostSettings.ApplyDefaults`, `CodeHostRouter`, `ReviewPolicySettings`. `pr-review.yaml` node `conventions` runs `FileConventions`. | Walk wiring for V-6 and V-12 through V-14. |
| CARD-2280 plan at `1f378c305adf42ff0e3ed62bad840f555f7c1650`: `DeterministicNormalReason(ReviewerOutput? conventions, ReviewerOutput? regex)`. Conventions keep the sentence and the broken token `file conventions`. Regex-only uses the broken token `regex checks`. | Post-2280 order. V-13. |

`ReviewEndToEndApiTests.FileConventions` and `ReviewEndToEndApiTests.SimpleChange` were read as the plan's neighbours. They are not checkpoint rows.

### Delivery inventory

No queue, no session input, and no UserPrompt transcript. The new handoff is the walk's in-memory `_templateBumpRanges` cache.

Producer: the first of `SimpleChangeAsync`, `SelectChecksAsync`, or `BuildPacksAsync` that asks. Destination: `FilesForSelection` and `NormalReason` on that same walk, then the packs section through `ShippedRangesAsync`, which returns the cache. Persistence boundary: one field on the walk. A new walk resolves again. There is no durable product row and no replay.

Recovery cases for a queue do not apply. Busy, already-eligible, and enqueue-failure are declared inapplicable. A crash drops the field; the next walk fills it again.

Observable receipt is the value the tests read: the trigger string, the `NormalReason` sentence, `Notes`, the bump `TemplateBumpsAsync` returns, and the `SimpleChangeAsync` outcome. A packs summary line alone is not the selection receipt.

Substitute: `ScriptedCodeHost` stands in for GitHub. `pr.Files` is the non-incremental PR list (`SinceSha` null). `pr.Increments[base]` is the compare list (`SinceSha` set to the base), standing in for GitHub's 300-file compare cap. The tests do not call GitHub.

### Proves it works now

Classification of every row is Unit. No new `[Timeout]`. No `ParallelLimiter`. No session waits for input (CARD-1083).

- V-1: A resolved migration is a SEED-0003 trigger, and a `.cs` file beside it is selected without becoming that trigger. | Unit | `A_resolved_migration_path_is_a_seed_0003_trigger` | First assertion: `glob matched src/Orders/Migrations/20261101_AddOutbox.cs`. Then the publisher-only list contains `src/Orders/Publisher.cs`, SEED-0003's trigger on that list is null, and `NormalReason` on that list is null.
  Recipe: `FilesForSelection` then `Trigger` on a `ReviewCheck` whose globs are SEED-0003's three globs, with empty languages, tags, and diff. Variant: the migration comparison, then a comparison of only `Publisher.cs`. Case: PR file `tenants/orders/prod/values.yaml`, comparison order `Publisher.cs` then the migration. Oracle: exact trigger string, then null trigger and null `NormalReason`. Reachability: the two static methods, in process, zero child processes. Unfixed red at the first `ShouldBe`. `Trigger` returns null. A pass, a compile error, or a zero-test TRX is not that witness. CP-1.
- V-2: The first predicate hit refuses the simple edge, and a path that only contains the letters `migrations` does not. | Unit | `A_resolved_migration_path_refuses_the_simple_edge` | First assertion is the sentence `shipped range contains a migration or schema path (src/Orders/Migrations/20261101_AddOutbox.cs): the normal review`. Then `src/Orders/data-migrations/Note.cs` and `docs/how-migrations-work.md` each leave `NormalReason` null and SEED-0003's trigger null.
  Recipe: `NormalReason`, then `FilesForSelection` and `Trigger` for the two non-segment paths. Variant: a `/migrations/` segment, a directory named `data-migrations`, and a document whose name contains `migrations`. Case: one resolved comparison per call. Oracle: exact sentence, then null and null. Reachability: in process. The stub returns null, so CP-2 is red at the first `ShouldBe`. The non-segment assertions run once that `ShouldBe` passes. CP-2, then CP-3.
- V-3: An unresolved range leaves today's selection and the simple edge. | Unit | `An_unresolved_range_adds_no_path_and_keeps_simple` | Selection paths are the values file only. `NormalReason` is null. `Notes` contains `source range not resolved (Not Found)`.
  Recipe: `Failure` `Not Found`, `Comparison` null. Variant: none. Case: one sibling range, no resolved comparison. Oracle: path list, null, and the substring. Reachability: `FilesForSelection`, `NormalReason`, `Notes`. Classification: Unit. Green on S2. CP-3.
- V-4: An over-cap bump leaves today's selection and the simple edge. | Unit | `An_over_cap_bump_adds_no_path_and_keeps_simple` | `OverCap` true, `Comparison` null. Selection paths are the values file only. `NormalReason` is null. `Notes` contains `1 more bumps not resolved (over the cap of 5 per PR)`.
  Recipe: one over-cap range. Variant: none. Case: the sixth bump's shape, comparison absent. Oracle: path list, null, and the cap substring. Reachability: the same three methods. Green on S2. CP-3.
- V-5: Five bumps are resolved and the rest stay over cap. | Unit | `ReviewShippedChangesTests.At_most_five_bumps_are_resolved_and_the_rest_are_listed` | Seven ranges. Five compares. The first five have `Failure` null. The last two have `Comparison` null and a failure that contains `over the cap of 5`. The section names `1.0.6` and `1.0.7` and does not contain `src/1.0.6.cs`.
  Recipe: the existing method, not edited. Variant: seven scripted bumps. Case: one `[Test]`, one executed result. Oracle: compare count `ShouldBe(5)`. Reachability: `ResolveAsync` on `ScriptedCodeHost`, in process. CP-3.
- V-6: Detection reads the PR file list, which is the paginated `pulls/{n}/files` list, and not the compare list. | Unit | `No_ranges_leave_the_pull_request_files`, after the empty-list assertions | `pr.Files` contains `tenants/orders/prod/values.yaml`. `pr.Increments[base]` contains only `README.md` and omits the values file. `TemplateBumpsAsync` returns one bump of that values file, `1.2.100` to `1.2.150`.
  Recipe: the `CheckAsync` walk shape. `SinceSha` null returns `pr.Files`. `SinceSha` equal to the base returns the increment, which is what `WholeFilesAsync` asks for. Variant: the values file is past the stand-in for GitHub's 300-file compare cap. Case: `CanReadFiles` true, `ShippedSources` set, PR number set. Oracle: one bump whose file is the values path. Reachability: `TemplateBumpsAsync` to `ListChangedFilesAsync` to `DetectAsync`. Zero OS processes. Green on S2. CP-3. `GitHubCodeHostTests` already executes 102 paged PR files and is not added to this filter.
- V-7: A `.proto` path refuses simple and is not a SEED-0003 trigger. | Unit | `A_proto_path_refuses_simple_without_selecting_SEED_0003` | `NormalReason` names `proto/orders.proto`. SEED-0003's trigger is null.
  Recipe: one resolved comparison. Variant: none. Case: `proto/orders.proto`. Oracle: the sentence names that path, then the trigger is null. Green on S2. CP-3.
- V-8: A `.sql` path selects SEED-0003 and refuses simple. | Unit | `A_sql_path_selects_SEED_0003_and_refuses_simple` | Trigger is `glob matched db/migrate.sql`. `NormalReason` names `db/migrate.sql`.
  Recipe: glob assertion first, then `NormalReason`. Variant: none. Case: `db/migrate.sql`. Oracle: the exact glob string, then the sentence. Green on S2. CP-3.
- V-9: A path containing `schema` refuses simple and is not a SEED-0003 trigger. | Unit | `A_schema_substring_refuses_simple_without_selecting_SEED_0003` | `NormalReason` names `src/Orders/schema/User.cs`. The trigger is null.
  Recipe: `NormalReason` first. Variant: none. Case: `schema` is a substring, not a SEED-0003 glob. Oracle: the sentence, then null. Green on S2. CP-3.
- V-10: A path that is already on the PR stays the PR file object. | Unit | `A_repeated_path_stays_the_pull_request_file` | One entry. Its status is the PR status, `Modified`. The comparison's `Added` object is not the survivor.
  Recipe: `FilesForSelection` with the same path and two statuses. Variant: none. Case: `src/Orders/Publisher.cs`. Oracle: count 1 and `ReferenceEquals` the PR file. Green on S2. CP-3.
- V-11: An empty range list leaves the PR files, and selection is not stopped at the 100 displayed lines. | Unit | `No_ranges_leave_the_pull_request_files` for the empty list, and `A_resolved_migration_path_is_a_seed_0003_trigger` for the long comparison | Empty ranges: the returned list is the PR files and `NormalReason` is null. Long comparison: 100 `src/Orders/F{n}.cs` files and then the migration. The trigger names the migration.
  Recipe: empty list first in method 9. The 101-file comparison is the last assertion of method 1, after V-1's publisher-only assertions. Variant: none. Case: a migration past a 100-file display window. Oracle: path equality, null, and the glob string naming the migration. The long comparison runs on S2, once V-1's first `ShouldBe` passes. CP-3.
- V-12: After a simple verdict, a resolved migration takes the normal review. | Unit | `No_ranges_leave_the_pull_request_files` | Outcome `normal`. `SimpleChangeOutput.Simple` is false. `Broken` is `shipped range`. The summary contains the V-2 sentence.
  Recipe: `SimpleChangeAsync` on the scripted walk. Open findings empty. No conventions execution and no regex execution. One rule, the values-file image tag, and a tag change `1.2.100` to `1.2.150` that the rule allows. The source comparison contains the migration. Variant: none. Case: rules match, deterministic outputs are absent, the range is risky. Oracle: outcome, `Broken`, and the sentence. Reachability: post-2280 `SimpleChangeAsync` through `DeterministicNormalReason`, `Evaluate`, then `NormalReason`. Zero OS processes. Register `IOptions<ReviewSettings>` so a missing gate still returns `simple` rather than throwing from `SetStatusAsync`. Green on S2. CP-3.
- V-13: Conventions, and regex, win over the shipped gate. | Unit | the same method, two further walks | Conventions findings and a migration range: `Broken` is `file conventions`, the summary contains `file-convention findings`, and the summary does not contain `shipped range`. Regex findings only: `Broken` is `regex checks`, and the summary does not contain `shipped range`.
  Recipe: one execution on the node whose run is `FileConventions`, `OutputJson` a `ReviewerOutput` with one finding, and no regex execution. The other walk has one execution on the node whose run is `RegexChecks` and no conventions execution. Variant: conventions, then regex. Case: each walk also has the matching rule and the migration comparison. Oracle: the broken token. Reachability: `DeterministicNormalReason` before rules and before the gate. Green on S2. CP-3.
- V-14: A file the rules do not explain stays the rule result when a migration is also present. | Unit | the same method | PR files are the values file and `README.md`. `Broken` starts with `README.md:` and is not `shipped range`. The summary contains `Not a simple change: README.md:`.
  Recipe: the image-tag rule does not cover `README.md`. Variant: none. Case: rule failure and a resolved migration together. Oracle: the rule break, not the shipped sentence. Reachability: `Evaluate` before the gate. Green on S2. CP-3.
- V-15: No `ShippedSources`, and a host that cannot read files, leave an empty cache before any file list. | Unit | the same method, the last two walks, after the README walk | `ShippedSources` null, `CanReadFiles` true: `TemplateBumpsAsync` returns an empty list and `ChangedFileListings` for that PR is 0. `CanReadFiles` false, sources present: the same empty list and the same zero listings.
  Recipe: two walks, the early return in `TemplateBumpsAsync`. Variant: sources absent, then unreadable host. Case: the deployment PR still has a values file. Oracle: empty list and listing count 0. Reachability: the return before `ListChangedFilesAsync`. Green on S2. CP-3.

### Guards the regression

- R-1: Resolved comparison paths stay out of selection. V-1's first `ShouldBe`. PC-1.
- R-2: A `/migrations/` segment no longer refuses simple. V-2's first `ShouldBe`. PC-2.
- R-3: An unresolved range refuses simple or adds a path. V-3. PC-3.
- R-4: An over-cap bump refuses simple or adds a path. V-4. PC-4.
- R-5: A sixth bump is resolved. V-5's compare count. PC-5.
- R-6: Detection goes back to `WholeFilesAsync` and misses a bump that is only on the PR file list. V-6. PC-6.
- R-7: The letters `migrations` outside a `/migrations/` segment refuse simple. V-2's `data-migrations` assertion. PC-7.
- R-8: A `.sql` path no longer refuses simple. V-8's `NormalReason`. PC-8.
- R-9: A `schema` substring no longer refuses simple. V-9. PC-9.
- R-10: A `.proto` path no longer refuses simple. V-7. PC-10.
- R-11: A repeated path keeps both objects, or keeps the comparison object. V-10. PC-11.
- R-12: The simple success return is taken for a resolved migration. V-12. PC-12.
- R-13: The gate runs before `DeterministicNormalReason`, so a convention finding reports the shipped sentence. V-13. PC-13.
- R-14: The gate runs before rule evaluation, so an unexplained file reports the shipped sentence. V-14. PC-14.
- R-15: No sources, or an unreadable host, still lists files. V-15. PC-15.
- R-16: An ordinary `.cs` path refuses simple. V-1's publisher-only `NormalReason`. PC-16.
- R-17: An empty range list drops the PR files. V-11's empty-list equality. PC-17.
- R-18: Selection keeps only 100 comparison files, so a later migration is not a trigger. V-11's long comparison. PC-18.

### Guard inventory

| ID | Decision and guard | V/R | Control |
|---|---|---|---|
| G-1 | D-3, D-7. Resolved comparison paths enter selection. The migration matches SEED-0003. | V-1, R-1 | PC-1 |
| G-2 | D-3, D-6. A `/migrations/` segment refuses the simple edge. The sentence names that path. | V-2, R-2 | PC-2 |
| G-3 | D-4. `Failure` set and `Comparison` null add no path and leave `NormalReason` null. | V-3, R-3 | PC-3 |
| G-4 | D-2, D-4. `OverCap` with `Comparison` null adds no path and leaves `NormalReason` null. | V-4, R-4 | PC-4 |
| G-5 | D-2. `MaxResolvedBumps` stays 5. Bump six is not compared. | V-5, R-5 | PC-5 |
| G-6 | D-1. `TemplateBumpsAsync` lists `WholeRange` (`SinceSha` null, paginated PR files). It does not list the compare range (`SinceSha` set, at most 300 files on GitHub). | V-6, R-6 | PC-6 |
| G-7 | D-3. A path that contains `migrations` and is not a `/migrations/` segment does not refuse simple and does not select SEED-0003. | V-2, R-7 | PC-7 |
| G-8 | D-3. A `.sql` path selects SEED-0003 and refuses simple. | V-8, R-8 | PC-8 |
| G-9 | D-3. A path containing `schema` refuses simple and does not select SEED-0003. | V-9, R-9 | PC-9 |
| G-10 | D-3. A `.proto` path refuses simple and does not select SEED-0003. | V-7, R-10 | PC-10 |
| G-11 | D-7. A repeated path stays the PR file object. | V-10, R-11 | PC-11 |
| G-12 | D-5, D-6. After a simple verdict, `NormalReason` makes the outcome `normal` and `Broken` `shipped range`. | V-12, R-12 | PC-12 |
| G-13 | D-5. `DeterministicNormalReason` runs before the gate. A convention finding keeps `file conventions`. A regex finding keeps `regex checks`. | V-13, R-13 | PC-13 |
| G-14 | D-5. Rule evaluation runs before the gate. An unexplained file keeps the rule break. | V-14, R-14 | PC-14 |
| G-15 | D-1, D-4. No `ShippedSources`, or `CanReadFiles` false, returns an empty list before `ListChangedFilesAsync`. | V-15, R-15 | PC-15 |
| G-16 | D-3, D-4. A resolved `.cs` path that is not a predicate hit leaves `NormalReason` null. | V-1, R-16 | PC-16 |
| G-17 | D-4. An empty range list returns the PR files. | V-11, R-17 | PC-17 |
| G-18 | D-2. Selection uses every resolved file. The section's `Take(100)` stays a display cap. | V-11, R-18 | PC-18 |

guards=18, mapped=18, missing=0, duplicate PC maps=0.

The second `TemplateBumpRangesAsync` call on one walk is D-1's cache. It is not a separate guard. A second compare returns the same ranges. Review reads that `ShippedRangesAsync` returns `walk.TemplateBumpRangesAsync`.

### Positive controls

Code runs V-1 through V-15 and does not run these controls. SourceLanding Mutation runs them after land, one control at a time, on the landed tip. Each control is a baseline, one compiling edit, a red run, a restore, and a green run. Filter `/*/*/ClassName/ExactTestMethod`. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. Do not batch them.

These payloads are unbound: binding required after Code. Classification of every row is `higher-tier-required` with reason `binding-missing`.

Each control fails its named assertion. Earlier assertions in that method stay green.

`A_resolved_migration_path_is_a_seed_0003_trigger`: the migration glob, then the publisher-only trigger and `NormalReason`, then the 101-file trigger. `A_resolved_migration_path_refuses_the_simple_edge`: the migration sentence, then `src/Orders/data-migrations/Note.cs`, then `docs/how-migrations-work.md`. `A_sql_path_selects_SEED_0003_and_refuses_simple`: the glob string, then `NormalReason`. `No_ranges_leave_the_pull_request_files`: the empty list and null `NormalReason`, then the V-6 bump, then the V-12 outcome, then the conventions walk, then the regex walk, then the README walk, then the no-sources walk, then the unreadable-host walk.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | G-1. `FilesForSelection` returns `pullRequestFiles` and ignores `ranges`. | `A_resolved_migration_path_is_a_seed_0003_trigger`. The first `ShouldBe` receives null. |
| PC-2 | G-2. Remove the `("/" + path).Contains("/migrations/")` term from `IsSchemaOrMigration`. | `A_resolved_migration_path_refuses_the_simple_edge`. The sentence `ShouldBe` receives null. |
| PC-3 | G-3. When `Failure` is set, return the refusal sentence even though `Comparison` is null. | `An_unresolved_range_adds_no_path_and_keeps_simple`. The path assertion stays the values file. `NormalReason` is not null. |
| PC-4 | G-4. When `OverCap` is true, return a non-null reason before the null-comparison skip. | `An_over_cap_bump_adds_no_path_and_keeps_simple`. The path assertion stays the values file. `NormalReason` is not null. |
| PC-5 | G-5. Change `ranges.Count >= MaxResolvedBumps` to `ranges.Count > MaxResolvedBumps`, so the sixth bump is compared. | `At_most_five_bumps_are_resolved_and_the_rest_are_listed`. `ShouldBe(5)` on the compare count receives 6. The test is not edited. |
| PC-6 | G-6. `TemplateBumpsAsync` calls `WholeFilesAsync` again. | `No_ranges_leave_the_pull_request_files`. The empty-list assertions stay green. The bump assertion finds no bump. |
| PC-7 | G-7. `IsSchemaOrMigration` is also true when the path contains `migrations`, ordinal-ignore-case, with no `/migrations/` segment. | `A_resolved_migration_path_refuses_the_simple_edge`. The sentence `ShouldBe` stays green. `NormalReason` on `src/Orders/data-migrations/Note.cs` is not null. |
| PC-8 | G-8. Remove the `.sql` suffix term. | `A_sql_path_selects_SEED_0003_and_refuses_simple`. The glob string stays `glob matched db/migrate.sql`. `NormalReason` is null. |
| PC-9 | G-9. Remove the `schema` substring term. | `A_schema_substring_refuses_simple_without_selecting_SEED_0003`. `NormalReason` is null. |
| PC-10 | G-10. Remove the `.proto` suffix term. | `A_proto_path_refuses_simple_without_selecting_SEED_0003`. `NormalReason` is null. |
| PC-11 | G-11. Append the comparison file even when the path is already present. | `A_repeated_path_stays_the_pull_request_file`. The count is not 1, or the survivor is not the PR object. |
| PC-12 | G-12. Delete the shipped-range gate in `SimpleChangeAsync`. | `No_ranges_leave_the_pull_request_files`. The earlier assertions stay green. The outcome is `simple`. |
| PC-13 | G-13. Call the gate before `DeterministicNormalReason`. | The same method. V-12's outcome stays `normal`. The conventions walk's `Broken` is `shipped range`. |
| PC-14 | G-14. Call the gate after `DeterministicNormalReason` and before `Evaluate`. | The same method. V-12 and V-13 stay green. The README walk's `Broken` is `shipped range`. |
| PC-15 | G-15. Delete the early return for empty `ShippedSources` and `!CanReadFiles`. | The same method. V-6's bump is still found. The no-sources walk lists files or returns a bump. |
| PC-16 | G-16. `IsSchemaOrMigration` returns true for every path. | `A_resolved_migration_path_is_a_seed_0003_trigger`. The glob `ShouldBe` stays green. The publisher-only trigger stays null. `NormalReason` on the publisher-only range is not null. |
| PC-17 | G-17. When `ranges` is empty, return an empty file list. | `No_ranges_leave_the_pull_request_files`. The first assertion, the PR-file equality, fails. |
| PC-18 | G-18. `FilesForSelection` keeps only the first 100 comparison files. | `A_resolved_migration_path_is_a_seed_0003_trigger`. V-1's three assertions stay green. The 101-file trigger is null. |

| PC | Filter |
|---|---|
| PC-1, PC-16, PC-18 | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_is_a_seed_0003_trigger` |
| PC-2, PC-7 | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_refuses_the_simple_edge` |
| PC-3 | `/*/*/ReviewShippedRangeSelectionTests/An_unresolved_range_adds_no_path_and_keeps_simple` |
| PC-4 | `/*/*/ReviewShippedRangeSelectionTests/An_over_cap_bump_adds_no_path_and_keeps_simple` |
| PC-5 | `/*/*/ReviewShippedChangesTests/At_most_five_bumps_are_resolved_and_the_rest_are_listed` |
| PC-6, PC-12, PC-13, PC-14, PC-15, PC-17 | `/*/*/ReviewShippedRangeSelectionTests/No_ranges_leave_the_pull_request_files` |
| PC-8 | `/*/*/ReviewShippedRangeSelectionTests/A_sql_path_selects_SEED_0003_and_refuses_simple` |
| PC-9 | `/*/*/ReviewShippedRangeSelectionTests/A_schema_substring_refuses_simple_without_selecting_SEED_0003` |
| PC-10 | `/*/*/ReviewShippedRangeSelectionTests/A_proto_path_refuses_simple_without_selecting_SEED_0003` |
| PC-11 | `/*/*/ReviewShippedRangeSelectionTests/A_repeated_path_stays_the_pull_request_file` |

### Out of scope

The product exclusions under the plan's `## Out of scope` stay: OCI labels, CI build lookup, a release-notes link, non-YAML bump detection, delta-step detection, the commit list, and deployment-specific checks.

Verification exclusions on top of that list:

- `ReviewEndToEndApiTests` stays Integration and is not a checkpoint row. Code does not edit it and does not remove the migration from that fixture.
- `GitHubCodeHostTests` is not a checkpoint row. Pagination of `pulls/{n}/files` is already executed there. This slice pins which range `TemplateBumpsAsync` passes.
- A second compare on one walk has no control. The cache is the same result.
- SEED-0003's globs are not edited. A production change that widens them is outside this slice. The trigger-null assertions read the current globs.
- Symbol triggers stay on the deployment diff. The nine methods pass an empty diff and do not call `SelectChecksAsync`. Review reads that `SelectChecksAsync` still passes `walk.DiffAsync(scope)` and does not concatenate the shipped diff. That call site has no control in this pack.
- No session, queue, migration, public DTO, route, operation label, remote script, or statement budget.

### Existing tests affected

CARD-1782 categories: none. No migration, public DTO, route, operation label, remote script, or statement budget.

Classes this slice edits: `ReviewShippedRangeSelectionTests` (new, nine methods at S2, two of them at S1). `ReviewShippedChangesTests` is not edited. Its seven methods stay in CP-3 because `ReviewShippedChanges.cs` gains `NormalReason`.

Neighbours, not checkpoint rows and not edited: `ReviewEndToEndApiTests` (partials `ShippedChanges`, `FileConventions`, `SimpleChange`), `ReviewSimpleChangeTests`, `GitHubCodeHostTests`, `ReviewFileConventionsTests`.

`ReviewEndToEndApiTests.ShippedChanges` keeps reaching `MergeGate`. The new candidates are SEED-0003 and SEED-0002, and `Applies` already answers them at 0.05 and 0.1, both under 0.5, so neither is selected. The packs summary and the source-read assertion stay true with one cached resolve.

The closed rows are the one table below. CP-1 and CP-2 are the same S1 commit, so CP-2 reuses CP-1. A second bin for CP-2 would be a second build of the same project at the same commit, which import warns on. CP-3 is a later commit, so it has its own fresh bin. `Min` is the executed count. A failed test counts as executed. Head mode. Omit `--runner` and `--platform`. Start a row only when the one-minute load is below 16. The tool takes its own build slot. Do not wrap it in `build-slot`. Each building row uses a fresh `bin-c2185-*` directory ending in a forward slash. Direct builds stay on native `bin/` and `obj/`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2185-red/` | red-select | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_is_a_seed_0003_trigger` | V-1, R-1 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is `ShouldBe("glob matched src/Orders/Migrations/20261101_AddOutbox.cs")` and the actual value is null. A pass, a compile error, or zero tests is not this witness | 1 | 8 |
| CP-2 | S1 | `CP-1 (-NoBuild)` | red-simple | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_refuses_the_simple_edge` | V-2, R-2 | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1. The failure is the sentence `ShouldBe` and the actual value is null. The build CP-1 produced is reused. A test failure does not discard that output | 1 | 4 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2185-green/` | green | `/*/*/(ReviewShippedRangeSelectionTests*)\|(ReviewShippedChangesTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-9, V-10, V-11, V-12, V-13, V-14, V-15, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8, R-9, R-10, R-11, R-12, R-13, R-14, R-15, R-16, R-17, R-18 | 16 executed, 16 passed, 0 failed, 0 skipped, exit 0. 9 are `ReviewShippedRangeSelectionTests`. 7 are `ReviewShippedChangesTests`. Neither class has an `[Arguments]` row. Classification Unit | 16 | 10 |

`ReviewShippedChangesTests*` does not select `ReviewShippedRangeSelectionTests`. The only class with that prefix on this base is `ReviewShippedChangesTests`. Each OR operand is parenthesized and ends with `*`. A green CP-1 or CP-2 is a stub. A zero-test TRX is not a red witness. All three rows are Unit.

Code runs:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2185-shipped-range-selection-plan.md --after S1 --expected-source-sha <S1 sha>`

and the same command with `--after S2` and the S2 sha. The S1 invocation's exit is 1 because both red rows fail as specified. Exit 2, 3, or 4 is not that witness. Direct builds stay on native `bin/` and `obj/`. The paths above are the row outputs, each ending in a forward slash. Do not pass `--row-timeout` or `totalTimeoutMinutes`. The derived row ceilings are `max(15, 3 * EstimatedMinutes)`: 24, 15, and 30 minutes. The derived total allowance is `max(30, 2 * 22 + 10)` = 54 minutes. No `totalTimeoutOverrideReason`.

### Cost

- Ordinary V/R floor (Code) = 8 + 4 + 10 = **22 minutes estimated**. CP-1's bin is `bin-c2185-red/`. CP-2 reuses that bin with `--no-build`. CP-3's bin is `bin-c2185-green/`. S1's invocation is 12 minutes. S2's invocation is 10 minutes. Each invocation is under 30 minutes. Slot wait is outside the 22. These figures are the plan's provisional compile sample, not a measured p95 of this host: one cold `tests/Antiphon.Tests` compile in `docs/investigations/2026-11-30-dev-loop-speed.md` was 217 seconds after a one-line test edit, and checkpoint builds print analyzers off. Eight minutes is about twice that 217-second sample. Four minutes is a no-build host start plus one method, above twice an unmeasured sub-minute execution. Ten minutes is that compile plus the 16 results. The walk inside method 9 is in-process and does not move the compile-dominated estimate. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.
- PC floor (Mutation) = **148 minutes estimated**, unmeasured. Eighteen controls, thirty-six phases. The first phase uses the cold row estimate, 8 minutes. Each later phase is one incremental rebuild plus the one method, provisional 4 minutes. Floor: 8 + 35 × 4 = 148 minutes, plus slot wait. One lease per build. Filters are the ten method paths in the positive-control table.
- Total = build and setup inside those row estimates + V/R 22 minutes + PC red/restore/green 148 minutes = **170 minutes estimated** before slot wait. Code pays the 22. Mutation pays the 148. Code does not run the pack.
- Savings against a fresh bin for CP-2: 8 − 4 = 4 minutes of cold compile not repeated. Savings against a cold rebuild on each later PC phase: 8 − 4 = 4 minutes each, 35 × 4 = 140 minutes. That is arithmetic on the provisional estimates, not a measurement. The red commit runs one method per row (Min 1) instead of the 16-result green selection. The test-body saving is unmeasured and small beside the compile.
- R10, counted from the call sites, not measured. V-1 through V-5 and V-7 through V-11's projection assertions start zero processes. V-6 and V-12 through V-15 use `ScriptedCodeHost` in process: file lists, file reads, and source compares, and no git, dotnet, or GitHub child. The existing seven `ReviewShippedChangesTests` methods are the same in-process host. No per-test setup owner and no shared fixture. No assertion on command text. No pass/fail that depends on host speed. No missing seam or budget gap sends this back to Plan. The store stub is a test double for `IReviewWalkStore`, the same interface `ReviewWalkUnitTests` already stubs, and `TrackedOpenFindingsAsync` returns an empty list.

## Mutation pack

The closed pack is the positive-control table under Verification design. PC-1, PC-2, and PC-3 there are the three controls this section first stated, with PC-2 narrowed to the `/migrations/` term so the other predicate controls stay distinct. SourceLanding runs all eighteen after Review.

SourceLanding, after Review. Not part of the checkpoint table. The controls run one at a time, restored between them. Each red and each green is one method:

`dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewShippedRangeSelectionTests/<method>'`

through `scripts/antiphon build-slot` for a hand run, or the checkpoint row form when SourceLanding binds a receipt. A build or fixture error is not a positive-control red. The red is that one test failing. Restore the source before the green run. Do not batch them.

- **PC-1, range paths.** Make `FilesForSelection` return `pullRequestFiles` and ignore `ranges`. Red: `A_resolved_migration_path_is_a_seed_0003_trigger` fails because `ShouldBe` receives null. Restore. Green: the glob reason names the migration.
- **PC-2, simple edge.** Remove the `("/" + path).Contains("/migrations/")` term from `IsSchemaOrMigration`. Red: `A_resolved_migration_path_refuses_the_simple_edge` fails because the sentence `ShouldBe` receives null. Restore. Green: the sentence names the migration. Returning null from `NormalReason` is a wider edit and is not this control.
- **PC-3, unresolved stays simple.** Drop the `Failure` skip so a range with no comparison still returns the refusal sentence. Red: `An_unresolved_range_adds_no_path_and_keeps_simple` fails because `NormalReason` is not null. Restore. Green: `NormalReason` is null and `Notes` still contains `source range not resolved (Not Found)`.

## Restart and migration

Restart the server after land so the process loads `FilesForSelection`, `NormalReason`, and the `TemplateBumpsAsync` file list. No database migration. The embedded graph is unchanged, so `ReviewWorkflowService`'s lazy workflow does not gain a node. In-flight runs keep the walk they already started. The next walk uses the new methods.

## Risks

SEED-0002 becomes a candidate whenever a resolved range contains a `.cs` file, and any repo check with a matching glob or language does too. The applies threshold still decides selection. The shipped e2e answers those two seeds below the threshold.

`bump.detected()` on a GitHub PR now lists `pulls/{n}/files` instead of the compare API. That is the pack list, which is the list this slice standardises on. A PR whose compare listing and files listing disagree will detect the files listing.

An over-cap bump is not read. A migration that sits only on bump six does not refuse simple and does not select SEED-0003. The cap line is the record when packs run.
