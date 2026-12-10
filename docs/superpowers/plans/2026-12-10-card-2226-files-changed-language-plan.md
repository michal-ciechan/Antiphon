# CARD-2226 files.changed() language

Base `e4edf886bd13b938f90e0f42d6ebaf0484605fed` (`origin/master` at dispatch). Investigate note `486a263b9ceea74e01254a609fbf97eeeef85253` on `origin/feat/card-task-a92ad157` (`docs/investigations/2026-12-10-card-2226-review-prompt-templates.md`) leaves one clause open: `files.changed()` lists status, path and add/delete counts, and does not name a language. This plan is that slice. No schema, no route, no host field.

These checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

## Decisions

D-1. `files.changed()` keeps `ReviewIntake.FileLine` and, when the path's extension is in the selection map, inserts that language name between the path and the count suffix. A known line is `M src/Lease.cs csharp (+3 -1)`. The map stays the private dictionary in `ReviewSelectionSteps` (`Languages`, `StringComparer.OrdinalIgnoreCase`). `ReviewSelectionSteps.LanguageOf(path)` is that dictionary's `GetValueOrDefault(Path.GetExtension(path))`. The template calls it. The two existing selection reads stay on the same dictionary. An extension the map does not contain produces no language token: the line is `FileLine` unchanged (`A data.bin (+4 -0)`). There is no `unknown` word and no empty token. That is the selection convention (`GetValueOrDefault` then `OfType<string>()`, which drops a missing extension).

Rejected: copy the dictionary into `ReviewStateTemplate`. The brief says reuse the map and do not duplicate it.

Rejected: print `unknown` or `()` for an unmapped extension. Selection already treats that extension as no language.

D-2. Language comes from `CodeHostChangedFile.Path`, the same path selection uses. A rename keeps FileLine's `previous -> path` text and takes the language of the new path (`R old/Widget.cs -> docs/Widget.md markdown (+2 -2)`). A deleted file keeps status `D` and takes the language of the deleted path (`D src/Gone.cs csharp (+0 -12)`). Extension case follows the map (`Src/Lease.CS` is `csharp`).

Rejected: language of `PreviousPath` on a rename. Selection matches `f.Path`.

D-3. `ReviewIntake.FileLine`, `CodeHostChangedFile`, `ICodeHost`, and the bounded renderer stay as they are. Categorise, select, and shipped-change builders share `FileLine`, so the default prompts do not gain a language token. `docs/features/012-review-engine/getting-started.md` names `files.changed()` and does not state the line shape, so this slice does not edit it.

Rejected: add `Language` on `CodeHostChangedFile`. The brief leaves the host record unchanged. The host does not supply a language.

Rejected: change `FileLine` so every builder prints a language. The brief leaves that shared line unchanged.

## Ground truth

| Fact | Where | What it does |
|---|---|---|
| `files.changed()` | `ReviewStateTemplate.cs` lines 235-236 | Joins up to 100 `ReviewIntake.FileLine` rows. No language. |
| `FileLine` | `ReviewIntake.cs` lines 210-213 | `Status path (+add -del)`, or `previous -> path` when the previous path differs. |
| Selection map | `ReviewSelectionSteps.cs` lines 100-107 | Extension to language name, ordinal ignore-case. |
| Selection read | lines 123-124 and `MatchesLanguage` lines 766-768 | `Path.GetExtension` into that dictionary. A miss is dropped. |
| Shared callers of `FileLine` | `ReviewCategorisation.BuildState`, `ReviewShippedChanges`, `ReviewSelectionSteps` pack text, `ReviewIntake.Summary`, `ReviewIntakeResolver` | Must keep today's line. |
| Docs | `getting-started.md` lines 3435 and 3441 | Names the function. Does not describe the line. |

## Behaviour

`{{ files.changed() }}` still renders through `Data`, so the joined text is the untrusted JSON string it already is. Each row:

- Known extension: FileLine's status and path, one space, the map's language name, then FileLine's ` (+additions -deletions)` suffix.
- Unknown extension, or a path `Path.GetExtension` does not map: FileLine exactly, no extra token.
- Delete: FileLine's `D`, language of the deleted path when mapped.
- Rename: FileLine's `old -> new`, language of the new path when mapped.

## Guards

| Id | Guard |
|---|---|
| V-1 | A `.cs` path renders `csharp` on the `files.changed()` line. The first assertion. It fails on this base because the line has no language. |
| V-2 | An extension outside the map (`data.bin`) renders FileLine with no language token. |
| V-3 | A deleted `.cs` file keeps `D` and renders `csharp`. |
| V-4 | A rename to `.md` keeps `old -> new` and renders `markdown` from the new path. `.CS` renders `csharp`. |
| V-5 | `ReviewIntake.FileLine` and `ReviewCategorisation.BuildState` stay without a language token. `ReviewCategorisationTests` is in the closed row and is not edited. |

## Slices

S1. This plan. No code.

S2. `tests/Antiphon.Tests/Review/ReviewStateTemplateTests.cs`, `[Category("Unit")]`, namespace `Antiphon.Tests.Review`. One method, `files_changed_lists_the_selection_language`. Commit it red, before the production edit. There is no `ReviewStateTemplateTests` class on the base. The existing `ReviewStateTemplate.RenderAsync` witnesses are the three template methods inside `ReviewCategorisationTests` (ten executed results in that class: five single methods, two argument rows, three argument rows).

S3. `ReviewSelectionSteps.LanguageOf` and the `files.changed()` line in `ReviewStateTemplate`. No other production file.

## Verification design

Code runs the red method once, unlisted, through `scripts/antiphon build-slot --label c2226-red`, because this table has one green row. Reason: the brief asks for a red witness before the production edit and one closed CP-1 after it. The red command is `dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false` with `--treenode-filter /*/*/ReviewStateTemplateTests/files_changed_lists_the_selection_language`. Native `bin/` and `obj/`. No `-o`. `ANTIPHON_LINUX_COMPILER_POLICY=0`. The row is red only when that first assertion fails. A passing red run is a stub.

CP-1 runs after S3 is committed, through `scripts/antiphon checkpoints run --plan <this file> --expected-source-sha <full HEAD> --rows CP-1`, in this worktree. Fresh `bin-c2226/`. Default results root. One isolated build, one filter.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S3 | `tests/Antiphon.Tests -> bin-c2226/` | files-changed-language | `/*/*/(ReviewCategorisationTests*)\|(ReviewStateTemplateTests*)/*` | V-1, V-2, V-3, V-4, V-5 | 11 passed, 0 failed | 11 | 8 |

`Min` 11 is the ten `ReviewCategorisationTests` results plus the one new method. `EstimatedMinutes` 8 is provisional until the CP-1 receipt. No positive controls. Mutation owns deliberate mutants and any missing-control discovery.

## Performance budget

The row is `ReviewCategorisationTests` and `ReviewStateTemplateTests` only. Both are in-memory Unit tests. No AppHost, container, migration, network, or process spawn. No shared fixture. The cost is the `tests/Antiphon.Tests` compile. This dispatch did not remeasure it. The cited sample is one cold compile in `docs/investigations/2026-11-30-dev-loop-speed.md`: about 217 seconds, about 176 seconds with analyzers off, on that investigation's host, not a p95. The checkpoint tool builds with analyzers off. Execution of these eleven results is treated as under one second. EstimatedMinutes 8 is about twice that 217-second sample. Slot wait stays outside the 8 minutes. The importer's derived row timeout is `max(15, 3 * 8) = 24` minutes. No test `[Timeout]` changes. A row over 30 minutes gets a Debug task with the receipt rather than a larger estimate.

`tests/impacted-classes.json` has no glob for these two production files. `tests/derived-impact-index.json` lists a wide roster for them, including `ReviewEndToEndApiTests` and `ReviewVerifyUnitsTests`. That roster is not this slice's closed row. Running it would be a full-assembly-sized review lane (the end-to-end class alone is the unbounded part). It stays on nightly/rc. The direct witnesses are the closed row.

## Existing tests affected

No migration, public DTO, route, or remote script. `ReviewCategorisationTests` is executed and not edited. `FileLine` callers are unchanged by construction.
