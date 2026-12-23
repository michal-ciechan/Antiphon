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

### Cost

- **Ordinary Code floor 22 min** = 11 + 11. Expected execution about 12 min before queues.
  Tests and fixes require different trees. Combining both fixes for green saves one
  additional 11 min budgeted build and filter. No other ordinary rows.
- **Mutation floor 414 min** = 23 × (6 min baseline + 6 min mutant red + 6 min restored
  green). The same project's 11 one-result pairs had median 161.68 s and maximum 315.37 s.
  Provisionally allow 6 min per forced build plus method, fixture and driver. Budget 138 min
  baseline and 276 min red/restore-green. These are separate exact-method phases, never one
  long run. **Combined floors 436 min** before authoring, binding, admission, reruns and reports.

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
