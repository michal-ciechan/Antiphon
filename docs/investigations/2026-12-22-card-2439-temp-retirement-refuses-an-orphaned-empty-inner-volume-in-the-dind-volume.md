# CARD-2439 — Temp retirement refuses an orphaned empty inner volume in the dind volume

**Confirmed on 2026-12-22.** A single three-byte `PG_VERSION` file under an anonymous volume is enough to stop gate 9. The classifier deliberately requires an empty directory. A PostgreSQL cluster with no user rows can still have files on disk. The runbook omits this diagnosis and has no audit specific to the contents of inner volumes.

## Card and source evidence

- `scripts/antiphon card get CARD-2439 --board Antiphon` identifies card `fdb7e950-bc8c-4912-868a-d70e21b00246`. The card records a nested container killed on December 10, an orphaned PostgreSQL 16 cluster with no `.git` on December 13, and an operator-authorised fallback that freed 158 GB **across four temp volumes**. It records a subsequent successful already-absent apply.
- `scripts/antiphon card history CARD-2439 --board Antiphon` returned one revision, a Move at `2026-12-22T11:09:29.46098Z`. The only matching `cardId` among 10,595 rows from `GET /api/agent-tasks?boardId=8988ca03-7414-47ad-b0b6-51556c701703&includeChecks=true` was `46fa7f38-97c5-4b56-9062-32c8cbf63c8b`, Investigate, Dispatched, Medium. No prior or sibling task was bound.
- Investigated master `ef45249ea015d0e34c9c28568f00a064df6db103`. The last classifier commit was `8a211a55ab77eccf6f851437bba4a74e87718e87` on November 4. The scripts, runbook and two test files cited below were unchanged at fetched master `e03480136bdd28abbaaba2281d71d11a1c632b38`. CARD-2438 concerns session state. Neither it nor CARD-2436 resolved this refusal.

## Reproduction

Two foreground probes ran under `scripts/antiphon build-slot` at the investigated SHA. Both used private temporary directories and local commands without elevation. Neither touched Docker or live volumes. All seven scanner cases and both diagnosis checks matched expectations. No TUnit suite ran.

For `card-2439-dind`, source `scripts/c1008-volume-metadata.sh` in Bash. Supply `null` for the state volume and a local `Mountpoint` for dind through a fixture `c1008_volume`. Have the fixture's `sudo` function drop `-n` and run the command as the caller. For each case start with empty `containers/` and `volumes/<id>/_data/`, where the ID is `ded26e61` repeated eight times. Invoke `c1609_role_metadata` and capture its return and `c1609_meta_reason`.

| Only change from the empty fixture | Return | Reason |
|---|---:|---|
| None | 0 | Unset or empty |
| `_data/PG_VERSION` containing `16` and LF | 1 | `dind-unknown` |
| Empty `_data/base/` | 1 | `dind-unknown` |
| `_data/notes.txt` containing `keep` and LF | 1 | `dind-unknown` |
| Directory `_data/a/.git/` | 1 | `dind-unknown` |
| File `_data/.git` | 1 | `dind-unknown` |
| Directory `containers/<id>/` with empty volume | 1 | `dind-unknown` |

For `card-2439-diagnosis`, the same `PG_VERSION` fixture ran through isolated excerpts of `scripts/c590-remote.sh`. The preview branch (9642–9689) and temp audit (8899–8920, 9248–9296) used the real refusal and result functions (6180–6194, 96–119). The fixture stubbed a successful Git audit, preloaded the metadata functions and disabled journal saving. This isolated the two diagnosis paths from the surrounding admission and removal steps. Both exited 2 with `accepted=false`. The first two lines are scanner output. The next two lines are the preview and apply audit diagnoses respectively.

```text
audit check=dind status=0 repo=. reason=dind-unknown
RecycleGitAuditUnknown
DIAGNOSIS=RecycleGitAuditUnknown reason=dind-unknown
DIAGNOSIS=RecycleGitAuditUnknown audit check=dind status=0 repo=. reason=dind-unknown
```

## Why retirement stops

1. `scripts/c1008-volume-metadata.sh:77-103,143-167,173-189` walks `containers` and `volumes` with `find -P`. Any container entry refuses. Under `volumes`, apart from recognised Docker metadata, only directories matching `^[0-9a-f]{64}(/_data)?$` qualify. Every child of `_data` fails. The printed `status=0` is literal text on the refusal path. The code returns 1. There is no test of cluster contents, ownership history or Git presence.
2. Preview checks metadata separately from the Git result and refuses before issuing Ready (`scripts/c590-remote.sh:9647-9698`). Normal apply requires a Ready preview (9792–9796) and re-audits metadata. The first audit line supplies its failure detail (`scripts/c1008-retirement.sh:427-431`). CARD-2436 protects named outer PostgreSQL volumes (`scripts/c590-remote.sh:9536-9547`). Its listed-loss exception covers Git exits 3 and 4 only (`scripts/c1008-retirement.sh:440-448`). Retaining even one temp volume blocks the next deployment with `TempVolumesRetained` (`scripts/c590-remote.sh:10124-10139`).
3. `tests/Antiphon.Tests/Scripts/VolumeRetirementContentTests.cs:486-508,517-525,539-563` explicitly expects Ready for empty anonymous storage, exit 2 without Ready or removal for `PG_VERSION` and `base/`, and refusal on inventory drift. The notes fixture demonstrates the data-loss risk of option (a). Arbitrary non-Git files satisfy both proposed conditions. The same diagnosis can also mean an occupied container directory or an unrecognised store (1046–1056).

## Runbook and test evidence

`docs/docker-stack.md:916-931` lists exchange failures. The entire file has zero occurrences of `dind-unknown`. The retired-temp fallback (1018–1075) covers outer container references, worktrees, publication, backup and receipts. It supplies no evidence criteria for an inner data directory. The existing receipt-less preview rules are at 863–868. A refused preview can stop before receipt publication. The fallback itself does not complete gate 9.

`tests/Antiphon.Tests.Invariants/DockerStackDocumentationTests.cs:230-257` pins the seven distinct reasons in that section in order and checks every one except `withdrawn-ref` against `scripts/c1008-retirement.sh`. That script contains zero occurrences of `dind-unknown`. Its emitter is `scripts/c1008-volume-metadata.sh:164-166`. A table-only addition would violate both assertions.

## Limits and routing

The historical cluster contents and reclaimed bytes come from the card. No original host receipt or December 13 rollout transcript was available in this mirror. The card says apply could not finish. Its abbreviated reason alone cannot establish whether preview blocked apply or the apply audit itself refused. The local probes establish the mechanism independently.

The card requires Plan and a red test first. Medium routes through separate TestDesign before Code (`docs/orchestration-loop.md:493-501,1327-1333`). The probes establish current behaviour and do not satisfy that future red-test requirement.

## Not done, noted

Option (b) is the smallest safe change identified — document the diagnosis and audited retired-temp recovery while preserving refusal for Git content and unknown data.
