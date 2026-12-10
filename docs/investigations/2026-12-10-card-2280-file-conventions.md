# CARD-2280 vs origin/master 8682a5129e

Compared 2026-12-10 against `origin/master` `8682a5129e4af9c3f72847bf07b6458f398c0d34` (`fix(CARD-2241): launch grok reviews with permission-mode dontAsk`). Card text from `scripts/antiphon card get CARD-2280 --board Antiphon`. GitHub #142 read-only. No tests or builds. Source on that tip is the evidence.

**Verdict: open.** Requested items 1 and 2 are on master. Item 3 (`kind: regex`) is not built. The card cannot close Done.

Card: InProgress, High/Normal, id `6df88e36-dff0-43c4-8af3-4de9a893082a`, external #142. #142 is still open (`status:review`). On 2026-12-04 the owner moved item 2 onto #143 and kept the conventions step and the regex check on #142. Both named commits are ancestors of this master tip:

- `dfb484910f187f4eb006304b2b4d45caa3d57634` (2026-12-05) Review engine: deterministic file-conventions node on every path
- `4f006825a251ceabe1e7532727e5fe4945a54d76` (2026-12-05) Review engine: per-check, per-folder and per-category reviewer model selection

Later conventions commits on the same tip: `af3fae61e7` (report newly introduced violations), `70016dd726` (qualify baselines as text), `9a3c0a61f0` (#186, line endings from stored blobs), `3ef7589596` (#195, a file's own style, per-rule switches, `indent_size`).

## 1. Deterministic conventions node — met

The default workflow runs it on every path, including simple. `server/Application/Review/Workflows/pr-review.yaml:45` is `intake -> delta -> fix-verify -> conventions -> simple-change`, and `:50` sends `simple-change[simple]` to `needs-human-approval` only after that node. The node is code, `run: FileConventions` (`pr-review.yaml:19`).

`ReviewFileConventions` (`server/Application/Review/ReviewFileConventions.cs:14-24`, step at `:28`) compares each changed file at head with the declared standard and with its base. Findings are one per file and rule, check id `file-conventions/<rule>`, anchored to the first breaking line (`:545-546`).

| Acceptance | Evidence |
|---|---|
| Read `.gitattributes` `eol`/`text`, `.editorconfig` `end_of_line`, `insert_final_newline`, `trim_trailing_whitespace`, `indent_style`, and `.yamllint*` `new-lines`, `trailing-spaces`, `new-line-at-end-of-file` | `ReviewFileConventionSources.cs:150-155` (`.yamllint`, `.yamllint.yaml`, `.yamllint.yml`), `:379-415` (`Resolve`). Config is read at the base SHA (`ReviewFileConventions.cs:487`). |
| No declaration: majority of siblings in the same directory | `Infer` at `ReviewFileConventions.cs:227-265` (more than half of at least two files). `InferenceSamples` default 5 (`ReviewPolicySettings.cs:1113`). |
| Head vs standard, and vs own base; LF to CRLF always reported | `Evaluate` `:42-49`. `LineEndings` `:113-127` titles `Line endings changed LF -> CRLF` when the base style flips, including when no standard is declared (`:19-20`). |
| Configurable severity, anchored to the file | `Review:Policy:FileConventions` `Severity` default `minor` and `RuleSeverities` (`ReviewPolicySettings.cs:1071-1075`, `SeverityFor` `:1133-1136`). Unknown severity fails startup (`ReviewPolicySettingsValidator.cs:46-47`). Finding carries `file.Path` and `AbfLineRange` (`ReviewFileConventions.cs:545-546`). |
| A convention finding is not simple | `ReviewIntakeSteps.cs:204-210` returns `normal` when the conventions output has findings. End-to-end witness (not executed here): `ReviewEndToEndApiTests.FileConventions.cs:11-46`. |

Refinements past the card text, still satisfying it:

- #186 (`9a3c0a61f0`): with `LineEndingsSource` `auto` (default), stored blobs can override EditorConfig `end_of_line`, which describes the working tree (`ReviewFileConventionSources.cs:379-406`; `getting-started.md:2233-2261`). `off` suppresses even a flip (`ReviewFileConventions.cs:537-538`).
- #195 (`3ef7589596`): an edited file's own dominant style can override config (`ReviewFileConventions.cs:526-531`). `indent_size` exists and is off unless `Rules:indent-size:Enabled` is true (`ReviewPolicySettings.cs:1045-1046`, `:1138-1140`). The card asked for `indent_style`, which is on.

## 2. Per-check model tier — met

Landed as #143 in `4f006825a251ceabe1e7532727e5fe4945a54d76`, which is on this master tip. The card's "such as `tier:` or `chain:`" is the nested front-matter field the guide documents.

- `ReviewCheck.Model` is `model: { tier | chain | profile }` (`ReviewCheck.cs:45-49`).
- Parser: `ReviewCheckParser.cs:79` and `:149-156` (`model: { tier: cheap }`, `chain:`, or `profile:`).
- Routing uses that field first, then folder, category, else the old severity rule (`ReviewModelRouting.cs:10-14`, `:52-63`). Severity rule remains `deep` when any check is major or worse, else `standard` (`ReviewModelRouting.cs:173-175`; `ReviewGrouping.cs:253`).
- Groups split by the chosen model so a cheap check does not share the deep reviewer (`ReviewGrouping.cs:70-76`).

Guide example: `getting-started.md:2590`.

## 3. Optional `kind: regex` check — open

A check whose body is a pattern over the raw added lines (the card's example is `\r$`), evaluated in code. Not present.

- `getting-started.md:2321`: "A check of `kind: regex` (a pattern over raw added lines, evaluated in code) is not built."
- `ReviewCheck` has no kind (`ReviewCheck.cs:24-49`). The parser reads `id`, `title`, `severity`, `status`, `requiresHuman`, `triggers`, `model`, `flags`, `relatedFiles`, `category`, `group` (`ReviewCheckParser.cs:53-142`). No `kind` key.
- Repo search for `kind: regex` hits only that sentence. Other "regex" uses are the reply-intent classifier (`ReviewReplyIntents.cs:46`) and unrelated tests.

#142's 2026-12-04 comment kept this item on #142. "Optional" is the check teams may add, not a dropped requirement.

## Remaining gap

One slice: a `kind: regex` check evaluated in code over raw added lines, with findings a review can post. The card does not say where it runs (own code node, beside `conventions`, or inside select/review), how the pattern is stored (front matter vs body), the finding anchor, or whether a hit blocks the simple path the way `file-conventions/*` does (`ReviewIntakeSteps.cs:204-210`, `ReviewReviewSteps.cs:868-875`).

Likely files: `server/Application/Review/Checks/ReviewCheck.cs`, `ReviewCheckParser.cs`, a small evaluator near `ReviewFileConventions.cs`, the select/review or conventions execution path, `tests/Antiphon.Tests/Review/ReviewCheckParserTests.cs` plus one new test class, and `docs/features/012-review-engine/getting-started.md:2321`.

Size: small. Next stage is plan, because those seams are unspecified. Not a code jump.

## Overlap with the named in-flight files

No reference to `FileConventions` or `file-conventions` in `ReviewFixVerifier.cs`, `ReviewThreadSync.cs`, `ReviewService.cs`, `ReviewIdentityMapper.cs`, `ICodeHost.cs`, `AgentSessionService.cs`, or `CurrentUserMiddleware.cs`. The conventions step already calls `ICodeHost.ListChangedFilesAsync` / file reads (`ReviewFileConventions.cs:484-512`). A regex check would be another consumer of those existing methods, not an edit to `ICodeHost` unless the plan adds a host method. It would not need `RunnerTerminalSession.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewViewer`, or `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`. If regex findings must skip the verifier the way convention findings do, that edit is `ReviewReviewSteps.VerifyAsync` (`ReviewReviewSteps.cs:864-875`), not `ReviewFixVerifier`.

## Not done, noted

A `kind: regex` evaluator is not designed here.

## Uncertainties

Tests named above were not run (this dispatch forbids builds and tests). Behaviour is reconstructed from the source and the end-to-end test on this tip. Whether the operator treats item 3 as droppable is a close decision; the issue text still includes it, so this report leaves the card open.
