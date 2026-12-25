# CARD-1729 — Split the solution by external dependency

**Keep open for Plan.** At `origin/master` `4e25b71ac1f71ab86e4dd52840ddc343e7c2bda8`, 16 Application files still use `AppDbContext` and linked server sources still select the full roster. Both gaps concern the [original split criteria](../superpowers/specs/2026-11-05-solution-split-by-dependency.md) at lines 121–123 and 142–146.

## What landed

Antiphon card `9337eed4-ece4-4d3e-9165-18fc8a53d07e` is InProgress with no terminal reason. `card history` records Code dispatch at r6, reorder at r7 and labels at r8. CARD-1843 closed on mirror routing. CARD-2153 closed on five reference removals and explicitly left further extraction to CARD-1729.

`Antiphon.sln:142–188` contains GitOperations, Core, Persistence, Integrations, Runners, their test projects, shared support and the Checkpoints, Scripts and Tui suites. The operator skipped the separate Application assembly on December 1 ([phase record](../superpowers/plans/2026-12-01-card-1729-phase5-6.md), lines 200–212). The same decision retains the port and fake requirements.

## What the Phase 9 count missed

The phase record defines Application by first matching layer rule (218–223). The [final worklist](../superpowers/plans/2026-12-05-card-1729-p9-outstanding.md), lines 3–10, narrowed the search to `server/Application`. I repeated `git grep -lE 'Microsoft\.EntityFrameworkCore|AppDbContext'` across the landing and today's tree.

| Revision | `server/Application` | Application under `server/Infrastructure` |
|---|---:|---:|
| Parent of final port | 20 | 16 |
| Final port `fcd03e04b2489abeaa4a815cd959f427f1fcc448` | 0 | 16 |
| Landing record `5cd28ddfddf72013d7a9962e1365b15280bbd477` | 0 | 16 |
| Assigned base | 0 | 16 |

The same 16 paths span HostLoad (5), Orchestration (5), Supervision (4), ExternalChanges (1) and WorkflowDefinitions (1). See `tests/Antiphon.Tests/Layering/layers.txt:6,23–29`.

I ran `LayeringGuardEngine.Analyze` twice in memory under a build slot using Roslyn 5.9 Preview and the tracked census from `tests/Antiphon.Tests/Invariants/C1729LayeringGuardTests.cs:394–436`. Both scans mapped 2,844 files, 674 in Application, with zero parse or map errors. The committed map passed with 43 listed and zero unlisted references. Omitting only Persistence from the Application destinations exposed **57 unlisted references from 28 files**, including the 16 context users. These are syntax matches, deduplicated by source, type and target (`LayeringGuardEngine.cs:267–291`). Even a pure predicate crosses this boundary at `server/Application/Services/AgentTaskReplyService.cs:3102` → `server/Infrastructure/Data/TaskSuccessorFence.cs:49–50`.

## One remaining simple read and its test

The phase record lists `HostLoadCapacityReader` as simple EF with no test identified (5324, 5442). `server/Infrastructure/HostLoad/HostLoadCapacityReader.cs:10–34` reads open, non-retained tasks directly and counts occupied runner seats. The server registers it in `HostLoadRegistration.cs:19`.

In `tests/Antiphon.Tests/Application/C1514HostLoadHistoryTests.cs:27–28,421–435,444–460`, `FullSeatsRecommendNothingWhenTaskRowsAreEmpty` uses a fake full runner but warms PostgreSQL, clones a database and opens both loopback hosts (`tests/Antiphon.Tests/TestHelpers/C1514HostLoadFixture.cs:43–52,118–121`). It expects zero runner seats, three host slots and zero recommended tasks. The same class checks actual SQL visibility at lines 233–261.

Roslyn found 1,329 of 10,071 methods with a `Test` attribute under `tests/Antiphon.Tests/Application` directly calling `TestDbFixture.CreateIsolatedSchemaAsync`. That excludes indirect calls like this one. How many cases can leave PostgreSQL remains unmeasured.

**Master recheck.** CARD-1081 landed during the investigation. Repeating both scans with the Git sources at `c4cafec952de034a864faa75f12e4419990d60f4` gave the same 57 references, 28 files and 16 context users. The predicate is now at line 3105. Direct clone calls rose to 1,333 of 10,079 methods. The capacity reader, its test and the selection rules were unchanged.

## Selection and verification evidence

- All 381 tracked C# paths under `server/Infrastructure/Data` compile by link (`src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj:19`) and match full `P-SERVER` (`tests/test-selection-policy.json:122–136,3627`). Any full match selects every set (`scripts/lib/Antiphon.Nightly/TestSelection.cs:250,276`).
- `scripts/antiphon select-test-rosters --baseline-sha 5d9e07c63423d0d26e9266a5a22fbee155864ae0 --candidate-sha 4936cfc77a5aa4fe997da4b9492848db00505b10 --json` returned `mode=full`, `rule-full:P-SERVER`, `executionEvidence=false` for only `WorkspaceDiskAlertStore.cs`. The two server and persistence rules are unchanged on master. This measures selection only.
- `scripts/antiphon impacted-classes --path server/Infrastructure/HostLoad/HostLoadCapacityReader.cs --release-uncapped --json` returned complete with two portable classes in `tests/Antiphon.Tests` — `C1514HostLoadHistoryTests` and `C1729LayeringGuardTests`. No TUnit run. This report needs no restart. Reader changes activate with the server's normal rc deployment, with no runner rollout (`docs/orchestration-loop.md:433–443`).

## Not done, noted

The smallest demonstrated Phase 9 slice is the capacity reader’s open-task query behind a port and its empty-task test on fakes, retaining PostgreSQL coverage for the query.
