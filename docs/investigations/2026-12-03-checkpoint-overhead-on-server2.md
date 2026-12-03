# Checkpoint overhead on server2

2026-12-03 · Debug `be2c1c43` · Linux x64, ext4, build-slot grants capped at six MSBuild workers.

Scheduled output cleanup fell from **109.536 s to 28.303 s**, a 74% reduction on the paired row. Both receipts are green and validate at their own source SHAs. The candidate allocated less buffer space per source scan, but read much more from disk and took longer to capture the ledger. The shorter end-to-end run also had 630 fewer seconds of broker wait.

## Paired checkpoint

CP-1 from the [sealed-build reuse plan](../superpowers/plans/2026-11-30-sealed-build-reuse-and-test-split.md#checkpoints) built `tests/Antiphon.Tests.Checkpoints` and selected `/*/*/CheckpointBuildBindingPathTests/*`. The baseline was `20261203-184122-fdbc` at `65ad5a7c18504d7dbd41d5749ae0e2ea0eac5665`. The candidate was `20261203-190507-cd9f` at `48914d3fe435342389068d27cd763c83e5d1f0a1`.

Each run used a fresh detached worktree and a native checkpoint-tool bootstrap through the build-slot gate. The source inputs for both included the same two cache trees from the assigned mirror, `tests/Antiphon.Tests/bin/` and `client/node_modules/`. Their 37,122 regular files held 2,524,176,935 bytes, plus 49 symlinks under `node_modules/`. After the baseline settled and its receipt validated, the two fixture-owned copies were moved to the candidate on the same filesystem. Both rows used the plan's default analyzer policy and created a fresh isolated output. The baseline output sample held 910 files, 179 directories and 331,732,825 bytes at test admission. The candidate sample had the same counts and 331,740,833 bytes.

| Phase | Before (s) | After (s) | Record |
|---|---:|---:|---|
| Pre-slot ledger capture and setup | ~127.908 | ~545.728 | First building state to slot request or immediate grant |
| Build slot wait | 135 | 0 | Broker grant |
| Build admission to SDK restore output | ~19.894 | ~16.910 | Broker grant to first SDK restore line |
| SDK restore output interval | ~4.000 | ~6.005 | First restore line to last reported restore completion |
| SDK build including restore | 108.43 | 60.57 | MSBuild elapsed footer |
| Post-build verification and output sealing | ~29.949 | ~41.439 | Build slot release to test slot request or immediate grant |
| Test slot wait | 495 | 0 | Broker grant |
| Test row execution under lease | 14.575 | 15.244 | `CHECKPOINT-TIMING` |
| Test host wall, including startup and teardown | 5.716 | 7.851 | `PHASES`, nested within test row execution |
| Evidence collection and output discovery | 1.982 | 0.179 | `FINALIZATION` |
| Output cleanup | **109.536** | **28.303** | `FINALIZATION phase=output-cleanup` |
| Report publication | 0.327 | 0.030 | `FINALIZATION` |
| Executor budget wall | 1,046.975 | 711.141 | `BUDGET` |
| Executor budget execution, excluding admission-only wait | 416.999 | 711.140 | `BUDGET` |
| Foreground through terminal report, excluding validation | 1,099.835 | 723.878 | Observer launch to tool exit |

The observer timestamped changes to the tool's state and SDK log at polling intervals of about 0.5 s. The restore lines bound reported restore activity. The SDK's build timer includes restore, so the rows overlap and cannot be summed. Host load at launch was 36.76/30.95/19.98 before and 31.05/32.08/28.35 after. The baseline executor had read roughly 46 MB from storage by its test-slot wait. The candidate had read 2.23 GB before build admission and 2.63 GB by test admission, according to Linux `/proc/<pid>/io`. This pair establishes neither a source-scan wall-time improvement nor a steady-state host timing.

## What the checkpoint reads

The assigned mirror's ignored-file census covered 50,415 paths and 7,523,174,188 logical bytes. Native `bin/` contributed 15,442 paths and 6.60 GB, `obj/` 1,850 paths and 252 MB, `bin-launcher/` 235 paths and 65 MB, and `node_modules/` 32,885 paths and 605 MB. The three untracked `.antiphon/` entries accounted for the rest and are excluded by the ledger. Git and metadata enumeration took 0.89 s on this mirror. The 10 GB figure from the task brief describes earlier runs. This inventory establishes the observed size and mix for the assigned mirror.

The source snapshot binds HEAD, index flags and dirty-source identity. Build confinement separately enumerates ordinary and ignored untracked paths. It hashes existing files outside the selected graph's write roots before slot admission and after release. It also checks at admission, using the existing stat-fast or strict mode, and guards the write roots around the actual build. Ignored paths can supply MSBuild imports, generated inputs and project or test dependencies, so directory names and Git ignore rules cannot prove that an entry is irrelevant.

## What cleanup does

Scheduled cleanup removes each producer-owned `bin-<id>/` tree, including its artifacts and private intermediate tree if present. The reusable `.antiphon/checkpoint-obj/` partition and retained evidence sit outside this output. Cleanup checks the creation records, content and Git index, then unlinks each recorded entry on an anchored path. A foreign, modified, linked, tracked or unrecorded entry can still cause a refusal.

The task brief reported checkpoint walls of 33m36s for Code `73037742` and 37m27s for Review `a25e06bb`, including 11m51s of cleanup in the Review. A separate historical server2 run, `20261129-063721-ff97` at `af2569e23214cc1b66000430d283913fb94555be`, took 2,071.64 s on its executor budget. Its original `FINALIZATION` records report 695.459 s of cleanup across three output roots, 0.628 s of evidence collection and 0.288 s of discovery. The paired experiment uses one smaller output root.

The baseline executor's logical bytes read grew by about 339 MB between two cleanup samples six seconds apart, while its storage-read counter stayed flat. The index was 1.60 MB with 12,484 entries. Per-entry tracked-path checks repeatedly reopened and decoded that index, alongside the multiple complete payload reads and the anchored unlinks. The paired experiment times the combined effects of removing the redundant content pass and reusing identical index parses. It does not attribute the 81.233 s saving to either change in isolation.

## Changes and preserved checks

- The reader sizes its first buffer to the verified handle size plus one byte, capped at 256 KiB. If a file grows it continues with the full chunk and the existing size and EOF checks. For the paired corpus, the sum of first buffer sizes falls from 9,731,309,568 to 686,942,252 bytes per hash pass, a 92.9% reduction calculated from file metadata. This is an allocation estimate for those files, independent of timing and excluding other allocations.
- Scheduled cleanup performs the inventory check at initial admission and again just before removal. Removing the duplicate intermediate read reduces a sealed file's normal cleanup reads from four to three. Dry-run keeps its post-callback validation. Anchored unlink still checks each entry.
- Repeated Git preflight queries read and verify the current repository and reread the entire index. The parsed path lookup is reused only for byte-identical index contents. Index replacement forces parsing again. Unknown index layouts still go to Git. The old path check repeatedly decoded and split the whole index, including for each removed leaf. This checkout's index contains 12,484 entries. Full content validation still occurs when an index is first read or changes. No output or source receipt format changed.

Size and mtime alone cannot establish equal bytes. Omitting ignored cache trees would miss valid inputs. Moving output trees aside for asynchronous deletion would defer the anchored custody verdict beyond receipt publication. Retaining stale output names would change the fresh-output contract. Scheduled rows already reuse builds within an `After` group and can retain guarded intermediate partitions across runs. The remaining costs include reading every source byte at the established boundaries, per-file read supervision, opening the Git index on every cleanup path, and issuing every anchored unlink.

## Verification and reproduction

- The two exact witnesses at `53666bf4888555c0257e1839c21c04d50eb72a03` failed with the intended assertions. The small stamp requested 262,144 bytes instead of five, and scheduled cleanup reread the sealed payload four times instead of three. Cleanup had removed the owned tree before its read-count assertion.
- The exact class filter `/*/*/(CheckpointLargeStampTests*)|(OutputCleanupTests*)/*` at the candidate SHA passed 58 tests with four Windows-only skips and no failures. The classes also confirmed that cleanup sees a newly staged output after restoring the index timestamp, and that changing the same-size contents of an ignored imported `build.props` with a restored mtime makes ledger verification report tampering. The later narrow-verification policy superseded the full-project and Plan guard selections.
- Both benchmark rows passed 3/3 with zero skips. Both exported packs validated with `--expected-source-sha`, `--rows CP-1` and `--verify-pack`. The baseline in-place pack probe reported `evidence_file_type: .cleanup.lock`. The curated export contains the receipts, TRX and phase logs, and the runtime lock remains in its owned run directory. Raw transcripts and the original CHECKPOINT lines are under `/work/debug-evidence/task-be2c1c43/`.

```sh
scripts/antiphon build-slot --label checkpoint-perf-tool -- dotnet build tools/Antiphon.Checkpoints --nologo
dotnet exec tools/Antiphon.Checkpoints/bin/Debug/net9.0/Antiphon.Checkpoints.dll run \
  --plan docs/superpowers/plans/2026-11-30-sealed-build-reuse-and-test-split.md \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)"
```
