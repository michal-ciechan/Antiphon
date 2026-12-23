# CARD-2314 — One file-convention finding per rule

The [investigation](../../investigations/2026-12-23-card-2314-file-conventions-exclude-snapshot-and-generated-files-and-aggregate-findings-per-rule.md)
at `1e158dfcee678dab18cfe99f5cee684c2bf7e2ad` reproduced **221 inline comments in one review**
on `ba296189a7474b67865caabbe439722dfc591226`. With the same base rule requiring a final
newline, 218 Verify snapshots alone should yield zero findings. Adding `src/C.cs`,
`src/B.cs` and `src/A.cs` without final newlines should yield **one** comment at
`src/A.cs:1` naming all three files. With snapshots explicitly excluded the answer should be identical.

This is a plan for the server's deterministic `conventions` node. TestDesign follows separately.
The investigation used synthetic blobs and an in-memory host. It establishes the comment count,
without making a claim about the original three paths or live host acceptance.

## Ground truth

Paths below are relative to [server/Application/Review](../../../server/Application/Review/).

| Assumption to check | What the code does today | Consequence |
|---|---|---|
| Snapshot and generated exclusions already apply everywhere. | [ReviewSize.Measure](../../../server/Application/Review/ReviewSize.cs#L116) uses [ReviewFileClassifier](../../../server/Application/Review/ReviewFileClassifier.cs#L33). [CheckAsync](../../../server/Application/Review/ReviewFileConventions.cs#L476) independently lists the whole range, removes deletions and sorts paths ordinally. Its [Exclude](../../../server/Application/Settings/ReviewPolicySettings.cs#L1765) defaults empty. | Size counted 3 of 221, conventions read all 221 heads. |
| All golden and contract snapshots have a special class. | Verify, EF `*ModelSnapshot.cs`, `*.g.cs`, `__snapshots__` and `client/src/test/fixtures/contract/agent-files.json` already match. The tracked `tests/Antiphon.Agents.Pty.Tests/golden/claude-turn.golden.txt` is Test and `contracts/api.snapshot.json` is Config. | Fill those naming gaps locally. Keep ordinary contract code and schemas eligible. |
| A generated attribute works like a binary declaration. | [GitAttributesFor](../../../server/Application/Review/ReviewFileConventionSources.cs#L181) resolves text, EOL, binary and source from base root attributes. Every form of `linguist-generated` is ignored. | A positive marker alone currently allows a finding. Binary already skips before changed reads. |
| Exclusions free capacity. | `changed.Take(MaxFiles)` precedes whole-file exclusions. Both [summary and NotChecked](../../../server/Application/Review/ReviewFileConventions.cs#L576) use the raw tail. At cap 2 two early snapshots displaced `c.cs`. [Diff coverage](../../../server/Application/Review/Execution/ReviewDiffCoverage.cs#L277) consumes that tail. | Count the same eligible sequence for selection and overflow. |
| Skipping a head prevents its stored version influencing other findings. | [ReadSampleAsync](../../../server/Application/Review/ReviewFileConventions.cs#L684) separately reads base blobs for sibling inference and repository EOL evidence. | Reuse admission for sample candidates. Preserve distinct baseline and sampling budgets. |
| Grouping checks already reduces posts. | [Evaluate](../../../server/Application/Review/ReviewFileConventions.cs#L39) gives at most one violation per file and rule. [CheckAsync](../../../server/Application/Review/ReviewFileConventions.cs#L559) emits all anchored rows, grouping IDs and summary text only. [Collate](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L1063) locates by line, deduplicates by file, anchor and check, then applies normal folds. [Verify](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L1561) keeps deterministic candidates. [Publish](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L2176) makes a comment per inline placement. | Explicit snapshot exclusion still produced three comments. Aggregate before assigning IDs. |
| Existing reports can change freely. | The direct class asserts exact single-file bodies, line numbers, summary prefixes, source citations and warning propagation. [ReviewEndToEndApiTests](../../../tests/Antiphon.Server.ReviewWeb.Tests/Review/ReviewEndToEndApiTests.FileConventions.cs) checks the flip title, summary, normal route and Minor severity. | Preserve singleton output and simple-change semantics. |

## Decisions

### D-1. Classify the destination once

Resolve the current `ReviewFileClassifier` once per enabled step from `walk.Services`,
with `ReviewFileClassifier.Default` fallback as in `ReviewDiffCoverage`. Honor effective
`Review:Files:Classes`, including Production precedence and replacement/extra globs.
Skip **Snapshot** and **Generated** regardless of pack summarisation or size settings.
This includes fixtures and generated lockfiles covered by those classes. Copying that
glob inventory would drift. Changing global defaults would also change sizing, packs and risk.

Use these **additional conventions-only** case-sensitive patterns via the existing matcher
against slash-separated repository paths. They apply independently of class, as does
whole-file `Exclude`.

| Family | Additional matches | Boundary |
|---|---|---|
| Golden | `**/golden/**`, `**/Golden/**`, `*.golden`, `*.golden.*` | Covers the tracked nested ANSI captures and standalone golden names. `GoldenReader.cs` and `golden-tools/x.cs` remain eligible. |
| Snapshot including contracts | `**/snapshots/**`, `**/Snapshots/**`, `**/contract-snapshots/**`, `**/ContractSnapshots/**`, `*.snapshot`, `*.snapshot.*` | Includes `contracts/api.snapshot.json` and directory-based snapshots. A plain `contracts/api.json`, `Contracts/Order.cs` or `SnapshotTests.cs` stays eligible. |

A slashless name glob already matches at any depth. Avoid substring tests, blanket
`contracts/**`, and changes to user settings. Exact designated fixture directories
include their ancillary files. Use existing class customization or `Exclude` for other names.

### D-2. Only positive base markers exclude

Use the existing root `.gitattributes` parser at `WholeRange.BaseSha`. Evaluate the **destination**
path even on a rename/copy. Keep the parser's glob, case and token conventions. Resolve
generation independently in the same ordered attribute pass as text/EOL/binary.

- Bare `linguist-generated` and `linguist-generated=true` set generated.
- `-linguist-generated`, `!linguist-generated`, `linguist-generated=false` and other explicit
  values clear that positive state. Absence defaults false. Last assignment of that attribute
  wins, including within a line. An unrelated token or later text-only line leaves it alone.
- A marker alone cannot change text normalization, EOL, binary or their source citation.
  A negative marker cannot re-include a path excluded in D-1. Missing or refused attributes
  remain absent. A head-only declaration cannot exempt its own PR.

Keep [the existing four-field helper and Resolve callers](../../../tests/Antiphon.Server.Review.Tests/Review/ReviewFileConventionsTests.cs#L654)
working. Factor one matched result in `ReviewFileConventionSources.cs` including the generated
bit. Project the old tuple from it and let `Resolve` and the step use the same standard builder
from matched values. The reader passes its match through to declaration. This avoids a second
glob scan, a second parser, shelling out to Git or fetching nested or head attributes.

### D-3. Spend MaxFiles on eligible changed paths

In `ReviewFileConventions.cs` keep the disabled fast path and the existing non-deleted,
ordinal whole-range walk. At each path use the following order.

1. Apply whole-file `Exclude` first, retaining the first matching glob and existing summary
   wording. Then apply D-1 and D-2. Use a single separate snapshot/generated count for automatic
   exclusions. Count overlapping reasons once. Load and parse base root attributes lazily once
   via `ConventionReader`, only if a path survives the path filters.
2. Charge one slot per remaining destination, default cap 300. Within the cap keep the existing
   binary, unreadable, NUL and oversize skips. They still spend a slot, as do files with
   individual rule exclusions. This bounds changed-file and ancestor-config work even on
   a PR full of unreadable files. Do not refill these slots.
3. Continue the cheap eligibility pass over the tail, observing cancellation. Only the already
   parsed root attributes and path rules are needed there. No tail declaration walk, changed
   read or evaluation. Collect the overflow count and first `ReviewDiffCoverage.MaxListed`
   (50) eligible paths in order. Derive both the cap suffix and `ReviewNotChecked(Files, Cap, Paths)`
   from that result. Omit both at zero. Raw list subtraction would charge excluded files again.
4. Share each path's decision in the step-local reader, keyed ordinally. Apply it on a sample
   cache miss before a bounded base sample read so excluded or declared-binary evidence cannot
   set the standard for ordinary files. Preserve sibling order, repository spread, sample limits
   and the existing handling of an unavailable sample. Avoid scanning the whole repository for
   exclusions. Samples have their own allowance and never affect changed-file counts.

Preserve [CARD-2308](2026-12-19-card-2308-file-conventions-bounded-reads-plan.md) and
[CARD-2296](2026-12-06-card-2296-newly-introduced-conventions-plan.md).
Read admitted heads and required bases through `ReadBoundedFileAsync(MaxFileChars)`,
samples through the cached `MaxSampleChars` read. The baseline of an eligible edit, rename or
copy is still `PreviousPath ?? Path` at base, even if the old name would be excluded on its own.
It is comparison evidence for the destination. Keep binary/too-large bases distinct from
missing/refused bases. The latter retain head-only findings and one warning per affected file
on output and walk, with reason and previous path where applicable. Never claim a clean result
while any base is unverified. Preserve stored-style inference, file-own overrides, added-line
semantics, source switches and suppression of inherited violations.

### D-4. Build one finding for each rule with evidence

Keep `Evaluate`, `Applies`, `LineEndingsSource=off` and `AnchorLine` ahead of aggregation.
An all-blank file without a usable anchor contributes no example or finding. Collect hits
locally by exact rule in first-seen order, one per distinct ordinal destination in the
already sorted walk. Use a first representative, path list and at most five examples per
rule. Do not retain file contents or every trimmed anchor to render five examples.

- Emit sequential `C1`, `C2`, … **after grouping**. Each [AbfCheckStatus](../../../server/Application/Review/Abf/AbfTypedDocuments.cs#L23)
  stays `ran` and references exactly its single emitted ID. Keep `file-conventions/<rule>`,
  `SeverityFor(rule)`, confidence 1, the group flag, null suggestion and the first hit's
  actual file, trimmed anchor, line and line range. No synthetic file or unlocatable anchor.
- For one affected file keep today's title, body, location and null check detail exactly.
  For multiple files use distinct rule titles such as *Line endings*, *Final newline*,
  *Trailing whitespace*, *Indentation style* and *Indent width*. Shared boilerplate or a
  common count in titles risks [cross-check folding](../../../server/Application/Review/ReviewCrossCheckDedupe.cs#L376)
  on the same line. A single file's specific diagnosis can also misdescribe another file.
- Start the multi-file body with the total affected file count. Show the first **5** ordered
  examples, each with its own path, violation line and diagnostic including its source where
  present. Show the exact remainder only when positive, e.g. `19 more files` for 24.
  Use single-line code spans for path and message, escaping line breaks and embedded backticks.
  Limit each displayed field to 512 characters including an ellipsis when shortened, retaining
  the line number separately. This keeps a long path or config citation from defeating the cap.
  Five covers all three reported ordinary files and keeps a large PR readable.
- Preserve the complete ordered file list for each multi-file finding in its matching
  `Checks[].Detail` as a JSON array of path strings serialized into that existing string field.
  Point to the conventions node's check detail in the body when examples are omitted or clipped.
  This keeps paths containing commas or control characters unambiguous through
  [stored output](../../../server/Application/Review/ReviewWorkflowExecutor.cs#L664).
  No new DTO or setting, no repeated full path dump in comments.
- Count emitted findings, the union of affected files, and checked files separately. For
  three affected files and two rules the summary starts
  `2 file-convention findings in 3 of 3 files: 2 final-newline, 3 trailing-whitespace`.
  Per-rule counts use the full groups. Keep all existing skipped, excluded, unverified,
  declaration, source, rules-off, own-style and repository note reporting.

This caps output at the number of enabled rules with hits (currently at most five) **per
node execution**. A publisher-only cap would leave excess IDs, stored findings and verification
work. Leave [simple-change](../../../server/Application/Review/Execution/ReviewIntakeSteps.cs#L387),
collation, verification, thread identity, dedupe, severity thresholds and placement untouched.
The guarantee at the node is one finding per violated rule with usable evidence. Existing
downstream policy can still suppress or relocate a finding.

## Implementation slices

| Commit group | Files and responsibility | Proof |
|---|---|---|
| S1 — failing tests | Extend [ReviewFileConventionsTests.cs](../../../tests/Antiphon.Server.Review.Tests/Review/ReviewFileConventionsTests.cs#L586) with the ten methods below and the minimum private fixture support. Use current public inputs and output so the tests compile on the investigation tree. | Push tests first. CP-1 must fail at the new behavioral assertions. |
| S2 — admission | [ReviewFileConventionSources.cs](../../../server/Application/Review/ReviewFileConventionSources.cs) owns attribute matching. [ReviewFileConventions.cs](../../../server/Application/Review/ReviewFileConventions.cs) owns path selection, reader reuse, summary counts and overflow per D-1 to D-3. Update the read and exclusion rules in [getting-started.md](../../features/012-review-engine/getting-started.md#file-conventions-github-142). | V-1 to V-6 and R-1. Commit and push independently. |
| S3 — aggregation | In `ReviewFileConventions.cs` replace the per-file finding emission and derive checks and summary from D-4. Update the class comment and the same guide's reporting and flow text, including where to find the full list. | V-7 to V-10 and R-2. Push, then CP-2 covers S2 and S3 together. |

S2 can still report per file and S3 can group any eligible input. Keep the two fixes separately
reviewable. One green build covers their common class at the final source. All production work
stays within the Review application layer, with no new shared abstraction or host contract.

## Cases for TestDesign

Use ten unparameterized `[Test]` methods in `Antiphon.Tests.Review.ReviewFileConventionsTests`.
Each row below is one result, including its internal variants. For the simple cases use
[the class helper](../../../tests/Antiphon.Server.Review.Tests/Review/ReviewFileConventionsTests.cs#L586),
distinct SHAs, a base `[*]` with `insert_final_newline = true`, and added text `x`.
Use `BoundedReads` for SHA/path/limit and `BeforeRead` for whole reads on
[ScriptedCodeHost](../../../tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs#L509).
Disable sampling for isolated admission tests. Do not count legitimate config reads as changed reads.

| ID | Method | Evidence and decisive outcome |
|---|---|---|
| V-1 | `C2314_ClassPaths` | Verify verified/received/approved, Jest `__snapshots__/data.snap`, fixture contract JSON, EF model snapshot, `View.g.cs`, `*.generated.*` and a generated folder alone yield zero changed reads, checks, findings or unverified warnings. Include an excluded renamed destination with a missing previous blob. Separately show a configured Snapshot extra glob excludes an ordinary name and a Production override admits a class-only match. |
| V-2 | `C2314_GoldenAndContracts` | Exercise D-1's directory, nested, root, terminal suffix and dotted forms, including both investigation misses. Assert no reads or findings. Exercise each near miss with a real violation and require a singleton. |
| V-3 | `C2314_GeneratedMarkers` | Plain files marked bare and `=true` at the base, with contrary head attributes, get no changed reads even with line endings off. False, unset, reset, unknown, unmarked and head-only positives remain eligible. Assert the actual eligible set from reads. Keep a negative on a snapshot excluded. |
| V-4 | `C2314_AttributeOverrides` | Broad positive, later per-path false, minus and bang assignments, re-enable on another path and an unrelated text-only line. Include repeated tokens on one line. Give an eligible file a CRLF head and a base text declaration followed by a marker reset. Assert the exact admitted set, an LF normalization citation from the deciding text line and a binary skip on a separate unmarked file. |
| V-5 | `C2314_FileCap` | At cap 2, sort reversed input containing `a.verified.txt`, explicitly excluded `b.cs`, marked `c.cs`, binary `d.bin`, `e.cs`, `f01.cs`…`f51.cs`, `z.g.cs` and a deletion. Only `e.cs` gets a changed-blob read. Expect 1 checked, 1 skipped, 1 explicit and 3 automatic exclusions, overflow 51, cap 2 and only f01…f50 listed. Check the exact-fit variant with no f paths and the two-snapshots-then-`c.cs` reproduction with no marker. Both have null overflow and no cap suffix. |
| V-6 | `C2314_SampleEligibility` | New LF `keep.cs` under LF EditorConfig, with only two CRLF base neighbors, one `a.g.cs` and one marked `b.cs`. Exercise sibling-only and repository-only sampling. No reads of either excluded sample, invented CRLF finding or mismatch note. Two ordinary CRLF neighbors must still establish the contrary standard. |
| V-7 | `C2314_OnePostedComment` | Recreate the 218 + 3 investigation with defaults, one-line added diffs and reverse C/B/A input. Assert the recipient's comment count first. Require one accepted inline comment on A:1 with count 3 and all three paths, one saved finding with matching receipt, one candidate and kept ID, one check and three bounded heads. Repeat the ordinary trio without snapshots, and with explicit snapshot exclusion in the mixed case. Snapshot-only yields zero findings/comments. |
| V-8 | `C2314_ExamplesAndList` | 24 reverse-ordered ordinary files Type24…Type01 give one finding at Type01. Assert five ordered examples, 19 more, no Type06 in the comment, all 24 ordered paths through the serialized check detail. Include 5 and 6 boundaries, differing source messages, and a long path with a comma, backtick and line break to check display and lossless storage. |
| V-9 | `C2314_RuleAccounting` | A/B/C contain `x ` with trimming on. Exclude B for newline only and set whitespace to Major. Make C a rename with a refused old path. Require Minor A/C and Major A/B/C, two different IDs each referenced once, D-4 summary, both rules preserved at A:1 through collation, one unverified warning on output and walk, and a normal simple-change reason. |
| V-10 | `C2314_FiveRules` | Two added files each contain a tab then text and trailing space, CRLF, then three spaces and text without a newline. Declare LF, final newline, trim, spaces and width 2, enable indent-size. Expect five findings with five linked IDs in evaluation order, first-file anchor lines 1, 2, 1, 1, 2. Disable indent-size and line endings and expect just the other three. Check blank-only input has no anchor. |

For V-7 and V-9 follow [ReviewPackSizeTests.Save and World](../../../tests/Antiphon.Server.Review.Tests/Review/ReviewPackSizeTests.cs#L523).
Use a round-one walk, empty prior history and an in-memory `IReviewWalkStore` recording
`AddFinding`. Save successful node outputs using `ReviewWalk.ToJson`. Feed the real
`CollateAsync`, then for V-7 `VerifyAsync` and `PublishAsync`. Check both
[`Reviews` and `AcceptedReviews`](../../../tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs#L572)
including returned thread identity. One review request alone also passed on the broken tree.
No new async delivery path or live posting is involved.

### Existing tests affected

- **R-1** retains the direct class's four `C2308_*` cases, inherited violations, rename,
  deletion, NUL/size, binary, missing/refused baseline, sources, sampling and whole-file globs.
  **R-2** retains singleton title/body/line and summary assertions, rule options, severities,
  anchors, file-own style and workflow ordering. Run all **44** existing results unchanged.
- [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the four planned
  paths returned layering-guard and test-fixture-cleanup. Alongside the direct class it identified
  `ReviewRegexCheckTests`, `ReviewEndToEndApiTests`, `ReviewEvalBudgetTests`,
  `C1729LayeringGuardTests` and `TestFixtureCleanupGuardTests`. These remain rc coverage.
  No Windows-only selection. Migrations, public DTOs/routes, operation labels, remote script
  functions and statement budgets have **none** affected.

## Guard inventory and positive controls

Each row pairs one guard with one compiling defect. The named method is the whole filter
suffix after `/*/*/ReviewFileConventionsTests/` in `tests/Antiphon.Server.Review.Tests`.
These are design recipes with **binding required after Code** per the
[mechanical PC contract](../../mechanical-pc-contract.md). TestDesign should specify the exact
assertion order and fixtures. A separately commissioned post-land Mutation runs each method
alone on baseline, mutant and restored source. Expect 1 pass, 1 named assertion failure,
1 pass respectively, no skips or other failures. No mutation during Code or ordinary Review.

| Guard | PC | Change at the owning decision | Exact method and expected red |
|---|---|---|---|
| G-1 Snapshot/Generated classes | PC-1 | Bypass the two-class filter, keep local patterns. | `C2314_ClassPaths` reads Verify and EF paths instead of none. |
| G-2 Effective settings | PC-2 | Always use the default classifier. | `C2314_ClassPaths` admits the configured extra-glob file. |
| G-3 Local name boundaries | PC-3 | Omit supplementary matches. | `C2314_GoldenAndContracts` reads the golden and contract snapshot examples. |
| G-4 Positive assignments | PC-4 | Recognize only the bare token. | `C2314_GeneratedMarkers` reads the true-valued file. |
| G-5 Base authority | PC-5 | Load root attributes at head instead. | `C2314_GeneratedMarkers` now admits the base-only positive. |
| G-6 Last assignment per attribute | PC-6 | Leave a prior positive set on a false assignment. | `C2314_AttributeOverrides` loses the re-included file. |
| G-7 Eligible capacity | PC-7 | Spend slots before whole-file exclusions. | `C2314_FileCap` loses the read of `e.cs`. |
| G-8 Accurate tail | PC-8 | Retain only `MaxListed - 1` tail paths. | `C2314_FileCap` lists 49 instead of 50, missing `f50.cs`. |
| G-9 Samples respect exclusion | PC-9 | Bypass sample admission on cache miss. | `C2314_SampleEligibility` reads the two CRLF samples and infers CRLF. |
| G-10 One post per rule | PC-10 | Partition by rule and file while retaining the same check name. | `C2314_OnePostedComment` receives 3 comments instead of 1 with D-1 intact. |
| G-11 Real first anchor | PC-11 | Pick the last representative for grouped output. | `C2314_OnePostedComment` receives C:1 instead of A:1. |
| G-12 Bounded examples | PC-12 | Raise the example count to six. | `C2314_ExamplesAndList` shows Type06 and 18 remaining instead of 19. |
| G-13 Lossless file list | PC-13 | Populate check detail from examples alone. | `C2314_ExamplesAndList` recovers 5 paths instead of 24. |
| G-14 Per-rule eligibility | PC-14 | Keep the rule switch but ignore individual rule globs. | `C2314_RuleAccounting` includes B for newline, 3 instead of 2. |
| G-15 Rule severity | PC-15 | Use global severity for grouped output. | `C2314_RuleAccounting` reports Minor instead of Major for whitespace. |
| G-16 File count independent of representatives | PC-16 | Count distinct representative files only. | `C2314_RuleAccounting` reports 1 of 3 instead of 3 of 3. |
| G-17 Check identity | PC-17 | Reference C1 on every check. | `C2314_FiveRules` loses the one-to-one link on C2. |
| G-18 Singleton compatibility | PC-18 | Use the group title for a singleton. | `A_conforming_file_rewritten_to_crlf_is_a_finding_under_an_lf_rule` loses the exact flip title. |
| G-19 Bounded changed reads | PC-19 | Supply `int.MaxValue` instead of the configured head limit at the host. | `C2308_a_head_or_base_over_the_cap_is_read_bounded_never_whole` misses the cap-80 head read. |
| G-20 Binary before reads | PC-20 | Move the binary skip just after reading the head. | `C2308_a_declared_binary_file_is_skipped_before_any_read_of_it` records a forbidden read. |
| G-21 Unverified status | PC-21 | Treat a missing base as absent without recording the warning. | `C2308_an_unreadable_base_is_unverified_and_never_a_clean_summary` gets a false clean summary. |
| G-22 Head-only evidence | PC-22 | Continue to the next path after recording a refused base. | `C2308_a_refused_base_keeps_head_only_findings_and_reports_unverified` loses its line-endings finding. |
| G-23 Newly introduced only | PC-23 | Evaluate eligible edits with a null baseline. | `Existing_missing_final_newline_is_not_a_finding_after_a_content_edit` gains a spurious finding. |

23 guards, 23 mapped, 0 missing, 0 duplicate mappings. No new safety decisions in transport,
storage, session release or filesystem custody.

## Known issues

The existing attribute parser covers the base root file and its supported patterns only.
Unrecognized naming schemes need an explicit glob or positive marker. The representative
can move when the first violating file changes between rounds. An open or deferred twin at
that anchor can suppress the aggregate under existing review policy. There is no historical
thread consolidation or per-example fix tracking. The complete list lives in stored node
output, whose [read view](../../../server/Application/Review/ReviewExecutionArtifactReadService.cs#L289)
still applies redaction and byte limits.

Under the [sole-ownership model](../../project-context.md#threat-model-operator-decision-2026-11-29),
outside replacement of worktree or evidence files during a run is unsupported and can invalidate
results. No new owned-path writes or repeated Git, hash or spawn checks belong in the fix.

## Activation

Plan and master landing require no restart. **SERVER** on activation of the containing rc,
with the normal version check. The [Review assembly](../../../src/Antiphon.Server.Review/Antiphon.Server.Review.csproj)
links these sources and [the server](../../../server/Antiphon.Server.csproj#L142) references it.
No migration, runner rollout, client deployment or new configuration.

## Performance budget

Follow [performance standards](../../testing-and-build.md#performance-standards) and
[R10/R11](../../test-performance-standards.md#r10-cheap-seams).
Both rows use the portable **server / Review / Unit** lane. The Review project references
Core and Persistence. Its direct [test project](../../../tests/Antiphon.Server.Review.Tests/Antiphon.Server.Review.Tests.csproj)
also references Support.Core, TreeSitter and Messaging.Teams. The server and downstream
web and integration suites remain with rc qualification. No project graph change.

- [CARD-2579's measured project sample](2026-12-17-card-2579-plan.md#cost) has 69 green
  analyzers-off rows of 1–25 results on Debian 12, 24 cores, load 4.27–61.81. Nearest-rank
  p95 was 288.47 s build, 25.43 s driver, 312.48 s paired execution excluding admission
  (run `20261216-121811-a3a3`, SHA `6f8bccf92e95e57b421070b1557f7b0efcbf80d8`, load 39.52).
  Admission p95 was 120 s build and 165 s test. The investigation's 44/44 proves the old
  roster only. Exact selections and Windows timings are provisional under CARD-2314/1404.
  TestDesign should check available timings, then collect red, green and the first three
  comparable rc samples per OS without extra runs.
- Expected per row/batch/run is about **6 min** excluding queues, 5.5 min build allowance and
  30 s driver including discovery, fixture, body and teardown. Budget 7 s startup, 2 s test
  wall and 1 s shutdown from the linked sample, tracking driver overhead separately. Target
  per case 100 ms data preparation, 250 ms body and 50 ms disposal, allowing 1 s body for
  the publication case. These are planning estimates, never speed assertions.
- Assembly hooks own environment isolation once. Give parallel cases their own tiny in-memory
  dictionaries, disposable services, scripted host and walk. Use 221 paths only for the
  reproduction and 51 overflow paths to cross the listing bound. Reuse parsed attributes and
  decisions. After the existing sort, scan paths against the fixed rules and group hits once.
  Avoid rescanning all hits per file or re-reading content for examples.
- Per test **0/0/0** child starts in setup/product/teardown, including launchers, on Linux
  and Windows (0 s launch penalty). One gated build and one TUnit driver per row. No process
  limiter needed. Container start, readiness, web host, migrations, DB seed, snapshot, restore
  and clone are inapplicable. No external database, filesystem fixture, HTTP, model or CLI
  calls. Use the walk's fake clock for timestamps. The [10 s publish template budget](../../../server/Application/Review/Execution/ReviewReviewSteps.cs#L2149)
  sees immediate in-memory reads. Tiny literal globs exercise no timeout behavior. No sleeps,
  polls, new test timeouts or deadline changes.
- Allow **10 min** shared build/row override (twice build p95 rounded up) and **11 min**
  execution per selected row (twice paired p95 rounded up). Driver target **51 s**. The tool
  couples build and row overrides, hence the longer driver ceiling pending CARD-1404.
  Admission targets are 240/330 s, independently bounded by the 21 min hard wall with the
  existing 45 min slot ceiling. Keep the explicit override reason below since the derived
  total is `max(30, 2 × sum + 10)`, 32 min for one row and 54 for both.
- Keep ignored `.antiphon/checkpoints/<run-id>/` receipts, logs, fresh per-row TRX and
  timing records by SHA, platform, host/load, group, method and outcome. Separate slot waits,
  build, startup/discovery, setup, body, teardown, external spans and remainder from wall time.
  Record unmeasured phases as unknown. Refer any selection, row, batch or run expected or
  observed over 30 min to Debug with the timing evidence.

## Verification design

TestDesign at `b8d7bdeed154255022cb62325bac9eec97e5f714`. This fills in the
[cases](#cases-for-testdesign) and [control recipes](#guard-inventory-and-positive-controls)
above. The first failing assertions are predictions for Code and Mutation.

### Inspection

| Bodies read | Boundary and coverage |
|---|---|
| All 44 [direct tests and their helper](../../../tests/Antiphon.Server.Review.Tests/Review/ReviewFileConventionsTests.cs), [classifier settings case](../../../tests/Antiphon.Server.Review.Tests/Review/ReviewFileClassifierTests.cs#L70), `Classify`, `GlobMatches`, `GitAttributesFor`, `Resolve` | Base rules, overrides and destination admission → V-1–4, R-1. The direct helper sets only sibling samples to zero. |
| `CheckAsync`, `ConventionReader` changed/sample reads, `StoredAsync`, `RepositoryNotesAsync`, `WithFileStyle`, `Evaluate`, `Applies`, `AnchorLine`, `ReviewDiffCoverage.MeasureAsync` | Bounded evidence, overflow and anchor before grouping → V-5–6, V-8–10, R-1–2. Coverage takes the supplied tail only with a pack ledger. Assert at `NotChecked`. |
| `ReviewPackSizeTests.Added/Save/World`, [ReviewTestPort](../../../tests/Antiphon.Tests.Support.Core/ReviewTestPort.cs), `ReviewVerifyUnitsTests.VerifyWorld`, `ReviewWalk.Output/ChecksAsync`, `SimpleChangeAsync`, `LocateLine`, `CollateAsync`, `ReviewCrossCheckDedupe.Merge`, `VerifyCoreAsync`, `PublishAsync`, `CommentBody`, `ScriptedCodeHost` reads and posts | Stored output, rule identity, real inline placement and accepted comment → V-7–9. The [web flip case](../../../tests/Antiphon.Server.ReviewWeb.Tests/Review/ReviewEndToEndApiTests.FileConventions.cs) remains rc coverage for R-2. |

### Delivery inventory

D-4 changes the payload on the existing awaited call from `PublishAsync` to
`ICodeHost.PostReviewAsync`. V-7 uses the real steps, with
`ReviewWalk.ToJson` → `Output<T>` on succeeded nodes as the stored-output substitute,
a recording store for tracked entities and [ScriptedPr](../../../tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs#L572)
as recipient. There is no changed queue, recovery or session input. Busy, already eligible,
crash/enqueue and UserPrompt cases do not apply. No claim about a DB commit or live GitHub.

- For V-7 and V-9 use fresh round/iteration 1, `DryRun=false`, trigger `opened`, GitHub `acme/widgets` PR 1,
  matching subject and iteration SHAs, fake clock, default workflow, no prior nodes,
  open/deferred findings, external threads, packs or model. Follow the one-line hunk
  in `ReviewPackSizeTests.Added` with each actual path and text. Keep file statuses explicit. Save real
  outputs in sequence under the workflow node IDs. Require success and the right output
  type, then read the saved output for the next step.
- Use `ReviewTestPort.For<IReviewWalkStore>` returning fresh empty `List<ReviewFinding>`
  tasks for `TrackedOpenFindingsAsync` and `TrackedFindingsAsync`. Record each
  `AddFinding` object by reference in a **separate** list and return null. Publish adds
  to its own list and fills in thread fields after the call. Reject unexpected store calls.
  Add `IOptions<ReviewSettings>` (no public URL or instance directory) and a real
  `ReviewCheckCatalogue` with those options and `NullLogger<ReviewCheckCatalogue>.Instance`
  to the policy and router services. Publish requires both even without model findings.
- In V-7 run conventions → collate → verify → publish. First count **all**
  `pr.AcceptedReviews.Values.SelectMany(r => r.Posted.Comments)`. Then assert the
  returned path and line. Only then inspect request and node counts. On each nonempty
  result require one request and one acceptance keyed by `PublishOutput.ReviewId`
  equal to `Posted.ReviewId` (`r1`), with matching target, head `Review.CommitSha` and
  review URL. Compare the single `Reviews` comment to the receipt's `Review.Comments`
  entry including body. Match its location to `Posted.Comments` and its content to the
  finding. Require the inline comment to contain the finding body, `F1`, minor,
  `file-conventions/final-newline`, count 3 and the three paths in order.
- Join the sole tracked finding by run ID and key. Expect `PublishOutput.Inline` to
  contain only `F1`. Require the same check, file, line, body, inline placement, `Posted` true and
  `(ExternalCommentId, ExternalThreadId, ExternalThreadUrl)` equal to the returned
  `(CommentId, ThreadId, Url)`, with `c1`, `t1` and a nonempty URL. No proxy, summary-only
  or below-bar keys. Publish can set `Posted` even without a matching comment.
  The accepted count and location are the delivery witnesses for PC-10 and PC-11.

### Proves it works now

Add only the ten named, argument-free Unit methods. Each starts with the first variant
below. Use the quoted assertion labels as Shouldly messages. Check these outcomes
before dependent indexing, JSON parsing, summary text or secondary variants. The
[checkpoint commands](#checkpoints) cover every case on both trees.

Use the class helper's base SHA (40 a's), head SHA (40 b's), readable scripted files
and default router. Unless specified use added `x`, base `[*]` requiring a final newline, both
sample settings zero and a fresh host per variant. Capture `BoundedReads` at the end
of conventions. “Heads” means the full ordered head-SHA path sequence, keeping
duplicates. Check the SHA and configured limit for every blob, including previous paths.
Log whole reads with `BeforeRead`. It sees paths only and bypasses
`MissingFilesReadAsNull` for whole reads. Require zero whole reads of changed, previous
or sample blobs during conventions. Check config reads separately. Leave existing
CARD-2308 fixtures intact. Normalize generated display line endings only, preserving raw
blobs, paths and JSON values.

**V-1 · `C2314_ClassPaths`.** With classifier absent from DI, use `Case.verified.txt`,
`Case.received.txt`, `Case.approved.txt`, `__snapshots__/data.snap`,
`client/src/test/fixtures/contract/agent-files.json`, `AppDbContextModelSnapshot.cs`,
`View.g.cs` renamed from missing `old.cs`, `a.generated.cs`, `Generated/t.cs` and
`package-lock.json`. Require no reads
including configs and no warnings, checks or findings. Then inject a real classifier with
Snapshot `ExtraGlobs=["src/Extra.cs"]`, `Summarise=false` and Production
`Globs=["src/Keep.g.cs"]`. Submit those two paths. Only Keep gets a read and singleton.
Separately replace Snapshot globs with `["src/Only.cs"]` and require Only excluded
and `Case.approved.txt` admitted.
For both rename and copy into `keep.cs` from `old.verified.txt` containing `y`, expect
one bounded head, one bounded previous base, one checked and no finding or warning.

**V-2 · `C2314_GoldenAndContracts`.** Give each D-1 pattern a path it alone catches.
Use `golden/a.txt`, `t/Golden/n/b.txt`, `a.golden`, `t/a.golden.txt`, `snapshots/a.txt`,
`t/Snapshots/n/b.txt`, `contract-snapshots/a.json`, `t/ContractSnapshots/n/b.json`,
`a.snapshot`, `contracts/api.snapshot.json` and
`tests/Antiphon.Agents.Pty.Tests/golden/claude-turn.golden.txt`.
No blob reads, findings or checks. Give each of D-1's five near misses and `GOLDEN/x.cs`
its own walk and require one final-newline finding on that path with null check detail.

**V-3 · `C2314_GeneratedMarkers`.** With line endings off use root `a.cs` through `h.cs`.
In order supply base markers bare, true, false, minus, bang, `=other`, absent, absent.
Also put a minus on `i.verified.txt`. Head attributes clear a and b and set h bare.
Check a then b individually, then heads exactly c through h and no base blobs. Check
one root attribute read. With absent and separately refused base attributes, a sole
head-marked path still produces a singleton.

**V-4 · `C2314_AttributeOverrides`.** Start with `*.cs linguist-generated`. For a through
g apply these later lines by basename. Give a `text` then a separate `linguist-generated=false`,
b minus, c bang, d minus then a later bare positive, e only `text`, f bare then minus
on one line and g `=other`. Also declare `h.bin binary`. Use `x\r\n` on a and `x\n`
elsewhere. Expect heads a,b,c,f,g only, one binary skip and one line-endings finding
on a citing `.gitattributes: a.cs text (git stores text with LF)`. A marker reset
must leave that citation intact.

**V-5 · `C2314_FileCap`.** Use the reversed cap-2 case above, with `Exclude=["b.cs","b.*"]`,
base positives on b and c and `d.bin binary`. Check heads first, then overflow
`(Files,Cap)=(51,2)`, listed length 50 and actual ordered f01…f50 names.
Require `51 over the cap of 2 files not checked`, one checked e singleton, one skipped, one explicit exclusion
citing only b.cs and three automatic exclusions. The deletion contributes nothing.
Run both zero-tail variants above. At cap 1 put a NUL, over-limit, missing or
rule-only-excluded a.cs before `tail/b.cs` in separate walks. Require the one attempted
head, only b in overflow and no `tail/.editorconfig` read. Use `xxx` with
`MaxFileChars=2` for the oversize case. A rule-only exclusion counts as checked,
the other three as skipped.

**V-6 · `C2314_SampleEligibility`.** Set `CanReadFiles=true`, source auto,
`MaxFileChars=80`, `src/keep.cs="x\n"`, base LF EditorConfig and two `y\r\n` base
neighbors in src, a.g.cs and positively marked b.cs. Run sibling-only (2,0) first,
then repository-only (0,2). Require zero base blob reads in both, one checked head,
no findings, no repository note on output or walk. Repeat with one binary and one
whole-file exclusion. Replace the pair with unmarked ordinary a.cs and b.cs.
Require two base reads at 1,000,000, a CRLF standard cited from two stored files and
one line-endings finding. Only repository sampling produces the disagreement note.
With both enabled (2,2), require the same two reads once each across inference and notes.

**V-7 · `C2314_OnePostedComment`.** Use untouched convention defaults including samples,
only the root EditorConfig at base and the investigation's 218 `tests/Case001.verified.txt`
through `Case218` plus `src/C.cs`, `src/B.cs`, `src/A.cs`. Apply the delivery assertions
above. Then require heads A,B,C, one C1, one matching ran check, one in-diff candidate
at A:1 with anchor `x`, no drops and `VerifyOutput.Kept` equal to that candidate's ID.
Repeat without snapshots and with the mixed set plus `Exclude=["**/*.verified.*"]`.
In the latter 218 count only as explicit. Snapshots alone give empty heads, checks,
findings, candidates, kept IDs, saved rows, request and acceptance collections.

**V-8 · `C2314_ExamplesAndList`.** Use Type24.cs down to Type01.cs. Override only
Type02 with a later `[Type02.cs]`, final newline false and head `x\ny\n`. Require one
group at Type01:1, no Type06 in the body, then deserialize the matching check's `Detail` from
the round-tripped node into strings and compare all 24 ordinal paths. Require count 24,
exactly five ordered path/line/diagnosis examples, the opposite diagnosis and source
at Type02:2, 19 more and the detail pointer. Reuse V-7's publish path for this
24-file variant, with a two-line diff for Type02. Require one accepted comment whose
body retains the examples and remainder and omits Type06. At five require no remainder, at six
one omitted. In a two-file walk include a basename starting with a comma, backtick and
LF followed by 520 letters and `.cs`. Give the other a nested `.editorconfig` repeating
the newline rule under three 180-letter directories so its source exceeds 512 characters.
Require both examples on single lines, escaped delimiters, each clipped field
at most 512 including
ellipsis, line numbers intact, detail pointer despite zero omissions and exact recovered
paths including punctuation and LF. Keep the LF in the basename so `[*]` matches.

**V-9 · `C2314_RuleAccounting`.** Use `src/{C,B,A}.cs` with head `"x "`, trim enabled,
`Rules["final-newline"].Exclude=["src/B.cs"]` and major whitespace. Rename C from
`old.g.cs`, refusing that path via `ReadFailure` with Unavailable, message `base refused`.
Check finding count, newline detail, whitespace severity and summary prefix in that order.
Require C1 minor A/C and C2 major A/B/C with independent ran checks, both at A:1,
and the exact D-4 prefix. Require one bounded old-path attempt, one unverified in the
summary and the same single warning naming C, old path and reason on output and walk.
Save conventions. Supply one simple-change rule with ID `bump`, files `src/**`, allowed key
`image.tag` and no lane, so the no-rules exit cannot mask the decision. Call
`SimpleChangeAsync` and require outcome `normal`, `Broken="file conventions"` and a
two-finding reason. Collate must keep both distinct checks in diff at A:1 with no fold.

**V-10 · `C2314_FiveRules`.** Add B.cs then A.cs, each `\tone \r\n   two`, declaring LF,
final newline, trimming, spaces, width 2 and enabling indent-size. Check five findings
then individual check links in order. Require C1–C5 for line-endings, final-newline,
trailing-whitespace, indent-style, indent-size, respectively. Each has confidence 1,
flag `file-conventions`, null suggestion,
A as representative, line and both range endpoints 1,2,1,1,2, trimmed anchor `one`
or `two` accordingly and detail A,B. With indent-size disabled and line endings off,
repeat the additions and exercise a real LF → CRLF flip with edited files whose base
is `x\n`. Only newline, whitespace and indent-style remain. Blank-only `"  "` triggers raw violations but
neither a finding nor a check.

### Guards the regression

The first named assertions below must distinguish S1 from the completed S2–S3 tree. The 44 unchanged
results stay green on both trees. Retain the [affected-class inventory](#existing-tests-affected)
and its rc boundary. Only `ReviewFileConventionsTests` changes.

| Case | First assertion | S1 actual → required |
|---|---|---|
| V-1 | `class heads` count | 10 → 0 |
| V-2 | `local heads` count | 11 → 0 |
| V-3 | `bare head` count | 1 → 0 |
| V-4 | `override heads` ordered basenames | a,b,c,d,e,f,g → a,b,c,f,g |
| V-5 | `cap heads` | [a.verified.txt] → [e.cs] |
| V-6 | `sibling reads` bounded base count | 2 → 0 |
| V-7 | `accepted comments` | 221 → 1 |
| V-8 | `example findings` count | 24 → 1 |
| V-9 | `rule findings` count | 5 → 2 |
| V-10 | `five findings` count | 10 → 5 |

- **R-1** preserves the four `C2308_*` methods' bounded caps, binary no-read, missing
  and refused warnings and head-only findings. Keep the rename, deletion, NUL,
  oversize and inherited edit expectations, including no inherited newline report.
  V-1 and V-9 distinguish skipped destinations from required previous blobs.
- **R-2** keeps the exact singleton flip title and location, Issue 186 stored-source
  body and single note, Issue 195 style, rule and summary checks and the workflow
  ordering. V-8–10 distinguish full membership from displayed examples and IDs.

### Guard inventory

Use the [single guard-to-PC table](#guard-inventory-and-positive-controls) above.
D-1 owns G-1–3, D-2 owns G-4–6, D-3 owns G-7–9 and G-19–23 (including the
CARD-2308 and inherited-style invariants), D-4 owns G-10–18. The example cap
includes safe display, the detail retains the lossless list, and the representative
must reach the recipient. **23 guards, 23 mapped, 0 missing, 0 duplicate PC maps.**
The following rows refine those same controls. Each has one variant and one case.

### Positive controls

All pending, **binding required after Code**, `higher-tier-required` (`binding-missing`).
Use the exact method in the map for each PC, with
`--treenode-filter "/*/*/ReviewFileConventionsTests/<method>"`, no suffix wildcard.
Cases V-1–10 refer to the named methods above, R cases to unchanged methods in the
map. Mutate production only in `ReviewFileConventions.cs` except PC-4 and PC-6 in
`ReviewFileConventionSources.cs`. Keep all earlier checks intact. Arrows here run
from fixed to mutant, reversing the S1 table.

| PC | Case and variant | Compiling change and why it reaches the assertion | First red oracle |
|---|---|---|---|
| PC-1 | V-1 defaults | Return eligible for both excluded classes at the class decision. None of the ten names matches a supplementary pattern or marker. | `class heads` 0 → 10 |
| PC-2 | V-1 injected | Resolve `ReviewFileClassifier.Default` unconditionally. The fallback case passes. Extra.cs is ordinary by default. Check it before Keep. | `extra head` count 0 → 1 |
| PC-3 | V-2 names | Return false from the supplemental match. All eleven paths miss the class filter and there is no user exclusion. | `local heads` 0 → 11 |
| PC-4 | V-3 true | Treat `linguist-generated=true` as an unknown value. The earlier bare check passes and b has no other positive. | `true head` count 0 → 1 |
| PC-5 | V-3 authority | Pass the head SHA for the reader's base SHA. The head clears a. Sampling is off and heads are observed before rule output. | `bare head` 0 → 1 |
| PC-6 | V-4 reset | Preserve the generated bit on `=false` alone. Only a needs that clear after the broad positive. Its text line changes no marker. | `override heads` a,b,c,f,g → b,c,f,g |
| PC-7 | V-5 early cap | Iterate `changed.Take(settings.MaxFiles)` with remaining checks intact. Both raw slots are excluded before d or e. | `cap heads` [e.cs] → [] |
| PC-8 | V-5 full tail | Use `MaxListed - 1` only as the listing bound. Keep the full count and compare against literal 50 before indexing. | `listed paths` 50 → 49 |
| PC-9 | V-6 sibling | On sample cache miss go straight to the existing bounded sample read. Both base .cs names are listable, within allowance and uncached. | `sibling reads` 0 → 2 |
| PC-10 | V-7 mixed | Key the group lookup and insertion by rule plus path. Keep the original rule for output. Three distinct in-diff locations evade fingerprint and same-file folds. | `accepted comments` 1 → 3 |
| PC-11 | V-7 mixed | Overwrite the representative with each hit, leaving examples ordered. C also has a real hunk and the recipient still accepts one comment. | `accepted location` src/A.cs:1 → src/C.cs:1 |
| PC-12 | V-8 display | Change the example limit to 6 at collection and rendering. Check presence before the remainder or list. | `sixth example` body contains Type06.cs false → true |
| PC-13 | V-8 storage | Serialize only the first five paths in multi-file detail. The display stays fixed. Decode valid JSON before comparing contents. | `stored paths` length 24 → 5 |
| PC-14 | V-9 rule mask | Make `Applies` return `settings.RuleOn(rule)`. B has a usable anchor and only the per-rule glob excludes it. | `newline paths` A,C → A,B,C |
| PC-15 | V-9 override | Use the global severity on grouped findings. Newline membership stays correct. Only whitespace differs from the default. | `whitespace severity` major → minor |
| PC-16 | V-9 union | Replace the summary numerator with distinct representative count. Both groups point at A. | `affected files` prefix contains 3 of 3 → 1 of 3 |
| PC-17 | V-10 links | Set each check's `FindingIds` to `["C1"]`. The first passes. Read the second check before counting distinct links. | `final-newline link` [C2] → [C1] |
| PC-18 | R-2 LF flip | Use `Line endings` as the singleton line-endings title. Keep the location so the earlier tuple passes. | `finding.Title` Line endings changed LF -> CRLF → Line endings |
| PC-19 | R-1 big head | Pass `int.MaxValue` at the head call only. The 101-character head still fails the local size check, so no base comparison masks the wrong cap. | first cap-80 bounded count 1 → 0, whole reads still empty |
| PC-20 | R-1 binary | Move only the declared-binary skip below the bounded head call. The host invokes the existing read recorder even if the file is then skipped. | `reads.ShouldNotContain(FilePath)` absent → present |
| PC-21 | R-1 missing first | Skip adding the unverified entry for a missing base. No declared violation or stored neighbor can produce a finding. | `Summary.ShouldNotContain` forbidden clean phrase absent → present |
| PC-22 | R-1 refused rename | Continue after recording the unreadable base. The old path throws and the valid CRLF head never reaches evaluation. | `Findings.ShouldHaveSingleItem()` 1 → 0 |
| PC-23 | R-1 inherited newline | Assign null instead of the readable base text **before** `WithFileStyle`. Nulling only the argument to `Evaluate` leaves the own-style override in place and can survive. | projected checks `ShouldBeEmpty` [] → [file-conventions/final-newline] |

Code runs ordinary V/R. Review checks the diff, evidence and recipes before landing.
After confirmed publication the binder must resolve the exact edits, symbols, filters,
assertion sites and preimage/mutant hashes at the operation's verified SHA under the
[mechanical contract](../../mechanical-pc-contract.md). SourceLanding Mutation runs
**all 23** separately, baseline → break/red → restore/green. Force verified builds,
one execution per phase, exits 0/1/0, passes 1/0/1, failures 0/1/0, zero skips.
Only the named assertion counts. Retain fresh phase logs, TRX and restoration proof
in the external evidence root. No snapshot commits or pushes.

### Out of scope

No changes to host adapters, global classification, dedupe, posting policy or historical
threads. Keep HTTP and database integration with rc. CARD-2590 treats repeated checks
against outside writes to owned paths as complexity. The unsupported risk is documented
in [Known issues](#known-issues).

### Cost

- **Ordinary Code floor 22 min** = 11 + 11. Expected execution about 12 min before queues.
  Tests and fixes require different trees. Combining both fixes for green saves one
  additional 11 min budgeted build and filter. No other ordinary rows.
- **Mutation floor 414 min** = 23 × (6 min baseline + 6 min mutant red + 6 min restored
  green). The same project's 11 one-result pairs had median 161.68 s and maximum 315.37 s.
  Provisionally allow 6 min per forced build plus method, fixture and driver. Budget 138 min
  baseline and 276 min red/restore-green. These are separate exact-method phases, never one
  long run. **Combined floors 436 min** before authoring, binding, admission, reruns and reports.

**TestDesign timing check.** The sample uses retained server2 checkpoint `report.json`
metadata deduplicated by run ID. Each green, no-skip row pairs with its successful
timed Review test project build. Rank the sum of their `executedSeconds`, tracking
slot waits and wall separately. Debian 12, 24 cores, analyzers off, 2026-12-16 through
`20261223-124617-695b`. These are execution proxies only.

- Reproduced the original 69 pairs through `20261218-025212-227a`, including the
  [312.48 s paired p95](#performance-budget). Extending to 1–75 results gives 177
  pairs, load 2.61–61.81, nearest-rank p95 264.59 s build, 25.82 s driver and
  285.97 s paired (`20261217-144645-181e`, `0e822d1cc7693ca3da8391df2605c0646da6c760`,
  load 36.39). Slot p95 120/180 s, paired wall p95 570.05 s.
- Of those, 17 rows of 40–75 results include four 73-result rows with this class's
  44 tests. The class-inclusive green pairs took 154.47–291.37 s. The largest was
  `20261219-200707-d930`, `3b852406e4a7257818d1e0ad75d5f12b3bfabb2b`, load 34.55.
  Across the 17, startup/test wall/teardown maxima were 6.81/3.57/1.21 s and driver
  maximum 27.42 s. Use provisional 7/4/1.3 s inside the 30 s driver, with the rest for
  discovery and overhead. Do not sum overlapping class times. No 54-result or exact
  filter row, no comparable Windows sample and little recent warm-build history.
- Retain the larger observed p95 for both CPs. Twice 312.48 s rounds up to **11 min**
  and twice 288.47 s to **10 min**. Use the single-row override below. Driver target
  about 52 s, admission targets 240/360 s inside the independent 21 min wall.
  These refine the earlier estimates. TestDesign imported both rows with minimum 54
  and 11 estimated minutes each. The importer emits 33-minute row defaults, so pass
  the overrides below. The checkpoint tool bootstrap took 66 s separately. Import
  establishes manifest shape only. The shared row/build timeout remains the
  CARD-1404 exception. Windows provisionally inherits the same execution budget.
- For one result, the original 11 pairs still have a maximum of 315.37 s
  (`20261216-204535-45d6`, `c3a5cceaca5f2601ea931affea9bb8008f703768`, load 33.11).
  This small sample supports **6 min per phase** including build and driver as a
  provisional cost. The exact method p95 remains unknown. At 69 forced phases that
  is **414 min**, plus **22 min** for the two Code filters. Expected execution at the
  6 min allowance for each of 71 phases is 426 min. Keep the **436 min** combined
  floor separate from actual wall and admission. No PC build savings assumed. Every phase
  requires a fresh forced build and its own evidence.
- Under CARD-2314/1404 record CP-1 and CP-2, the first three comparable rc samples per
  OS and the first three bound phases per available OS from scheduled runs. Separate
  warm, forced and platform timings. Preserve failed attempts and unknowns with the
  [phase records above](#performance-budget). No additional timing runs. Refer any
  individual selection, row, batch or run over 30 min to Debug.

**R10 and R11.** All ten methods and their internal variants share these answers.

| Questions | Decision |
|---|---|
| 1–3, 9–10 | 0/0/0 children in setup/product/teardown including launchers. At 0.6 s per Windows start the penalty is 0 s on either OS. Assembly hooks isolate the environment once. Seed final blobs and diffs directly. Each parallel test owns services, walk, host, receipts and clock. No shared mutable backend, repeated expensive setup or limiter. |
| 4–6 | One-character violations, two neighbors for a majority, two files to group, 5/6 and 51 at the limits, 24 and 218+3 for the reported counts. Only the clipping case needs long fields. Use fake walk time for workflow timestamps. Immediate in-memory template reads and simple globs fit the unchanged 10 s and 1 s deadlines. Await node completion. No sleeps, speed checks, CLI contracts or command-string assertions. |
| 7–8 | Share each base attribute parse, path decision and bounded sample within its walk. Keep baseline reads distinct. Repeated list membership scans per hit or regrouping per file would approach four times the work on doubled input. Use the sorted walk and per-rule membership once. |
| 11–12 | Two build requests on different SHAs, at most two cold starts, native incremental reuse allowed. Share one build within each tree. One exact class covers all 54 results including the caller witnesses. Combining S2 and S3 saves 11 budgeted minutes. No missing fixture seam or blocking budget gap. |

### Checkpoints

Closed list for Code. Portable Any lane, unpinned. At planning time `GET /api/runner-defaults`
had a global default and `GET /api/session-runners` showed Windows and Linux eligible.
Use default placement. TestDesign should
retain one manifest when adding verification detail. Run CP-1 at S1 and CP-2 only after S2
and S3, each in the assigned worktree at its own pushed, clean HEAD. The checkpoint tool takes
the slots and uses native outputs. Build labels below distinguish the two sources.

```sh
row=CP-1
sha=$(git rev-parse HEAD)
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-2314-file-conventions-comment-cap-plan.md \
  --rows "$row" --expected-source-sha "$sha" --row-timeout 10m \
  --total-timeout 11m --total-timeout-override-reason "CARD-2314 one row at twice 312.48s paired p95" \
  --hard-wall-timeout 21m
```

Set `row=CP-2` for the green tree. On exit 75 run
`scripts/antiphon checkpoints wait --run <run-id> --expected-source-sha "$sha"` until terminal.
Exit 4 means slot timeout and the row did not run. Preserve unedited CHECKPOINT lines, full SHAs,
counts, provenance and failure identities. Require each intended name once in fresh TRX.
At the plan base there is one exact class, 44 unparameterized tests, and no `C2314_` methods.
S1 adds exactly ten. Both rows use the exact full class, with no class-prefix or OR collisions.
Ten new assertion failures alone prove red. Zero tests, extra failures, discovery, build or
fixture errors do not count. Code and Review run `scripts/antiphon evidence-diff --base <task-base>`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.Review.Tests -> bin-c2314-red/` | conventions-red | `/*/Antiphon.Tests.Review/ReviewFileConventionsTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-9, V-10, R-1, R-2 | 54 executed, 10 new assertion failures, 44 passed, 0 skipped | 54 | 11 |
| CP-2 | S2-S3 | `tests/Antiphon.Server.Review.Tests -> bin-c2314-green/` | conventions-green | `/*/Antiphon.Tests.Review/ReviewFileConventionsTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-9, V-10, R-1, R-2 | 54 passed, 0 failed, 0 skipped | 54 | 11 |
