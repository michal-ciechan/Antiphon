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

Code runs CP-1 and CP-2 on the S1 commit and CP-3 on the S2 commit, each through the checkpoint tool in this worktree with `--expected-source-sha` set to that commit. Lane is Unit. One isolated build per build cell, one filter per row. Test-design confirms this table. This dispatch does not fold test-design.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2185-red/` | red-select | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_is_a_seed_0003_trigger` | D-3 red witness | 1 failed, 0 passed | 1 | 8 |
| CP-2 | S1 | `CP-1` | red-simple | `/*/*/ReviewShippedRangeSelectionTests/A_resolved_migration_path_refuses_the_simple_edge` | D-3 D-4 red witness | 1 failed, 0 passed | 1 | 4 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2185-green/` | green | `/*/*/(ReviewShippedRangeSelectionTests*)\|(ReviewShippedChangesTests*)/*` | D-1 through D-7 | 16 passed, 0 failed | 16 | 10 |

CP-1 is red only while `FilesForSelection` ignores range files. CP-2 is red only while `NormalReason` returns null. CP-3's 16 is 9 methods on `ReviewShippedRangeSelectionTests` plus 7 on `ReviewShippedChangesTests`. Neither class uses `[Arguments]`. The CP-3 operands are parenthesized and each ends with `*`. `ReviewShippedChangesTests*` does not select `ReviewShippedRangeSelectionTests`: the only class with the `ReviewShippedChangesTests` prefix on this base is `ReviewShippedChangesTests` itself. A pipe inside the table cell is escaped as the checkpoint importer requires.

### Cost

Ordinary Code floor is 8 + 4 + 10 = 22 minutes.

## Performance budget

Selection is the CP-3 filter: two Unit classes, one project `tests/Antiphon.Tests`, no sibling project, no AppHost, no container, no migration, no network, no process spawn. Each new test builds records and calls `FilesForSelection`, `NormalReason`, `Trigger`, and `Notes`. There is no per-test setup owner and no shared fixture. Data preparation, host startup, snapshot restore and teardown beyond the test host do not apply. No new `[Timeout]`. No `ParallelLimiter`.

The row cost is the `tests/Antiphon.Tests` compile. This dispatch did not remeasure it. The cited sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: 217 seconds after a one-line test edit on that investigation's desktop, 176 seconds with analyzers off, not a p95 of this host. Checkpoint inner-loop builds print analyzers off. Execution of these in-memory cases is treated as under a minute on top of the compile. EstimatedMinutes 8 on CP-1 is about twice that 217-second sample. EstimatedMinutes 4 on CP-2 is a no-build host start plus one method, above twice the unmeasured under-a-minute execution. EstimatedMinutes 10 on CP-3 is the same compile plus the 16 cases. Provisional until CP-1 records a receipt. Slot wait and BUILD SLOT time stay outside those minutes. The checkpoint importer's derived row timeout is `max(15, 3 * EstimatedMinutes)`: 24 minutes for CP-1, 15 minutes for CP-2, and 30 minutes for CP-3. That 3× is the importer default. The R5 budget remains 8, 4, and 10 minutes. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

Production cost this slice adds is on the would-be-simple path: `TemplateBumpRangesAsync` pays at most five compares and five diffs before it can return `simple`. A normal path already paid that inside packs; the cache moves it earlier and does not pay it twice. The tests do not call the code host.

Record the checkpoint TRX, phase lines and slot lines under the row's results root. No external-call span. The new assertions compare trigger strings, path lists, and `Notes` substrings. They do not assert an `AppendLine` product.

## Existing tests affected

No migration, public DTO, route, operation label, remote script or statement budget. CARD-1782 has nothing to add for those kinds. Code runs `scripts/antiphon impacted-classes --range <base>..<tip>` once, read-only, and does not add a checkpoint row for it. That command is unlisted because it is a lookup, not a build or a test run.

`ReviewEndToEndApiTests.ShippedChanges` is Integration (`[Category("Integration")]` on the partial, shared Postgres factory). It is not a checkpoint row. Code does not edit it. `A_bump_puts_the_source_range_it_ships_in_every_pack_and_the_packs_summary` keeps reaching `MergeGate`: the new candidates are SEED-0003 (migration glob) and SEED-0002 (`**/*.cs` on `Publisher.cs`), and `Applies` already answers them at 0.05 and 0.1, both under 0.5, so neither is selected and SEED-0003's `requiresHuman` does not fire. The packs summary assertion and the `ShouldContain("diff")` source-read assertion stay true with one cached resolve. `A_code_host_that_reads_no_files_gives_no_shipped_section` stays on the empty cache. Do not remove the migration from that fixture to keep the test green.

`ReviewEndToEndApiTests.FileConventions` and `ReviewEndToEndApiTests.SimpleChange` are the same Integration host. This slice does not change the conventions sentence or the node list, so their tuples stay. They are not checkpoint rows.

Files this slice does not edit: `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs` (`RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`), `ReviewFixVerifier`, `ReviewThreadSync`, `pr-review.yaml`, and `ICodeHost.cs`.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. The three controls run one at a time, restored between them. Each red and each green is one method:

`dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewShippedRangeSelectionTests/<method>'`

through `scripts/antiphon build-slot` for a hand run, or the checkpoint row form when SourceLanding binds a receipt. A build or fixture error is not a positive-control red. The red is that one test failing. Restore the source before the green run. Do not batch them.

- **PC-1, range paths.** Make `FilesForSelection` return `pullRequestFiles` and ignore `ranges`. Red: `A_resolved_migration_path_is_a_seed_0003_trigger` fails because `ShouldBe` receives null. Restore. Green: the glob reason names the migration.
- **PC-2, simple edge.** Make `NormalReason` return null. Red: `A_resolved_migration_path_refuses_the_simple_edge` fails because `ShouldBe` receives null. Restore. Green: the sentence names the migration.
- **PC-3, unresolved stays simple.** Drop the `Failure` skip so a range with no comparison still returns the refusal sentence. Red: `An_unresolved_range_adds_no_path_and_keeps_simple` fails because `NormalReason` is not null. Restore. Green: `NormalReason` is null and `Notes` still contains `source range not resolved (Not Found)`.

## Restart and migration

Restart the server after land so the process loads `FilesForSelection`, `NormalReason`, and the `TemplateBumpsAsync` file list. No database migration. The embedded graph is unchanged, so `ReviewWorkflowService`'s lazy workflow does not gain a node. In-flight runs keep the walk they already started. The next walk uses the new methods.

## Risks

SEED-0002 becomes a candidate whenever a resolved range contains a `.cs` file, and any repo check with a matching glob or language does too. The applies threshold still decides selection. The shipped e2e answers those two seeds below the threshold.

`bump.detected()` on a GitHub PR now lists `pulls/{n}/files` instead of the compare API. That is the pack list, which is the list this slice standardises on. A PR whose compare listing and files listing disagree will detect the files listing.

An over-cap bump is not read. A migration that sits only on bump six does not refuse simple and does not select SEED-0003. The cap line is the record when packs run.
