# CARD-2314 — File conventions: exclude snapshot and generated files and aggregate findings per rule

**Confirmed on master `ba296189a7474b67865caabbe439722dfc591226`. Keep open for Plan.** One rule on 218 Verify snapshots and three ordinary files produced **one review with 221 inline comments**. With snapshots explicitly excluded, the three ordinary files still produced three comments.

Antiphon card `fb500e94-aad1-49b8-81f0-a5b083202411` has one revision (dispatch, 2026-12-23) and no verdict. CARD-2296's closing verdict at `f4782d91d1a41b9dc2707f0d911533c2ae02c59e` explicitly left both issues open. CARD-2347 changed how stored line endings are inferred. GitHub #195 added optional globs. CARD-2308 landed bounded reads and unverified-base reporting at `ad9d8781de33200e08271e3d58dc8ddf28d727de`. Both cited commits are ancestors of the measured master.

## Reproduction and verification rows

A temporary, slot-gated probe used the [scripted host](../../tests/Antiphon.Server.Review.Tests/Review/ReviewFileConventionsTests.cs#L593) and [in-memory walk](../../tests/Antiphon.Server.Review.Tests/Review/ReviewPackSizeTests.cs#L523) with an empty store recording `AddFinding`. Round 1 used defaults, a base `.editorconfig` with `[*]` then `insert_final_newline = true`, and added files containing just `x` with matching one-line diffs. The probe ran `CheckAsync` → `CollateAsync` → `VerifyAsync` → `PublishAsync`, saving outputs with `ReviewWalk.ToJson`. The [fake host receipts](../../tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs#L572) count individual comments.

```text
mixed size=3/221 heads=221 findings=221 checks=1 ids=221 collated=221 inlineAnchors=221 dropped=0 kept=221 warnings=0
  mixed added=221 posted=221 reviews=1 comments=221 first=F1/t1 last=F221/t221
```

| Input | Observed | Card expectation or control |
| --- | --- | --- |
| `tests/Case001.verified.txt` through `Case218` alone | Size counted 0. Conventions read 218 heads and posted 218 comments. | Zero findings |
| Add `src/{C,B,A}.cs` to those 218 | All 221 finding bodies identical. Explicit `Exclude=["**/*.verified.*"]` reduced head reads and comments to 3. | One final-newline finding covering A, B and C |
| EF `AppDbContextModelSnapshot.cs`, `View.g.cs`, `__snapshots__/data.snap`, contract fixture `agent-files.json` | Each produced a comment despite Generated or Snapshot classification. | Zero findings |
| Base root `.gitattributes` on separate plain C# paths | Bare `linguist-generated`, `=true`, `=false`, `-linguist-generated` and unmarked each gave one finding. `binary` gave zero reads and findings. | Positive markers excluded. Negative and unmarked files remain eligible. |
| 24 ordinary files in reverse order | One check, 24 IDs, 24 comments, ordered Type01 to Type24 | One finding with count 24 and bounded file examples |
| A, B and C with `x ` and trimming enabled | Six comments across two rules. Excluding B for newline only left two Minor newline and three Major whitespace violations with a severity override. | Two findings with independent counts and severities |
| Single file, inherited violation (`y` → `x`), missing base on edit | Respectively one comment, zero comments, one comment plus one unverified warning | Existing controls |

The slot-gated `ReviewFileConventionsTests` class passed 44/44 with no skips on the measured SHA. The 12 scenarios used synthetic blobs. The mixed case reconstructs the counts reported in CARD-2296 / GitHub #149. The original PR's other three paths and live host acceptance remain unverified.

## Mechanism

- [Sizing](../../server/Application/Review/ReviewSize.cs#L116) uses [class globs](../../server/Application/Review/ReviewFileClassifier.cs#L33). [CheckAsync](../../server/Application/Review/ReviewFileConventions.cs#L484) independently sorts non-deletions and takes `MaxFiles` before the [default-empty exclusions](../../server/Application/Settings/ReviewPolicySettings.cs#L1765). At cap 2, `a.verified.txt` and `b.verified.txt` occupied both slots and `NotChecked.Paths` held `c.cs`. The [base root reader](../../server/Application/Review/ReviewFileConventions.cs#L695) passes attributes to [GitAttributesFor](../../server/Application/Review/ReviewFileConventionSources.cs#L181), which interprets text, binary and EOL only.
- [Added files have no inherited newline violation](../../server/Application/Review/ReviewFileConventions.cs#L138). [Each surviving file/rule gets an anchored finding](../../server/Application/Review/ReviewFileConventions.cs#L559). Grouping at lines 564–569 collects IDs and formats the summary. Line 596 returns every finding. [Collation keys](../../server/Application/Review/Execution/ReviewReviewSteps.cs#L1188) include the [file and anchor](../../server/Application/Review/Execution/ReviewReviewSteps.cs#L2449) as well as the rule. [Verification keeps deterministic findings](../../server/Application/Review/Execution/ReviewReviewSteps.cs#L1561) and [publish creates a comment per inline row](../../server/Application/Review/Execution/ReviewReviewSteps.cs#L2176).

The probe classified `tests/Antiphon.Agents.Pty.Tests/golden/claude-turn.golden.txt` as Test and `contracts/api.snapshot.json` as Config. Both produced findings. Exact golden and contract naming coverage, the example limit and whether exclusions consume the cap remain unspecified.

[Server ownership](../../server/Antiphon.Server.csproj#L142) means SERVER restart on [activation of the containing rc](../orchestration-loop.md#L712). No runner rollout or migration. This report requires no restart.

## Not done, noted

Limit the change to convention admission for snapshot/generated paths and positive base attributes, then report eligible violations once per rule with a count and bounded examples.
