# Three old cards (2026-12-28)

Base `967e9cee4a81d99811da876b2bd71177f0ca22cc` on `feat/card-task-95c87fc8`. Board Antiphon `8988ca03-7414-47ad-b0b6-51556c701703`. No product change.

| Card | Verdict |
|---|---|
| CARD-0463 | true |
| CARD-0899 | true (the crash is settled; the unnamed runs remain) |
| CARD-0530 | close |

## CARD-0463 — true

`RequireCurrentCheckLaunchAsync` still treats the configured Check slug as a seat.

`server/Application/Services/AgentSessionService.cs:1036` sets `check` with `StandingSpecialistSeatPolicy.IsCheck(agent, _delegationSettings)`. That overload (`StandingSpecialistSeatPolicy.cs:42-43`) is the typed seat or a slug equal to `CheckInterpreterProvisioner.Slug(settings)` (default `antiphon-check-interpreter`). A true `check` reaches `StartRefusalAsync` at line 1042 and a non-null refusal throws `specialist_start_intent_revoked`. The typed overload is `IsCheck(agent)` at `StandingSpecialistSeatPolicy.cs:36`.

Witness, uncommitted and removed after the run: one test, build-slot lease `a17f9533-1990-4502-b4b4-887c01d95ebb`, 1 failed, 0 succeeded. `StartRefusalAsync` on a pool delegate with the default slug and no standing-specialist role returned `The logical Check owner no longer authorizes this seat.` `StartRefusalAsync` itself still slug-gates at `StandingSpecialistSeatPolicy.cs:49`, so that witness stays red after the one-line call-site change. The regression that goes green is a pool-delegate lookalike through `LaunchInteractiveAsync` in `tests/Antiphon.Tests/Application/SpecialistStartIntentTests.cs` (Category Integration, Postgres). `Card0415_V22` and `Card0415_V20` already assert `specialist_start_intent_revoked`.

Cost today: nobody. `GET /api/agents` returned 3141 agents. One carries the default slug, and that one has `standingSpecialistOwnerId`. Zero carry the slug without an owner. The public summary has no `StandingSpecialistRole`; the owner id is the seat mark. The gate still refuses a second agent that is given that slug and is not the typed seat.

Smallest repair: one line at `AgentSessionService.cs:1036`, `IsCheck(agent)`. After that, a pool lookalike hits the early return at line 1037. A non-pool lookalike stays under the generation and session checks that apply to every non-pool agent, and is no longer refused on the slug alone. Add about 40 lines to `SpecialistStartIntentTests`: pool delegate, default Check slug, `StandingSpecialistRole` left null, launch does not throw `specialist_start_intent_revoked`. Leave `StartRefusalAsync` on the slug overload. The compatibility comment at `StandingSpecialistSeatPolicy.cs:40-41` is why that overload exists. No Windows class. No new setting.

## CARD-0899 — true

The crash is settled. The operator still cannot see which run to remove.

`f2766fe7f85a51a704da3b87a908e6938e9cb366` (2026-10-14, CARD-1199) catches `InvalidOperationException` in `tools/Antiphon.Checkpoints/Program.cs:501-504`, prints `refused: receipt-merge-ineligible: ` plus `ex.Message`, and returns `ExitCodes.Invalid` (`Execution/ExitCodes.cs:7`, value 2). `ReportMerger.Merge` throws `cannot merge incompatible or unknown checkpoint source evidence` at `tools/Antiphon.Checkpoints/Report/ReportMerger.cs:26` when schema is outside 2 or 3, the commit differs, the source is ineligible, or mode, fingerprint, clean, or external inputs differ. That message names no run id. `ReportModel.RunId` is the id already on the model (`Report/ReportModel.cs:14`). `ReportValidator.IsSourceEligible` requires state `clean`. `RequiredReceiptRefusal` does not, so a consistent dirty or schema-1 pair passes `ReadRequired` and reaches `Merge`.

Repro, uncommitted, under `/tmp/merge-repro`, build-slot label `card-0899-merge-run`: exit 2 and `refused: receipt-merge-ineligible: cannot merge incompatible or unknown checkpoint source evidence`. The two runs were `run-legacy` (schema 1) and `run-dirty` (schema 2, dirty head-mode source), same manifest hash. The line contained neither run id. No existing test asserts `receipt-merge-ineligible`. `CheckpointSourceExecutionTests` covers the library throw. `CheckpointTaskOwnershipTests.report_merge_preserves_revocation_after_the_last_green_row` (`tests/Antiphon.Tests/Checkpoints/CheckpointTaskOwnershipTests.cs:510`) already calls `Program.RunAsync`. The class is Category Unit.

Cost today: an operator who merges a legacy or unclean receipt gets exit 2 and a generic line, and has to open every run directory to find the bad one.

Smallest repair: about 15 lines in the existing catch at `Program.cs:501-504`. Keep exit 2. Append the `RunId` values of the hash-matched models that fail the same eligibility `Merge` uses. Add one CLI test beside `report_merge_preserves_revocation_after_the_last_green_row`: a schema-1 run and a dirty schema-2 run of the same manifest hash, stdout contains both run ids, exit 2. Leave dirty runs ineligible. No Windows class. No new setting.

## CARD-0530 — close

The last 100 finished stage handoffs are inside the 400-character contract. The parser and the column already clip.

`PipelineHandoff.MaxHandoffChars` is 400 (`server/Application/Core/PipelineHandoff.cs:13`). `TryParse` clips the value after the colon at lines 176-177. That clip landed in `f6856040af82abe06b86ce43ba4622268e0a1dd6` (2026-09-04, CARD-0146 S2), before this card (2026-09-14). `AgentTask.NextHandoff` is `character varying(400)` (`server/Migrations/20261128220532_Baseline.cs:3245`) and `HasMaxLength(400)` (`server/Infrastructure/Data/AppDbContext.cs:2696`). Settlement stores the parsed value. It is not a gate.

`GET /api/agent-tasks` summaries omit `NextHandoff` and `Result`. Length was read from each detail `result`, the untouched final message. Stored `nextHandoff` was compared only as a length. Window `since=2026-12-01T00:00:00Z`: list items 1758, stage tasks in the window 1582, measured the latest 100 by completion (Failed 2, Succeeded 98), detail errors 0. One had no next-stage block. Zero blocks lacked `handoff:`. Of 99 handoff values: min 38, p50 330, mean 313.9, max 400, histogram ≤400 = 99, 401-600 = 0, 601-1200 = 0, >1200 = 0. One value is exactly 400. Stored length was never shorter than the raw value, and no raw value over 400 was stored cut to 400. The next-line plus handoff-line pair max is 420; that pair is not the contract.

Who cuts, refuses, or carries: `TryParse` cuts the stored field at 400 and did not have to. `OutputDistillationGate.CollectHandoffMisses` (`server/Application/Services/OutputDistillationGate.cs:148-152`) refuses a distillation that omits the already-clipped parsed handoff. `server/Bundles/output-distiller.md` throws away an answer over 1,200 characters, and the contract says to copy `next:` and `handoff:` verbatim. The raw `Result` carries the line; in this sample every raw handoff was already ≤400. The next brief is built from stored `NextHandoff`, which matched the raw value (`storedShorterThanRaw` 0).

A later handoff over 400 would be stored clipped and would still have to be copied verbatim into a distillation the length gate can throw away. This sample has no such handoff. The 2026-12-26 census line that there is no 400-character enforcement does not match the parser or the column. Close the card. No prompt change.

## Merge batch 35

`origin/feat/card-task-68123e58` is `19e3c62c6bddecbbd1e7327a29d042b0a7ab6ab8` (`chore: refresh the derived impact index for batch 35`). Against `967e9cee`: 154 files, +7196/−1031.

`AgentSessionService.cs` changes the `DeliverLaunchNoteAsync` call beside `RequireCurrentCheckLaunchAsync` (old line 772, extra `agentId`), grows `ReadRunningObligationAsync` around line 1552 with a manual-compact branch, and changes the `DeliverLaunchNoteAsync` signature and body around lines 4008-4064. Line 1036 is outside those hunks.

`tools/Antiphon.Checkpoints/Program.cs` changes only the hold-parent loop around line 166, and the batch adds `tools/Antiphon.Checkpoints/Slots/ParentHold.cs`. The merge catch at lines 501-504 is outside that hunk.

The batch does not edit `StandingSpecialistSeatPolicy`, `PipelineHandoff`, `ReportMerger`, `ReportWriter`, `OutputDistillationGate`, `CheckInterpreterProvisioner`, `DelegationReportFormatter`, `SpecialistStartIntentTests`, or `CheckpointTaskOwnershipTests`. The two repairs sit in files the batch also edits, on lines the batch leaves as they are. A later land should expect context drift in those two files.

## Not done, noted

No product code was changed. The slug-lookalike witness was removed after it failed, and the merge repro stayed under `/tmp`.
