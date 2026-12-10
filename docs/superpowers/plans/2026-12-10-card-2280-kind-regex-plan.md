# CARD-2280 kind: regex — one deterministic check over raw added lines

Base `8682a5129e4af9c3f72847bf07b6458f398c0d34` (`fix(CARD-2241): launch grok reviews with permission-mode dontAsk`). Investigation `72b07dfc113c4c62c152931a234942a2219fdf6a` (`docs/investigations/2026-12-10-card-2280-file-conventions.md`). GitHub #142 is still open (`status:review`). Items 1 and 2 of that issue are on this base (`dfb484910f187f4eb006304b2b4d45caa3d57634`, `4f006825a251ceabe1e7532727e5fe4945a54d76`). This plan is item 3 only.

Complexity S. One check kind, one pure matcher, one workflow node beside `conventions`, and the existing collate / simple-change / verify branches extended by one group. No schema, no route, no client bundle, no `ICodeHost` method.

`GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this runner (connection refused on port 17202). The checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

No session waits for input, so the parking release question does not apply (CARD-1083).

## Decisions

D-1. `kind: regex` runs as its own code step, node id `regex-checks`, `run: RegexChecks`, `onFailure: continue`, in the intake section, on the edge `fix-verify -> conventions -> regex-checks -> simple-change`. It runs on every path, including simple, because it sits before `simple-change`. The step owner is `ReviewRegexChecks` (`Step = "RegexChecks"`, `Group = "regex-checks"`), registered next to `FileConventions` in `ReviewWorkflowSteps` (the conventions registration is `server/Application/Review/Workflows/ReviewWorkflowSteps.cs:83`).

Rejected: fold the matcher into `ReviewFileConventions.CheckAsync`. That step is the policy object `Review:Policy:FileConventions` (`Enabled: false` returns at `ReviewFileConventions.cs:479-480` before any read). A team that turns conventions off would lose custom patterns. Convention findings use check ids `file-conventions/<rule>` and the group `file-conventions`. A catalogue check has its own id, severity, triggers and status. The two inputs differ: conventions reads whole files at base and head; regex reads added lines of the diff.

Rejected: run it inside select or review. Those nodes run only after `simple-change[normal]` (`pr-review.yaml:46`). A hit would never force the normal path. GitHub #141 is the companion defect that simple-change ignores raw-text changes; this check exists so a raw-text hit still takes the normal review.

D-2. The pattern and its kind live in the check front matter, parsed by `ReviewCheckParser` onto init-only fields of `ReviewCheck` (the positional constructor at `ReviewCheck.cs:24-37` stays source-compatible):

```yaml
---
id: no-cr
title: No CR on added lines
severity: minor
kind: regex
pattern: '\r$'
status: active
triggers: { globs: ["**/*.yaml"] }
---
# @humans: Why this check exists
CRLF in a committed blob is invisible in the reviewer diff.
```

`kind` absent or `model` is today's check (`ReviewCheck.ModelKind = "model"`). `kind: regex` stores `ReviewCheck.RegexKind = "regex"` and the pattern string. YAML single quotes keep the backslash, so `'\r$'` is the .NET pattern CR-at-end. The markdown body is not the pattern. An optional `@humans` section is still the finding rationale (`ReviewCheck.HumansWhy`). There is no `@model` section requirement: the parser's warning at `ReviewCheckParser.cs:118-119` is suppressed for this kind. An `@model` section on a regex check is a warning that it is ignored.

`model:` together with `kind: regex` is a parse error. `pattern` on a model check is a parse error. An unknown `kind` is a parse error naming `model` and `regex`. `kind` is matched ignoring case and stored lowercase. `pattern` is required, non-whitespace, at most `PatternMaxChars` (1024).

`PromptHash` for a regex check is the hash of `kind: regex`, the pattern, and any `@model` sections. Editing the pattern changes the hash. Editing `@humans` does not. Model checks keep today's hash (`ReviewCheckParser.PromptHash`, `ReviewCheckParser.cs:225-231`), so `ReviewCheckParserTests.The_prompt_hash_covers_model_sections_only` stays green. The anchored-patch reparse at `ReviewCheckCatalogue.cs:261-268` must copy `Kind`, `Pattern` and the compiled pattern along with `Sections` and `PromptHash`.

Rejected: the issue's phrase "whose body is a pattern". The brief asks for front matter, the body is already audience sections, and a pattern in the body collides with `@humans` text.

Rejected: a `checks.patch.yaml` field for `pattern`. `ReviewCheckFieldPatch` (`ReviewChecksPatch.cs:9-10`) changes severity, requiresHuman, status, model and triggers. A different pattern is a replacement check file, which layering already does by id. Unknown patch keys already fail.

D-3. The pattern is compiled when the check is parsed, which is catalogue load (`ReviewCheckCatalogue.Add` at `ReviewCheckCatalogue.cs:455-459` already appends parse errors and omits the check). Compilation is:

```csharp
new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))
```

.NET 9 accepts that pair. `Regex.ValidateOptions` rejects `NonBacktracking` combined with `ECMAScript` or `RightToLeft` only, and the `NonBacktracking` branch builds `SymbolicRegexRunnerFactory` with the timeout (`dotnet/runtime` `release/9.0` `Regex.cs`, internal constructor and `ValidateOptions`). The timeout is the same 100ms this repo already passes to `Regex` in `src/Antiphon.HostCleanup/Diagnostics/FileUseCapture.cs`. The compiled value is an init-only `[JsonIgnore]` property. It is not part of the positional record and it is not serialized.

A pattern the non-backtracking engine rejects (backreferences, lookaround, and the other constructs that throw `NotSupportedException`, including an automata over `NotSupported_NonBacktrackingUnsafeSize`) is a parse error. The error text includes the check source path and the exception message. The check is omitted. That is fail closed: a broken pattern is not treated as "no match", and it is not executed on the backtracking engine. There is no per-check option to turn `NonBacktracking` off.

Each added line longer than `AddedLineMaxChars` (8192) is not matched. The runtime remarks on `Regex.MatchTimeout` say a non-backtracking implementation may still do O(N×M) work (N the input length, M the pattern length). The 1024 cap and the 8192 cap bound that product; the 100ms timeout is the wall clock per line. A `RegexMatchTimeoutException` on one line counts that line as not matched and does not fail the step.

No new host-startup validator. Instance and repo checks are already parsed at catalogue load, not by an `IValidateOptions` pass. A bad pattern joins `ReviewCheckSet.Problems`, which select already prints (`ReviewSelectionSteps.cs` summary around the problems line).

Rejected: backtracking plus a timeout and no `NonBacktracking`. That reopens catastrophic backtracking inside the timeout window. Rejected: `NonBacktracking` with no timeout and no length cap. The engine is not a licence to scan a multi-megabyte added line.

D-4. One finding per active check per file, on the first matching added line. Later matching added lines in that file do not add findings. The body says how many added lines in the file matched (`2 added lines match; anchored to the first`).

The finding is an `AbfFinding`: `Check` is the check id (no `file-conventions/` prefix), `Severity` is `check.Severity.ToString().ToLowerInvariant()` (`minor`, `major`, `blocker`, `nit`), `Confidence` is 1, `File` is the new path, `Line` is the new-file line number, `Lines` is that same line, `Anchor` is the matching line's text after `Trim` (trim drops the trailing CR so collate can locate the line), `Title` is the check title, `Body` is the match sentence plus `HumansWhy` when the check has one, `Flags` are the check's flags (so a bypass flag still reaches publish). The collate group is `regex-checks`.

Raw added lines come from a pure `ReviewRegexChecks.AddedLines(string diff)`. Split on `\n` only. When every non-empty row ends with `\r`, the diff's own separators are CRLF and one trailing `\r` is stripped from each row. A file CR then remains. `ReviewDiffAnchors.Lines` (`ReviewDiffAnchors.cs:157`) replaces `\r\n` with `\n` and would delete the CR this check exists to see, so the matcher does not call it. An added line starts with `+` and does not start with `+++`. Context lines, removed lines, hunk headers, and `\ No newline at end of file` are not added lines. The line number follows `@@ -a,b +c,d @@` the same way `AuthorHunk.AddedLines` does (`ReviewAuthorChange.cs:12-21`): increment on `+` and ` `, not on `-`. The path is the `+++ b/<path>` path, with the `diff --git` ` b/` fallback, the same rule as `ReviewDiffAnchors.Sections` (`ReviewDiffAnchors.cs:31-41`) applied to the separator-normalized rows. `+++ /dev/null` has no added lines. A binary section has no `+` content lines and produces no finding.

The step calls `walk.DiffAsync(walk.WholeRange)` (the whole PR, the same range `FileConventions` uses at `ReviewFileConventions.cs:483`). Null (the host said the diff is too large) yields no findings and a summary that says so. A `CodeHostException` is caught, yields no findings, and is a warning. The node returns `NodeResult.Ok` with a null outcome so a missing diff does not fail the review. Files are taken in diff order, at most `MaxFiles` (300). Each file contributes at most `MaxAddedLinesPerFile` (2000) added lines; the rest are counted in the summary and not matched. Those four numbers are constants on `ReviewRegexChecks`, not `Review:Policy` fields.

Rejected: one finding per matching line. The brief asks for the first matching added line, and conventions already post one finding per file and rule.

D-5. A regex finding forces the normal path, and the verifier does not ask about it.

`SimpleChangeAsync` (`ReviewIntakeSteps.cs:204-210`) today returns normal when the conventions output has findings. Move that decision into `internal static string? ReviewIntakeSteps.DeterministicNormalReason(ReviewerOutput? conventions, ReviewerOutput? regex)`. Conventions findings win and keep today's sentence and the broken token `file conventions`, including the three-title cap, so `ReviewEndToEndApiTests.FileConventions` stays on the same text. Regex-only findings return `{n} regex findings ({file}: {title}, ...): the normal review` and the broken token `regex checks`. No findings returns null and simple-change continues as it does today.

Collate (`ReviewReviewSteps.cs:610-649`) joins the regex output the same way it joins conventions: locate by line, then `outputs.Add((ReviewRegexChecks.Group, ...))`. Verify (`ReviewReviewSteps.cs:868-875`) treats `file-conventions` and `regex-checks` as deterministic. `internal static bool ReviewReviewSteps.IsDeterministicGroup(string group)` is that predicate. Conventions-only keeps the existing summary sentence `N file-convention findings kept without verification`. Regex-only says `N regex findings kept without verification`. Both say `N deterministic findings kept without verification`. The semantic-fold exclusion at `ReviewReviewSteps.cs:769-770` also excludes `regex-checks`, so those findings are not sent to the cheap completion.

Select (`ReviewSelectionSteps.cs:132-149`) skips every check with `kind: regex` before the round bar and before the applies question, active and shadow alike. `internal static bool ReviewSelectionSteps.EvaluatedInCode(ReviewCheck check)` is that predicate. The selection record reason is `kind regex: evaluated in code by regex-checks, no model call`, and the check is not selected. The regex step itself does not apply the round bar; publish already drops findings below the bar.

`requiresHuman` is consulted for selected checks only (`ReviewDecideSteps.cs:175-180`). Regex checks are not selected, so `NeedsHumanApproval` also loads the catalogue checks whose ids are on the regex step's findings and, when `RequiresHuman` is true, adds the same reason `check {id} requires a human`. A hit forces the normal path, so this decide node still runs.

Only `status: active` is evaluated. Shadow, candidate, retired and disabled regex checks are counted in the step summary and produce no findings. Shadow measurement (GitHub #210) is the model fan-out. A regex check has no model call, and this slice does not add a shadow channel. They are not posted and they do not force the normal path.

Rejected: letting select ask a model whether a regex check applies. The kind is evaluated in code with no model call.

D-6. Path scope reuses the check's triggers. Empty triggers scan every file that has added lines. Otherwise a file is in scope when any of these is true: a `triggers.globs` entry matches the path (`Matcher`, `StringComparison.OrdinalIgnoreCase`, the same call select uses at `ReviewSelectionSteps.cs:743-746`), the extension's language is in `triggers.languages` (the same extension map at `ReviewSelectionSteps.cs:101-107`), or an added line of that file contains a `triggers.symbols` entry (`StringComparison.Ordinal`). That is OR per file, the same "any trigger" rule as `ReviewSelectionSteps.Trigger` (`ReviewSelectionSteps.cs:730-755`), narrowed to the file being scanned. A symbol in file A does not put file B in scope.

`triggers.tags` are assigned at categorise, which runs after this step. A regex check whose only triggers are tags is a parse error: `kind regex cannot be scoped by tags alone; tags are known only after categorise`. Tags alongside a glob, language or symbol are a warning and do not affect scope.

Rejected: a second glob field. `triggers.globs` is already the path scope.

D-7. Restart the server so the process loads the new step and the new embedded graph. `ReviewWorkflowService` holds the default workflow in a `Lazy` built from `ReviewWorkflowYaml.LoadDefault` (`ReviewWorkflowService.cs:30`). No EF migration. A run that already stored the previous graph is not rewritten.

The worked example `docs/features/012-review-engine/examples/pr-review-with-overview.yaml` stays identical to the embedded default apart from the three Prompt-node differences named in its header. It gains the same node, section entry and edge. `ReviewWorkflowValidatorTests.C2110_worked_example_validates_with_and_without_the_prompt_node` compares the stripped example to `LoadDefault`.

## Ground truth

| What the card assumes | What the code does on `8682a5129` |
|---|---|
| A deterministic conventions node and a per-check model field are still to build | Both are on this base. `pr-review.yaml:45` is `fix-verify -> conventions -> simple-change`. `ReviewCheck.Model` is the #143 field (`ReviewCheck.cs:45-49`). Do not redo them. |
| `kind: regex` is a pattern over raw added lines, evaluated in code | `getting-started.md:2321` says it is not built. `ReviewCheck` has no kind. `ReviewCheckParser` reads `id`, `title`, `severity`, `status`, `requiresHuman`, `triggers`, `model`, `flags`, `relatedFiles`, `category`, `group` (`ReviewCheckParser.cs:53-142`). |
| A convention hit is not a simple change, and the verifier does not ask about it | `ReviewIntakeSteps.cs:204-210` returns normal when conventions findings exist. `ReviewReviewSteps.cs:868-875` keeps group `file-conventions` without a verifier question. |
| Checks already have path scope | `triggers.globs`, `languages`, `tags`, `symbols` (`ReviewCheck.cs:9-17`). Select ORs them (`ReviewSelectionSteps.cs:730-755`). Tags need categorise, which is after simple-change. |
| Invalid configuration fails closed with a readable error | A check that does not parse is omitted and the error is stored on the catalogue (`ReviewCheckCatalogue.cs:455-459`). Select prints those problems. There is no separate startup crash for a bad check file. |
| The diff text still contains a file CR | `git diff` and the GitHub diff media type separate records with LF and leave a file CR on the line. `ReviewDiffAnchors.Lines` strips `\r\n` and cannot be the matcher. |
| .NET 9 can compile `NonBacktracking` with a match timeout | The .NET 9 constructor does. `NonBacktracking` plus `ECMAScript` or `RightToLeft` throws. Backreferences and lookaround throw at parse. |

## Exact behaviour

Given the diff (LF separators, one file CR on the first added line):

```text
diff --git a/src/values.yaml b/src/values.yaml
--- a/src/values.yaml
+++ b/src/values.yaml
@@ -1,2 +1,3 @@
 line: one
+image: tag<CR>
+ok: true
```

and an active check `no-cr` / `minor` / `pattern: '\r$'` with no triggers, the step returns one finding: file `src/values.yaml`, line 2, check `no-cr`, severity `minor`, confidence 1. The second added line does not add a finding. A context line or a removed line ending in CR does not match. The same bytes with CRLF separators and no file CR do not match. The same bytes with a file CR and CRLF separators (content CR plus separator CR) match once.

No active regex check, a null diff, or a diff the host refuses: zero findings, node succeeded, outcome null, simple-change unchanged. An active check whose triggers miss the file: zero findings for that file. `status` other than `active`: not evaluated.

## Slices

S1. Red witness. Add `tests/Antiphon.Tests/Review/ReviewRegexCheckTests.cs`, `[Category("Unit")]`, namespace `Antiphon.Tests.Review`, with the one method `cr_at_end_of_an_added_line_is_one_finding_on_that_line`. Add init-only `Kind` (default `model`) and `Pattern` (default null) on `ReviewCheck`. Add `ReviewRegexChecks.Evaluate(string diff, IReadOnlyList<ReviewCheck> checks)` returning a `ReviewerOutput` with an empty finding list. The test builds the `no-cr` check in memory (`Kind` regex, `Pattern` `"\\r$"`) and calls `Evaluate` with the diff above, written as an ordinary C# string so `\r` is a CR (a raw string would keep the backslash). Commit this red. The production parser and the workflow stay as they are, so the existing workflow tests stay green.

The failing assertion, on the empty stub, is:

```csharp
output.Findings.ShouldHaveSingleItem();
```

Shouldly fails that with an empty list. After S2 the same assertion passes and the single finding's `File` is `src/values.yaml`, `Line` is 2, `Check` is `no-cr`, and `Severity` is `minor`. A passing CP-1 is a stub.

S2. Replace the stub. Parser and compile (D-2, D-3). `AddedLines` and `Evaluate` (D-4, D-6) including the file, line and pattern caps. `CheckAsync` on `ReviewRegexChecks`, reading `walk.ChecksAsync` and `walk.DiffAsync(walk.WholeRange)`. Register the step. Edit both workflow yaml files (intake node list, the node, the edge `conventions -> regex-checks -> simple-change`). `DeterministicNormalReason`, the collate join, `IsDeterministicGroup`, the semantic-fold exclusion, `EvaluatedInCode` at the top of the select loop, and the `requiresHuman` lookup in `NeedsHumanApproval`. Copy `Kind`, `Pattern` and the compiled pattern in the catalogue reparse. Replace `getting-started.md:2321` with this contract and add `kind` and `pattern` to the field list at `getting-started.md:2602-2615`. Update the graph pins listed under existing tests. Add the other 17 methods of `ReviewRegexCheckTests`. Commit green.

`ReviewRegexCheckTests` methods, 18 `[Test]` methods, no `[Arguments]` rows:

1. `cr_at_end_of_an_added_line_is_one_finding_on_that_line` — the S1 witness.
2. `lf_added_line_is_not_a_finding` — the same diff with LF content, zero findings.
3. `removed_and_context_lines_are_not_scanned` — a context line and a removed line end in CR, the only added line does not, zero findings.
4. `crlf_separators_do_not_count_as_a_file_cr` — every row ends in the separator CR, content is LF, zero findings.
5. `file_cr_still_matches_when_the_diff_separators_are_crlf` — content CR plus separator CR, one finding.
6. `first_matching_added_line_is_the_anchor_and_the_body_counts_the_rest` — two matching added lines, one finding, `Line` is the first, the body contains `2 added lines`.
7. `glob_limits_which_files_are_scanned` — `triggers.globs` is `**/*.yaml`, a `.cs` hunk that matches the pattern produces nothing, the yaml hunk produces one finding.
8. `symbol_trigger_matches_only_the_file_whose_added_lines_contain_it` — `triggers.symbols` is `image:`, only the file whose added lines contain that text is scanned.
9. `kind_regex_stores_the_pattern` — parse the front matter above, errors empty, `Kind` is `regex`, `Pattern` is `"\\r$"`, the compiled pattern matches `"x\r"`, editing the pattern changes `PromptHash`, editing the `@humans` body does not, and there is no "no @model section" warning.
10. `invalid_pattern_is_refused_at_parse` — pattern `(a)\1`, `Check` is null, the error contains the source path and says the pattern is not usable.
11. `pattern_over_1024_characters_is_refused` — 1025 `a` characters, `Check` is null, the error names 1024.
12. `tag_only_triggers_are_refused` — `triggers: { tags: [security] }` and `kind: regex`, `Check` is null.
13. `model_with_kind_regex_is_refused` — `kind: regex` and `model: { tier: cheap }`, `Check` is null. A second assertion in this method: `pattern` on a model check is also an error.
14. `absent_kind_stays_a_model_check` — the existing CHK-0142 shape parses, `Kind` is `model`, `Pattern` is null, errors empty.
15. `shadow_status_is_not_evaluated` — the same CR diff with `status: shadow`, zero findings.
16. `line_over_8192_characters_is_not_matched` — one added line of 8193 `a` characters plus a trailing CR, zero findings, and the summary names the 8192 cap.
17. `deterministic_findings_take_the_normal_path` — `DeterministicNormalReason` with only conventions findings returns the existing file-convention sentence and is what simple-change treats as normal; with only regex findings it returns the regex sentence and the broken token `regex checks`; with neither it returns null; with both, the conventions sentence wins.
18. `regex_group_skips_the_verifier_and_is_not_a_model_candidate` — `IsDeterministicGroup("regex-checks")` and `IsDeterministicGroup("file-conventions")` are true, `IsDeterministicGroup("reviewer")` is false, `EvaluatedInCode` is true for a regex check and false for a model check.

## Checkpoints

Code runs CP-1 on the S1 commit and CP-2 on the S2 commit, each through the checkpoint tool in this worktree with `--expected-source-sha` set to that commit. Lane is Unit. One isolated build and one filter per row. The imported table is the single `### Checkpoints` under Verification design. The rows below are the proposed roster that table adopts.

### Proposed checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2280-red/` | red | `/*/*/ReviewRegexCheckTests/cr_at_end_of_an_added_line_is_one_finding_on_that_line` | D-4 red witness | 1 failed, 0 passed | 1 | 8 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2280-green/` | green | `/*/*/(ReviewRegexCheckTests*)\|(ReviewFileConventionsTests*)\|(ReviewWorkflowValidatorTests*)\|(ReviewWorkflowOverlayTests*)\|(ReviewLayerBundleTests*)/*` | D-1 through D-6 | 97 passed, 0 failed | 97 | 10 |

CP-1 is red only while `Evaluate` returns no findings. CP-2's 97 is 18 new methods plus the existing counts on this base: `ReviewFileConventionsTests` 40, `ReviewWorkflowValidatorTests` 19 (14 in the main file, 5 in `ReviewWorkflowValidatorTests.Publish.cs`), `ReviewWorkflowOverlayTests` 14, `ReviewLayerBundleTests` 6. None of those classes use `[Arguments]`. The filter operands are parenthesized and each ends with `*`, so `ReviewFileConventionsTests` does not select another class. A pipe inside the table cell is escaped as the checkpoint importer requires.

### Cost

Ordinary Code floor is 8 + 10 = 18 minutes.

## Performance budget

Selection is the CP-2 filter: five Unit classes, one project `tests/Antiphon.Tests`, no sibling project, no AppHost, no container, no migration, no network, no process spawn. Each new test builds strings and calls a pure function, or loads the embedded workflow. There is no per-test setup owner and no shared fixture. Data preparation, host startup, snapshot restore and teardown beyond the test host do not apply. No new `[Timeout]`. No `ParallelLimiter`.

The row cost is the `tests/Antiphon.Tests` compile. This dispatch did not remeasure it. The cited sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: about 217 seconds, about 176 seconds with analyzers off, on that investigation's host, not a p95 of this host. Execution of these in-memory cases is treated as under a minute on top of the compile. EstimatedMinutes 8 on CP-1 is about twice that 217-second sample. EstimatedMinutes 10 on CP-2 is that same compile plus the 97 cases. Provisional until CP-1 records a receipt. Slot wait and BUILD SLOT time stay outside those minutes. The checkpoint importer's derived row timeout is `max(15, 3 * EstimatedMinutes)`: 24 minutes for CP-1 and 30 minutes for CP-2. That 3× is the importer default. The R5 budget remains 8 and 10 minutes. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt rather than a larger estimate.

Record the checkpoint TRX, phase lines and slot lines under the row's results root. No external-call span. The new assertions compare finding fields and Shouldly collections. They do not assert exact text of an `AppendLine` or `Environment.NewLine` product.

## Existing tests affected

No migration, public DTO, route, operation label, remote script or statement budget. CARD-1782 has nothing to add for those kinds. Code runs `scripts/antiphon impacted-classes --range <base>..<tip>` once, read-only, and does not add a checkpoint row for it. That command is unlisted because it is a lookup, not a build or a test run.

Graph pins that change in S2, and are inside CP-2:

- `ReviewWorkflowValidatorTests.cs:178` node count 28 becomes 29. Lines 183-185 gain `regex-checks` between `conventions` and `simple-change`.
- `ReviewFileConventionsTests.cs:811` expects `conventions -> simple-change`. It becomes `conventions -> regex-checks` and `regex-checks -> simple-change`.
- `ReviewLayerBundleTests.cs:85` skips `conventions` and expects `fix-verify -> simple-change`. The successor of `conventions` is now `regex-checks`, so the edge lands on `regex-checks`.
- `ReviewWorkflowOverlayTests.cs:326`, `:351` and `:357` name the skip successor `simple-change`. That successor becomes `regex-checks`.
- `docs/features/012-review-engine/examples/pr-review-with-overview.yaml:12`, `:20` and `:71` gain the same section entry, node and edge as `pr-review.yaml:11`, `:19` and `:45`. The example header's three Prompt-node differences stay the only differences.

`ReviewEndToEndApiTests` pins the executed node list and is Integration (`[Category("Integration")]`, shared Postgres factory, on the order of 99 tests). S2 inserts `("regex-checks", "Succeeded", null)` immediately after each `("conventions", "Succeeded", null)` in:

- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:149`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:287`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:327`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.SimpleChange.cs:52`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.SimpleChange.cs:109`

Code re-greps `("conventions", "Succeeded"` and updates every hit. Those edits are not a checkpoint row: the class needs the web host and Postgres, and the node order they guard is the same fact CP-2's workflow tests pin. The outcome of the new node is null, matching conventions when nothing is found. A missed tuple is an rc failure, not a silent pass.

Files this slice does not edit: `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier.cs`, `ReviewThreadSync.cs`, `ICodeHost.cs`, and `ReviewService.cs` (`RefreshAsync`, `RequestRoundAsync`, `DecideAsync`, `SyncThreadsAsync`). The step uses the existing `DiffAsync` and `ChecksAsync` on the walk.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. The three controls run one at a time, restored between them. Each red and each green is one method:

`dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewRegexCheckTests/<method>'`

through `scripts/antiphon build-slot` for a hand run, or the checkpoint row form when SourceLanding binds a receipt. A build or fixture error is not a positive-control red. The red is that one test failing. Restore the source before the green run. Do not batch them: PC-1 and PC-2 edit `ReviewRegexChecks`.

- **PC-1, added-line predicate.** In `AddedLines`, treat a context line (leading space) as an added line. Red: `removed_and_context_lines_are_not_scanned` fails because the context line ending in CR becomes a finding (`ShouldBeEmpty` receives one). Restore. Green: zero findings.
- **PC-2, raw CR.** Strip a trailing `\r` from the added line before `IsMatch`. Red: `cr_at_end_of_an_added_line_is_one_finding_on_that_line` fails because `ShouldHaveSingleItem` receives an empty list. Restore. Green: one finding on line 2.
- **PC-3, refuse a bad pattern.** Return the check without compiling. Red: `invalid_pattern_is_refused_at_parse` fails because `result.Check.ShouldBeNull()` receives a check. Restore. Green: `Check` is null and the error names the source path.

## Restart and migration

Restart the server after land so the lazy default workflow and the `RegexChecks` registration load. No database migration. In-flight runs that already stored the previous graph keep it until they load a graph again. A repo that extends `pr-review` inherits the node. A repo that copied the old graph does not, until that copy gains `regex-checks`. That is the same adoption conventions had.

## Risks

A pattern that needs a backreference or a lookahead is refused at catalogue load. That is D-3. The team rewrites the pattern. The step does not fall back to the backtracking engine.

`ReviewDiffAnchors` still strips CR when it locates an anchor. The finding's anchor is the trimmed line text, and collate locates by line number first (`ReviewReviewSteps.cs:616`), so the posted line stays the matching added line.

Skipping `conventions` in an overlay now lands on `regex-checks`, not on `simple-change`. The three tests named above are the pins. An overlay that skipped `conventions` in order to skip every deterministic text check must also skip `regex-checks`.

## Verification design

Appended to the plan above. The fix slices and the 18 `[Test]` methods stay as S1 and S2 wrote them. Safety oracles the slice names inside `Evaluate`, the parser, the catalogue reparse, or `CheckAsync` are further arrangements in those methods, so the executed count stays 18 and CP-2 Min stays 97. Every new method is `[Category("Unit")]`. None is Slow and none is Integration. Every positive-control payload is unbound until Code lands the production text: binding required after Code. Classification until then is `higher-tier-required` / `binding-missing`. No control has run. Code runs V/R. Review judges the recipes before land. SourceLanding Mutation runs every variant after land, one variant at a time, method-scoped.

### Inspection

- Plan decisions D-1 through D-7, the 18 methods, and the proposed checkpoint rows. Boundaries map to V-1 through V-14 and R-1 through R-7.
- `ReviewCheck` positional constructor (`ReviewCheck.cs:24-37`) stays source-compatible. `Kind`, `Pattern`, and `CompiledPattern` are the init-only fields this design asserts. `ReviewCheckParser.Parse` (`ReviewCheckParser.cs:26-144`) and `PromptHash` (`:225-231`) are the parse boundary for V-5 through V-9 and R-4.
- `ReviewCheckCatalogue.Add` (`ReviewCheckCatalogue.cs:454-459`) omits a null `Check` and stores the errors. `LoadLocal` is the catalogue-load boundary for V-7. `CheckPromptPatcher.ApplyLayer` (`:261-270`) is the reparse boundary for V-6: today's `with` copies `Sections` and `PromptHash` only.
- `ReviewWalk.DiffAsync` (`ReviewWalk.cs:805-817`) returns null for `CodeHostFailureKind.TooLarge` and lets every other `CodeHostException` propagate. That split is V-13 and V-14.
- `ReviewIntakeSteps.SimpleChangeAsync` (`ReviewIntakeSteps.cs:204-210`) is the conventions return V-11 replaces with `DeterministicNormalReason`. `ReviewReviewSteps` verify (`:868-875`) and semantic fold (`:769-770`) are V-12. `ReviewSelectionSteps.SelectChecksAsync` (`:132-149`) is the loop `EvaluatedInCode` enters.
- Nearest fixtures: `ReviewCheckParserTests` (the CHK-0142 text and `The_prompt_hash_covers_model_sections_only`), `ReviewPromptPatchTests.Check_patches_apply_by_section_anchor_in_layer_order_and_a_template_copy_replaces_what_is_below_it` (bundle `LoadAsync`), `ReviewFileConventionsTests.CheckAsync` (scripted walk), `ReviewEndToEndFakes.ScriptedCodeHost.DiffFailure`.
- `ReviewDiffAnchors.Lines` (`ReviewDiffAnchors.cs:157`) replaces `\r\n` with `\n`. The matcher does not call it. That exclusion is R-2 and R-3.

### Delivery inventory

None. The step runs inside the existing walk and returns `NodeResult`. There is no new queue, producer, persistence boundary, or recovery path, and no session input. A `UserPrompt` transcript does not apply. `NodeResult.Ok` plus `ReviewWalk.Warnings` is the in-process receipt for a missing diff.

### Red witness

Confirmed. On the S1 commit, `ReviewRegexChecks.Evaluate` returns a `ReviewerOutput` with an empty finding list. The first assertion in `cr_at_end_of_an_added_line_is_one_finding_on_that_line` is `output.Findings.ShouldHaveSingleItem()`. Shouldly fails that empty collection. The diff is an ordinary C# string, so `\r` is a CR. `File`, `Line`, `Check`, and `Severity` are asserted only after `ShouldHaveSingleItem`, and the empty stub does not reach them. A green CP-1 on the S1 commit is a stub. CP-1 runs only on that commit. CP-2, on the S2 commit, is the green run of the same method.

### Recipe

Pure arrangements call `Evaluate` or `ReviewCheckParser.Parse` with hand-written strings. Zero child processes. The reparse arrangement follows `ReviewPromptPatchTests`: `ScriptedCodeHost`, two bundles, `LoadAsync`, an `@append` of the `@humans` section so the pattern bytes in the file stay `\r$`. The node arrangements follow `ReviewFileConventionsTests.CheckAsync`: `ScriptedCodeHost`, `CanReadFiles` false, `ReviewCheckCatalogue` registered, `IncludeSeeds` false, empty instance path, no config-bundle stamp. `DiffFailure` throws. `ChecksAsync` must return before `DiffAsync`. A missing catalogue service is a fixture failure, not the red.

Variants are one case each unless a row below names v1, v2, or v3. The oracle is the assertion named on that row. Reachability: earlier assertions in the same method stay green, so the named assertion is the one Mutation records. Classification of every new method is Unit.

### Proves it works now

| ID | Behaviour | Layer and method | Expected |
|---|---|---|---|
| V-1 | CR at the end of the first added line | `Evaluate` / `cr_at_end_of_an_added_line_is_one_finding_on_that_line` | One finding. `File` `src/values.yaml`, `Line` 2, `Check` `no-cr`, `Severity` `minor`, `Confidence` 1. |
| V-2 | File CR with CRLF separators | `Evaluate` / `file_cr_still_matches_when_the_diff_separators_are_crlf` | One finding. |
| V-3 | Two matching added lines in one file | `Evaluate` / `first_matching_added_line_is_the_anchor_and_the_body_counts_the_rest` | One finding. `Line` is the first match. Body contains `2 added lines`. |
| V-4 | Glob and symbol scope | `glob_limits_which_files_are_scanned`, `symbol_trigger_matches_only_the_file_whose_added_lines_contain_it` | The yaml hunk, or the file whose added lines contain `image:`, has one finding. The other file has none. |
| V-5 | Parse, compile, hash | `kind_regex_stores_the_pattern` | `Kind` is `regex`, `Pattern` is `\r$`, `CompiledPattern` matches `x\r`, options include `NonBacktracking`, `MatchTimeout` is 100ms. Editing the pattern changes `PromptHash`. Editing `@humans` does not. No warning about a missing `@model` section. |
| V-6 | Reparse keeps the regex fields | Same method, `LoadAsync` after an `@humans` append | `Kind`, `Pattern`, and `CompiledPattern` still match V-5. `CompiledPattern.IsMatch("x\r")` is true. |
| V-7 | Invalid pattern fails closed | `invalid_pattern_is_refused_at_parse`, then `LoadLocal` on a temp instance file | `Check` is null. The error contains the source path and `not usable`. The catalogue check list has no `no-cr`. `Problems` contains that source path. |
| V-8 | Pattern cap | `pattern_over_1024_characters_is_refused` | 1025 `a` characters: `Check` is null. The error contains `1024`. |
| V-9 | Tag-only scope | `tag_only_triggers_are_refused` | `triggers: { tags: [security] }` with `kind: regex`: `Check` is null. The error contains `cannot be scoped by tags alone`. |
| V-10 | Line, file, and per-file caps | `line_over_8192_characters_is_not_matched`, three arrangements | 8193 `a` plus a CR: zero findings, summary contains `8192`. File 301 is the only match: zero findings, summary contains `300`. Added line 2001 is the only match: zero findings, summary contains `2000`. |
| V-11 | A hit forces the normal path | `DeterministicNormalReason` / `deterministic_findings_take_the_normal_path` | Regex-only contains `regex checks`. Conventions-only keeps today's file-convention sentence and `file conventions`. Both return the conventions sentence. Neither returns null. |
| V-12 | Verifier skip and in-code selection | `regex_group_skips_the_verifier_and_is_not_a_model_candidate` | `IsDeterministicGroup("regex-checks")` and `IsDeterministicGroup("file-conventions")` are true. `IsDeterministicGroup("reviewer")` is false. `EvaluatedInCode` is true for a regex check and false for a model check. |
| V-13 | `DiffAsync` throws | Same method, `CheckAsync` | `DiffFailure` throws `CodeHostException` `Unavailable` with message `regex-diff-unavailable`. `Kind` is `Succeeded`, `Outcome` is null, findings are empty, and `Warnings` contains `regex-diff-unavailable`. |
| V-14 | Host will not render the diff | Same method, `CheckAsync` | `DiffFailure` throws `TooLarge`. `DiffAsync` returns null. `Kind` is `Succeeded`, `Outcome` is null, findings are empty, and the summary contains `too large`. |

V-5 also runs `Evaluate` on pattern `(a+)+b` and one added line of 32 `a` characters. The call returns and the finding list is empty. That pattern is the catastrophic-backtracking shape. The oracle is the return and the options flag, not a measured duration.

### Guards the regression

| ID | Regression | Decisive assertion |
|---|---|---|
| R-1 | LF content is not a finding | `lf_added_line_is_not_a_finding`: findings empty. |
| R-2 | A context line and a removed line are not scanned | `removed_and_context_lines_are_not_scanned`: findings empty. |
| R-3 | CRLF separators are not a file CR | `crlf_separators_do_not_count_as_a_file_cr`: findings empty. |
| R-4 | An absent `kind` stays a model check | `absent_kind_stays_a_model_check`: `Kind` is `model`, `Pattern` is null, errors empty, and `PromptHash` equals `ReviewCheckParser.PromptHash` of the `@model` sections. |
| R-5 | Shadow is not evaluated | `shadow_status_is_not_evaluated`: findings empty. |
| R-6 | `kind: regex` together with `model`, and `pattern` on a model check, are parse errors | `model_with_kind_regex_is_refused`: both `Check` results are null. |
| R-7 | The embedded graph and the worked example gain `regex-checks` between `conventions` and `simple-change` | Existing assertions in `ReviewWorkflowValidatorTests`, `ReviewFileConventionsTests`, `ReviewLayerBundleTests`, and `ReviewWorkflowOverlayTests` listed under Existing tests affected. |

### Guard inventory

| Guard | Invariant | Control |
|---|---|---|
| G-1 | D-3. An invalid pattern is omitted at parse and at catalogue load. The error contains the source path and `not usable`. | PC-1 |
| G-2 | D-2. The anchored reparse copies `Kind`, `Pattern`, and `CompiledPattern`. | PC-2 |
| G-3 | D-3. The compiled pattern uses `NonBacktracking`. The `(a+)+b` case in V-5 returns inside the call. A separate wall-clock assertion is omitted: a swallowed `RegexMatchTimeoutException` has the same empty result, and a duration bound follows host speed. | PC-3 |
| G-4 | D-3. `MatchTimeout` is 100ms. | PC-4 |
| G-5 | D-2. A pattern over 1024 characters is refused and the error names 1024. | PC-5 |
| G-6 | D-4. An added line over 8192 characters is not matched, and the summary names 8192. | PC-6 |
| G-7 | D-4. At most 300 files are matched, and the summary names 300. | PC-7 |
| G-8 | D-4. At most 2000 added lines per file are matched, and the summary names 2000. | PC-8 |
| G-9 | D-6. Tag-only triggers fail parse. | PC-9 |
| G-10 | D-4. One finding per active check per file, on the first matching added line. | PC-10 |
| G-11 | D-5. A regex finding forces the normal path. Conventions findings win. | PC-11 |
| G-12 | D-5. `IsDeterministicGroup` treats `regex-checks` as deterministic, for verify and for the semantic-fold exclusion. | PC-12 |
| G-13 | D-4. A `CodeHostException` from `DiffAsync` yields `Succeeded`, a null outcome, empty findings, and a warning. | PC-13 |
| G-14 | D-4. A null diff yields `Succeeded`, a null outcome, empty findings, and a summary that contains `too large`. | PC-14 |
| G-15 | D-4. The matcher does not strip a trailing CR before `IsMatch`. | PC-15 |
| G-16 | D-4. A context line is not an added line. | PC-16 |
| G-17 | D-5. `EvaluatedInCode` is true for `kind: regex`, so select does not ask a model. | PC-17 |

17 guards, 17 controls, none missing, no control mapped to two guards. PC-1 has two variants and PC-2 has three. The other controls have one variant. 20 variants.

### Positive controls

Filter for every variant: `/*/*/ReviewRegexCheckTests/<method>`. Baseline and restored: exit 0, executed 1, passed 1, failed 0, skipped 0. Mutant: exit 1, executed 1, passed 0, failed 1, skipped 0, and the failed assertion is the one named here. A compile error, an earlier throw, or a second failed assertion is not a red result. Restore the source before the next variant. Fresh build each phase. Zero child processes.

| PC | Variant | Case | Compiling defect and reachability | Oracle |
|---|---|---|---|---|
| PC-1 | v1 | `invalid_pattern_is_refused_at_parse` | Return the check without compiling `(a)\1`. | `Check.ShouldBeNull()` receives a check. |
| PC-1 | v2 | same | Keep `Check` null and drop the source path from the error text. The catalogue arrangement still sees that error. | The error assertion that requires the source path fails. |
| PC-2 | v1 | `kind_regex_stores_the_pattern` | In the reparse `with`, omit `Kind`. Pattern and `CompiledPattern` stay copied. The parse assertions still pass. | `Kind` is `regex` fails. |
| PC-2 | v2 | same | Copy `Kind`, omit `Pattern`. | `Pattern` is `\r$` fails. |
| PC-2 | v3 | same | Copy `Kind` and `Pattern`, set `CompiledPattern` null. | `CompiledPattern.ShouldNotBeNull()` fails. |
| PC-3 | v1 | same | Construct the regex without `RegexOptions.NonBacktracking`. Assert the flag before the catastrophic call. | `HasFlag(RegexOptions.NonBacktracking)` fails. |
| PC-4 | v1 | same | Pass `Regex.InfiniteMatchTimeout`. The flag assertion still passes. | `MatchTimeout.ShouldBe(TimeSpan.FromMilliseconds(100))` fails. |
| PC-5 | v1 | `pattern_over_1024_characters_is_refused` | Accept 1025 characters. | `Check.ShouldBeNull()` receives a check. |
| PC-6 | v1 | `line_over_8192_characters_is_not_matched` | Match an added line longer than 8192. The 300-file and 2000-line arrangements use short lines, so they still pass. | The 8192 arrangement's empty-findings assertion receives one finding. |
| PC-7 | v1 | same | Raise the file cap from 300 to 301. | The file-301 arrangement's empty-findings assertion receives one finding. |
| PC-8 | v1 | same | Raise the per-file cap from 2000 to 2001. | The line-2001 arrangement's empty-findings assertion receives one finding. |
| PC-9 | v1 | `tag_only_triggers_are_refused` | Accept tag-only triggers. | `Check.ShouldBeNull()` receives a check. |
| PC-10 | v1 | `first_matching_added_line_is_the_anchor_and_the_body_counts_the_rest` | Emit one finding per matching added line. | `ShouldHaveSingleItem()` receives 2. |
| PC-11 | v1 | `deterministic_findings_take_the_normal_path` | Ignore the regex output. The conventions-only assertion still passes when it runs first. | The regex-only assertion that requires `regex checks` fails. |
| PC-12 | v1 | `regex_group_skips_the_verifier_and_is_not_a_model_candidate` | `IsDeterministicGroup` returns false for `regex-checks`. `file-conventions` stays true. Both verify and the semantic-fold exclusion call this helper; binding required after Code confirms those two call sites. | `IsDeterministicGroup("regex-checks").ShouldBeTrue()` fails. |
| PC-13 | v1 | same | On `CodeHostException`, `return NodeResult.Fail`. The `TooLarge` arrangement still returns success. | `Kind.ShouldBe(Succeeded)` on the Unavailable arrangement fails. |
| PC-14 | v1 | same | On a null diff, `return NodeResult.Fail`. The Unavailable arrangement still returns success. | `Kind.ShouldBe(Succeeded)` on the TooLarge arrangement fails. |
| PC-15 | v1 | `cr_at_end_of_an_added_line_is_one_finding_on_that_line` | Strip a trailing `\r` before `IsMatch`. | `ShouldHaveSingleItem()` receives an empty list. |
| PC-16 | v1 | `removed_and_context_lines_are_not_scanned` | Treat a leading space as an added line. | The empty-findings assertion receives one finding. |
| PC-17 | v1 | `regex_group_skips_the_verifier_and_is_not_a_model_candidate` | `EvaluatedInCode` returns false for a regex check. The group assertions still pass. | `EvaluatedInCode` true for the regex check fails. |

### Out of scope

`NeedsHumanApproval` loading `requiresHuman` from a regex finding is D-5 and has no Unit method in the closed roster. The only existing caller witness is `ReviewEndToEndApiTests`, which stays Integration and is not a checkpoint row. This design does not add a 19th `[Test]`.

Real GitHub, a posted review comment, shadow measurement, and a backtracking fallback are out of scope. `ReviewDiffAnchors` still strips CR when it locates an anchor; collate locates by line first. An overlay that skips `conventions` and also wants to skip this check must skip `regex-checks` itself.

CARD-2185 (`docs/superpowers/plans/2026-12-10-card-2185-shipped-range-selection-plan.md` at `7936cd4aaa4172958372ad977a474c0c8265a42c` on `origin/feat/card-task-47f71c95`) also edits `SimpleChangeAsync` and `SelectChecksAsync`. Code for CARD-2280 goes first. This card replaces the conventions return at `ReviewIntakeSteps.cs:204-210` with `DeterministicNormalReason`, and it inserts `EvaluatedInCode` at the top of the `SelectChecksAsync` loop. It does not edit `FilesForSelection`, `NormalReason`, `TemplateBumpsAsync`, or the rule-verdict return. CARD-2185 inserts the shipped gate after that verdict and builds the file union before the loop.

### Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget. CARD-1782 has nothing to add for those kinds.

Inside CP-2: `ReviewRegexCheckTests` (18 new), `ReviewFileConventionsTests` (40), `ReviewWorkflowValidatorTests` (19, both files), `ReviewWorkflowOverlayTests` (14), `ReviewLayerBundleTests` (6). None of those classes has `[Arguments]`. The class-prefix filter matches no second test class.

`ReviewEndToEndApiTests` is `[Category("Integration")]` and uses the shared Postgres factory. It is not a checkpoint row. S2 inserts `("regex-checks", "Succeeded", null)` immediately after each `("conventions", "Succeeded", null)` in:

- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:149`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:287`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs:327`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.SimpleChange.cs:52`
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.SimpleChange.cs:109`

`ReviewCheckParserTests` is the nearest parser fixture. Its hash method stays green. R-4 repeats that hash oracle inside the closed roster, so the class is not a sixth checkpoint class.

### Cost

Ordinary Code floor is the checkpoint column: 8 + 10 = 18 minutes. Derived total timeout is `max(30, 2*18+10)` = 46 minutes. No `totalTimeoutMinutes` override. Derived row timeouts are `max(15, 3*EstimatedMinutes)`: 24 minutes for CP-1 and 30 minutes for CP-2. The R5 budget stays 8 and 10. Slot wait stays outside those minutes.

The estimate is the plan's one cold `tests/Antiphon.Tests` compile sample of about 217 seconds, doubled for CP-1. CP-2 is that compile plus the 97 in-memory cases, taken as under a minute. This is one sample, not a measured p95. CP-1's receipt replaces it. A row whose measured work exceeds 30 minutes gets a Debug task with the receipt.

PC floor is Mutation, after land: 20 variants, two phases of red and green after a green baseline, each phase one method and one build. This dispatch did not measure that loop. At the same compile sample, one variant's red plus restore plus green is about 2 times 8 minutes of build, and the 20 variants stay serial. That cost is Mutation's, not the Code floor.

R10: each new arrangement starts zero child processes. Parser, `Evaluate`, `LoadLocal`, `LoadAsync` with `ScriptedCodeHost`, and `CheckAsync` with `DiffFailure` stay in process. The temp instance directory is file IO. No per-test process fixture, no shared expensive setup, no exact command-text assertion, and no pass or fail on elapsed time. No seam or budget gap to send back to Plan.

### Checkpoints

CP-1 and CP-2 use different `After` groups, so each has its own build. The output names are `bin-c2280-red/` and `bin-c2280-green/`. Neither name contains the substring `ref`. Neither directory exists in this worktree. The tool refuses a directory that already exists, so Code keeps these names for a run that creates them. One filter per row. CP-2's pipes are escaped for the importer. The class operands are parenthesized and each ends with `*`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2280-red/` | red | `/*/*/ReviewRegexCheckTests/cr_at_end_of_an_added_line_is_one_finding_on_that_line` | V-1 | 1 failed, 0 passed | 1 | 8 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2280-green/` | green | `/*/*/(ReviewRegexCheckTests*)\|(ReviewFileConventionsTests*)\|(ReviewWorkflowValidatorTests*)\|(ReviewWorkflowOverlayTests*)\|(ReviewLayerBundleTests*)/*` | V-1 through V-14, R-1 through R-7 | 108 passed, 0 failed, 0 skipped | 108 | 10 |

The reviewed CP-2 receipt executed 105. Three field-patch witnesses in `ReviewLayerBundleTests` raise this row's Min to 108.
